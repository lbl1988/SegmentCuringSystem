using HydraulicMonitor.Contracts.Infrastructure;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace HydraulicMonitor.Application.Archiving;

/// <summary>
/// 保留期清理服务（规格书 8.4）：默认保留 90 天，
/// 启动时与每日 02:00 删除超期 RealTimeData 与已恢复 AlarmEvent。
/// 审计日志只归档不删除，不在本服务范围内。
/// </summary>
public sealed class RetentionService
{
    public const int DefaultRetentionDays = 90;

    private readonly IRealTimeDataRepository _rtRepo;
    private readonly IAlarmRepository _alarmRepo;
    private readonly IAuditLogRepository _auditRepo;
    private readonly ILogger _log;
    private readonly TimeProvider _time;

    public RetentionService(
        IRealTimeDataRepository rtRepo,
        IAlarmRepository alarmRepo,
        IAuditLogRepository auditRepo,
        ILogger log,
        TimeProvider? timeProvider = null,
        int retentionDays = DefaultRetentionDays)
    {
        _rtRepo = rtRepo ?? throw new ArgumentNullException(nameof(rtRepo));
        _alarmRepo = alarmRepo ?? throw new ArgumentNullException(nameof(alarmRepo));
        _auditRepo = auditRepo ?? throw new ArgumentNullException(nameof(auditRepo));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = timeProvider ?? TimeProvider.System;
        RetentionDays = retentionDays > 0 ? retentionDays : DefaultRetentionDays;
    }

    public int RetentionDays { get; }

    /// <summary>执行一次清理，返回 (删除的实时数据行数, 删除的历史报警行数)。</summary>
    public async Task<(int RtDeleted, int AlarmDeleted)> RunOnceAsync(CancellationToken ct = default)
    {
        var cutoff = _time.GetUtcNow() - TimeSpan.FromDays(RetentionDays);

        var rtDeleted = await _rtRepo.DeleteBeforeAsync(cutoff, ct).ConfigureAwait(false);
        var alarmDeleted = await _alarmRepo.DeleteClearedBeforeAsync(cutoff, ct).ConfigureAwait(false);

        if (rtDeleted > 0 || alarmDeleted > 0)
        {
            _log.Information("保留期清理：删除 {Days} 天前数据，RealTimeData {Rt} 行，AlarmEvent {Al} 行",
                RetentionDays, rtDeleted, alarmDeleted);

            try
            {
                await _auditRepo.InsertAsync(new AuditLogRow(
                    Id: 0,
                    TsUtc: _time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                    UserName: "System",
                    Action: "Retention",
                    Target: "RealTimeData+AlarmEvent",
                    OldValue: null,
                    NewValue: null,
                    Result: "Success",
                    Message: $"cutoff={cutoff:yyyy-MM-dd}，删除实时 {rtDeleted} 行 / 历史报警 {alarmDeleted} 行"), ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Error(ex, "保留期清理审计写入失败");
            }
        }

        return (rtDeleted, alarmDeleted);
    }
}

/// <summary>保留期清理托管服务：启动时跑一次，之后每日 02:00 跑一次。</summary>
public sealed class RetentionHostedService : BackgroundService
{
    private readonly RetentionService _retention;
    private readonly ILogger _log;
    private readonly TimeProvider _time;

    public RetentionHostedService(RetentionService retention, ILogger log, TimeProvider? timeProvider = null)
    {
        _retention = retention;
        _log = log;
        _time = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 启动时清理一次
        await SafeRunAsync(stoppingToken).ConfigureAwait(false);

        var lastRunDate = _time.GetUtcNow().Date;

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            var now = _time.GetUtcNow();
            // 每日 02:00~02:30 窗口内且今天未跑过 → 执行
            if (now.Hour == 2 && now.Date > lastRunDate)
            {
                lastRunDate = now.Date;
                await SafeRunAsync(stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task SafeRunAsync(CancellationToken ct)
    {
        try
        {
            await _retention.RunOnceAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "保留期清理执行失败");
        }
    }
}
