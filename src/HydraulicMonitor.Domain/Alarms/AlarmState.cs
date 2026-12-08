namespace HydraulicMonitor.Domain.Alarms;

/// <summary>单条报警的状态。</summary>
public enum AlarmState
{
    /// <summary>正常。</summary>
    Normal = 0,

    /// <summary>条件已成立，正在累计确认延时。</summary>
    PendingOn = 1,

    /// <summary>报警已发生，等待条件消失。</summary>
    Active = 2,

    /// <summary>条件已消失，正在累计恢复延时。</summary>
    PendingOff = 3,
}
