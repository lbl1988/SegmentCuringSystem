using HydraulicMonitor.Contracts.Plc;
using HydraulicMonitor.Domain.Alarms;

namespace HydraulicMonitor.Application.Monitoring;

/// <summary>
/// 采集与报警的应用层入口：读取 PLC 快照与阈值，判定健康状态并推进报警引擎。
/// 定时循环由宿主（IHostedService）负责，本类只处理单次轮询，便于测试。
/// </summary>
public sealed class MonitorService
{
    private const int HeartbeatStaleThreshold = 3;
    private const int ThresholdPollInterval = 10;

    private readonly IPlcDriver _driver;
    private readonly AlarmEngine _alarms;
    private readonly Func<DateTimeOffset> _clock;

    private HydraulicSnapshot _lastSnapshot;
    private HydraulicThresholds _thresholds = HydraulicThresholds.Default;
    private short? _lastHeartbeat;
    private int _unchangedHeartbeatCount;
    private int _pollsSinceThresholdRead = ThresholdPollInterval;

    public MonitorService(IPlcDriver driver, AlarmEngine alarms, Func<DateTimeOffset>? clock = null)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
        _alarms = alarms ?? throw new ArgumentNullException(nameof(alarms));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public event EventHandler<AlarmTransition>? AlarmTransitioned;

    /// <summary>每次成功读取 PLC 快照后触发（UI 订阅用，注意事件在采集线程上触发）。</summary>
    public event EventHandler<PlcSnapshot>? SnapshotReceived;

    /// <summary>最近一次读取异常，成功读取后清空。</summary>
    public Exception? LastError { get; private set; }

    /// <summary>最近一次成功读取的原始快照（可能为 null）。</summary>
    public PlcSnapshot? LastSnapshot { get; private set; }

    /// <summary>MonitorService 当前使用的阈值快照（来自 PLC DB2，每 10 次轮询刷新一次）。</summary>
    public HydraulicThresholds CurrentThresholds => _thresholds;

    /// <summary>当前 PLC 连接状态（UI 状态灯用）。</summary>
    public PlcConnectionState ConnectionState => _driver.ConnectionState;

    /// <summary>执行一次轮询；通信失败时返回 null，但仍会推进通信类报警。</summary>
    public async Task<PlcSnapshot?> PollOnceAsync(CancellationToken cancellationToken = default)
    {
        PlcSnapshot snapshot;

        try
        {
            snapshot = await _driver.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);

            // DB2 变化不频繁，每 10 次轮询回读一次，减少 PDU 往返
            if (_pollsSinceThresholdRead >= ThresholdPollInterval)
            {
                var thresholds = await _driver.ReadThresholdsAsync(cancellationToken).ConfigureAwait(false);
                _thresholds = MapThresholds(thresholds);
                _pollsSinceThresholdRead = 0;
            }
            else
            {
                _pollsSinceThresholdRead++;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastError = ex;
            Evaluate(_lastSnapshot, _thresholds, PlcHealth.CommunicationFault);
            return null;
        }

        LastError = null;
        LastSnapshot = snapshot;
        _lastSnapshot = MapSnapshot(snapshot);

        var health = ResolveHealth(snapshot);
        Evaluate(_lastSnapshot, _thresholds, health);

        SnapshotReceived?.Invoke(this, snapshot);
        return snapshot;
    }

    private void Evaluate(HydraulicSnapshot snapshot, HydraulicThresholds thresholds, PlcHealth health)
    {
        var transitions = _alarms.Evaluate(snapshot, thresholds, health, _clock());
        foreach (var transition in transitions)
        {
            AlarmTransitioned?.Invoke(this, transition);
        }
    }

    private PlcHealth ResolveHealth(PlcSnapshot snapshot)
    {
        if (_driver.ConnectionState != PlcConnectionState.Connected)
        {
            return PlcHealth.CommunicationFault;
        }

        if (_lastHeartbeat == snapshot.Heartbeat)
        {
            _unchangedHeartbeatCount++;
            if (_unchangedHeartbeatCount >= HeartbeatStaleThreshold)
            {
                return PlcHealth.PlcStopped;
            }
        }
        else
        {
            _lastHeartbeat = snapshot.Heartbeat;
            _unchangedHeartbeatCount = 0;
        }

        return PlcHealth.Good;
    }

    private static HydraulicSnapshot MapSnapshot(PlcSnapshot snapshot) => new(
        snapshot.PressureMpa,
        snapshot.TemperatureC,
        snapshot.LevelPercent,
        snapshot.PumpRunning,
        snapshot.PumpFault);

    private static HydraulicThresholds MapThresholds(PlcThresholds thresholds) => new(
        thresholds.PressureHi,
        thresholds.PressureHiClear,
        thresholds.TemperatureHi,
        thresholds.TemperatureHiClear,
        thresholds.LevelLo,
        thresholds.LevelLoClear);
}
