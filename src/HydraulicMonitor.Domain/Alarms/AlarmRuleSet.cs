namespace HydraulicMonitor.Domain.Alarms;

/// <summary>规格书 7.1 默认报警规则集。</summary>
public static class AlarmRuleSet
{
    public static IReadOnlyList<AlarmRule> CreateDefault() => new[]
    {
        // 工艺报警
        new AlarmRule(AlarmCodes.PressureHigh, AlarmLevel.Level1,
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5)),
        new AlarmRule(AlarmCodes.TemperatureHigh, AlarmLevel.Level1,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)),
        new AlarmRule(AlarmCodes.LevelLow, AlarmLevel.Level2,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), soundEnabled: false),
        new AlarmRule(AlarmCodes.PumpFault, AlarmLevel.Level1,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)),

        // 系统报警
        new AlarmRule(AlarmCodes.CommunicationLoss, AlarmLevel.Level1,
            TimeSpan.FromSeconds(2), TimeSpan.Zero, kind: AlarmKind.System),
        new AlarmRule(AlarmCodes.PlcStopped, AlarmLevel.Level1,
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), kind: AlarmKind.System),
    };
}
