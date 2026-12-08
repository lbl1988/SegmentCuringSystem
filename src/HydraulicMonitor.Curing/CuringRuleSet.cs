using HydraulicMonitor.Domain.Alarms;

namespace HydraulicMonitor.Curing;

/// <summary>
/// 养护域默认报警规则集。延时按"演示/现场可调"设置：
/// 真实工艺可把延时拉长到分钟级，这里取较短值以便观察。
/// </summary>
public static class CuringRuleSet
{
    public static IReadOnlyList<AlarmRule> CreateDefault() => new[]
    {
        // 恒温段超温：一级，5 秒确认
        new AlarmRule(CuringAlarmCodes.OverTemp, AlarmLevel.Level1,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)),

        // 恒温段温度不足：一级，15 秒确认
        new AlarmRule(CuringAlarmCodes.LowTemp, AlarmLevel.Level1,
            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(5)),

        // 恒温段湿度不足：二级，无声
        new AlarmRule(CuringAlarmCodes.LowHum, AlarmLevel.Level2,
            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(5), soundEnabled: false),

        // 升温速率超限：一级，10 秒确认
        new AlarmRule(CuringAlarmCodes.HeatFast, AlarmLevel.Level1,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)),

        // 降温速率超限：一级，10 秒确认
        new AlarmRule(CuringAlarmCodes.CoolFast, AlarmLevel.Level1,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)),

        // 静停不足即升温：二级，即时
        new AlarmRule(CuringAlarmCodes.PreStopShort, AlarmLevel.Level2,
            TimeSpan.Zero, TimeSpan.FromSeconds(5), soundEnabled: false),

        // 出窑温差超限：一级，即时
        new AlarmRule(CuringAlarmCodes.DeltaT, AlarmLevel.Level1,
            TimeSpan.Zero, TimeSpan.FromSeconds(5)),

        // 恒温/升温阶段窑门未关：二级
        new AlarmRule(CuringAlarmCodes.DoorOpen, AlarmLevel.Level2,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), soundEnabled: false),

        // 蒸汽阀未开启：二级，无声
        new AlarmRule(CuringAlarmCodes.Steam, AlarmLevel.Level2,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), soundEnabled: false),

        // 现场设备故障位（DBX18.3）：一级，即时触发、5 秒恢复
        new AlarmRule(CuringAlarmCodes.Fault, AlarmLevel.Level1,
            TimeSpan.Zero, TimeSpan.FromSeconds(5)),

        // 通信中断：一级系统报警，2 秒确认、即时恢复
        new AlarmRule(CuringAlarmCodes.CommLoss, AlarmLevel.Level1,
            TimeSpan.FromSeconds(2), TimeSpan.Zero, kind: AlarmKind.System),
    };
}
