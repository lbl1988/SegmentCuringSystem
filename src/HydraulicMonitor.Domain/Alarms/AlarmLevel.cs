namespace HydraulicMonitor.Domain.Alarms;

/// <summary>报警级别，数值与数据库 AlarmEvent.Level 一致。</summary>
public enum AlarmLevel
{
    /// <summary>一级报警：红色，默认响铃。</summary>
    Level1 = 1,

    /// <summary>二级警告：黄色，默认不响铃。</summary>
    Level2 = 2,
}
