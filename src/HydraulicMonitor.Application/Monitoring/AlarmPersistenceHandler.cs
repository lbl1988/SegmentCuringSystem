using HydraulicMonitor.Contracts.Infrastructure;
using HydraulicMonitor.Contracts.Plc;
using HydraulicMonitor.Domain.Alarms;
using Serilog;

namespace HydraulicMonitor.Application.Monitoring;

/// <summary>
/// 订阅 MonitorService.AlarmTransitioned，把报警事件映射成 AlarmEventRow 并持久化到 SQLite。
/// 异常只记日志，不向上抛（避免采集循环被单个报警落库打断）。
/// </summary>
public sealed class AlarmPersistenceHandler
{
    private readonly IAlarmRepository _alarmRepo;
    private readonly ILogger _log;

    public AlarmPersistenceHandler(IAlarmRepository alarmRepo, ILogger log)
    {
        _alarmRepo = alarmRepo ?? throw new ArgumentNullException(nameof(alarmRepo));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>根据 AlarmTransition 的 Kind 分发给 InsertRaisedAsync / MarkClearedAsync。</summary>
    public async Task HandleAsync(
        AlarmTransition transition,
        PlcSnapshot? latestSnapshot,
        HydraulicThresholds? latestThresholds,
        CancellationToken ct = default)
    {
        try
        {
            switch (transition.Kind)
            {
                case AlarmTransitionKind.Raised:
                    await HandleRaisedAsync(transition, latestSnapshot, latestThresholds, ct).ConfigureAwait(false);
                    break;
                case AlarmTransitionKind.Cleared:
                    await HandleClearedAsync(transition, latestSnapshot, ct).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "报警事件持久化失败：{Code} {Kind}", transition.AlarmCode, transition.Kind);
        }
    }

    private async Task HandleRaisedAsync(
        AlarmTransition t,
        PlcSnapshot? snapshot,
        HydraulicThresholds? thresholds,
        CancellationToken ct)
    {
        var row = BuildRaisedRow(t, snapshot, thresholds);
        var id = await _alarmRepo.InsertRaisedAsync(row, ct).ConfigureAwait(false);
        _log.Information("报警 {Code} 已记录 Id={Id}", t.AlarmCode, id);
    }

    private async Task HandleClearedAsync(
        AlarmTransition t,
        PlcSnapshot? snapshot,
        CancellationToken ct)
    {
        var clearValue = ResolveClearValue(t.AlarmCode, snapshot);
        var affected = await _alarmRepo.MarkClearedAsync(
            alarmCode: t.AlarmCode,
            clearedAt: t.OccurredAtUtc,
            clearValue: clearValue,
            closeReason: "Normal",
            ct).ConfigureAwait(false);

        if (affected == 0)
        {
            _log.Warning("报警 {Code} 清除时未找到未恢复记录，可能此前已被清理。", t.AlarmCode);
        }
        else
        {
            _log.Information("报警 {Code} 已清除", t.AlarmCode);
        }
    }

    // ----------------------------------------------------------------
    // 映射
    // ----------------------------------------------------------------

    public static AlarmEventRow BuildRaisedRow(
        AlarmTransition t,
        PlcSnapshot? snapshot,
        HydraulicThresholds? thresholds)
    {
        return new AlarmEventRow(
            Id: 0,
            AlarmCode: t.AlarmCode,
            Level: (long)t.Level,
            TagName: MapTagName(t.AlarmCode),
            Message: MapMessage(t.AlarmCode),
            Threshold: ResolveThreshold(t.AlarmCode, thresholds),
            TriggerValue: ResolveTriggerValue(t.AlarmCode, snapshot),
            RaisedAt: t.OccurredAtUtc.Iso(),
            ClearedAt: null,
            ClearValue: null,
            CloseReason: null,
            AckedAt: null,
            AckedBy: null,
            Source: "Runtime");
    }

    private static double? ResolveThreshold(string code, HydraulicThresholds? thresholds)
    {
        if (thresholds is null) return null;
        return code switch
        {
            AlarmCodes.PressureHigh => thresholds.PressureHi,
            AlarmCodes.TemperatureHigh => thresholds.TemperatureHi,
            AlarmCodes.LevelLow => thresholds.LevelLo,
            _ => null
        };
    }

    private static double? ResolveTriggerValue(string code, PlcSnapshot? snapshot)
    {
        if (snapshot is null) return null;
        return code switch
        {
            AlarmCodes.PressureHigh => snapshot.PressureMpa,
            AlarmCodes.TemperatureHigh => snapshot.TemperatureC,
            AlarmCodes.LevelLow => snapshot.LevelPercent,
            AlarmCodes.PumpFault => snapshot.PumpFault ? 1 : 0,
            _ => null
        };
    }

    private static double? ResolveClearValue(string code, PlcSnapshot? snapshot)
    {
        return ResolveTriggerValue(code, snapshot);
    }

    private static string? MapTagName(string code) => code switch
    {
        AlarmCodes.PressureHigh => "Pressure",
        AlarmCodes.TemperatureHigh => "Temperature",
        AlarmCodes.LevelLow => "Level",
        AlarmCodes.PumpFault => "Pump",
        AlarmCodes.CommunicationLoss => "PLC",
        AlarmCodes.PlcStopped => "PLC",
        _ => null
    };

    private static string MapMessage(string code) => code switch
    {
        AlarmCodes.PressureHigh => "液压压力超限",
        AlarmCodes.TemperatureHigh => "液压温度超限",
        AlarmCodes.LevelLow => "液压液位过低",
        AlarmCodes.PumpFault => "液压泵故障",
        AlarmCodes.CommunicationLoss => "PLC 通信中断",
        AlarmCodes.PlcStopped => "PLC 停机",
        _ => "未定义报警"
    };
}

internal static class TimeIso
{
    public static string Iso(this DateTimeOffset dt) =>
        dt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
}
