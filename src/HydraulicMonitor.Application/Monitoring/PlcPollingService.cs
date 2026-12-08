using System.Collections.Concurrent;
using HydraulicMonitor.Contracts.Infrastructure;
using HydraulicMonitor.Contracts.Plc;
using HydraulicMonitor.Domain.Alarms;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace HydraulicMonitor.Application.Monitoring;

/// <summary>
/// PLC 轮询托管服务：PeriodicTimer 1s 循环调用 MonitorService.PollOnceAsync，
/// 报警事件立即持久化；实时数据每 5s 批量落盘。
/// </summary>
public sealed class PlcPollingService : BackgroundService
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger _log;
    private readonly IRealTimeDataRepository _rtRepo;
    private readonly AlarmPersistenceHandler _alarmHandler;
    private readonly MonitorService _monitor;
    private readonly IPlcDriver _driver;

    private readonly ConcurrentQueue<PlcSnapshot> _rtBuffer = new();
    private readonly TimeSpan _rtFlushInterval = TimeSpan.FromSeconds(5);
    private readonly object _flushLock = new();
    private DateTimeOffset _lastRtFlush;

    private volatile PlcSnapshot? _latestSnapshot;

    public PlcPollingService(
        IHostApplicationLifetime lifetime,
        ILogger log,
        IRealTimeDataRepository rtRepo,
        AlarmPersistenceHandler alarmHandler,
        MonitorService monitor,
        IPlcDriver driver)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _rtRepo = rtRepo ?? throw new ArgumentNullException(nameof(rtRepo));
        _alarmHandler = alarmHandler ?? throw new ArgumentNullException(nameof(alarmHandler));
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.Information("PlcPollingService 启动，周期=1s，实时数据落盘间隔=5s");

        // 订阅报警事件
        _monitor.AlarmTransitioned += OnAlarmTransitioned;

        // 连接 PLC
        try
        {
            await _driver.ConnectAsync(stoppingToken).ConfigureAwait(false);
            _log.Information("PLC 已连接 {State}", _driver.ConnectionState);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "PLC 连接失败，PlcPollingService 终止启动");
            _lifetime.StopApplication();
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        _lastRtFlush = DateTimeOffset.UtcNow;

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await PollOnceAndAccumulateAsync(stoppingToken).ConfigureAwait(false);

                var now = DateTimeOffset.UtcNow;
                if ((now - _lastRtFlush) >= _rtFlushInterval)
                {
                    await FlushRealTimeDataAsync(stoppingToken).ConfigureAwait(false);
                    _lastRtFlush = now;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // 单轮失败不退出循环
                _log.Error(ex, "PlcPollingService 单次轮询异常，继续下一轮");
            }
        }

        // 退出前 Flush 剩余缓冲
        await FlushRealTimeDataAsync(stoppingToken).ConfigureAwait(false);

        try
        {
            await _driver.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "PLC 断开时清理异常（忽略）");
        }

        _log.Information("PlcPollingService 已停止");
    }

    private void OnAlarmTransitioned(object? sender, AlarmTransition t)
    {
        // Task.Run 避免在 MonitorService 内部同步等待
        _ = _alarmHandler.HandleAsync(
            t,
            _latestSnapshot,
            _monitor.CurrentThresholds,
            CancellationToken.None).ConfigureAwait(false);
    }

    private async Task PollOnceAndAccumulateAsync(CancellationToken ct)
    {
        var snapshot = await _monitor.PollOnceAsync(ct).ConfigureAwait(false);
        if (snapshot is not null)
        {
            _latestSnapshot = snapshot;
            _rtBuffer.Enqueue(snapshot);
        }
    }

    private async Task FlushRealTimeDataAsync(CancellationToken ct)
    {
        lock (_flushLock)
        {
            if (_rtBuffer.IsEmpty) return;
        }

        var batch = new List<PlcSnapshot>();
        while (_rtBuffer.TryDequeue(out var snap))
        {
            batch.Add(snap);
        }

        if (batch.Count == 0) return;

        try
        {
            var rows = batch.Select(s => new RealTimeDataRow(
                Id: 0,
                TsUtc: s.TimestampUtc.Iso(),
                Pressure: s.PressureMpa,
                Temperature: s.TemperatureC,
                Level: s.LevelPercent,
                PumpRunning: s.PumpRunning ? 1L : 0L,
                Quality: (long)s.Quality)).ToList();

            var affected = await _rtRepo.InsertBatchAsync(rows, ct).ConfigureAwait(false);
            _log.Debug("RealTimeData 批量落盘 {Count} 条", affected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "RealTimeData 批量落盘失败，本批丢弃 {Count} 条", batch.Count);
        }
    }
}
