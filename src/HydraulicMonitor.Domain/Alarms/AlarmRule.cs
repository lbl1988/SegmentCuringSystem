namespace HydraulicMonitor.Domain.Alarms;

/// <summary>
/// 单条报警规则。触发阈值由 PLC 提供，延时、级别、是否响铃由上位机配置。
/// </summary>
public sealed class AlarmRule
{
    public AlarmRule(
        string code,
        AlarmLevel level,
        TimeSpan delayOn,
        TimeSpan delayOff,
        bool soundEnabled = true,
        bool enabled = true,
        AlarmKind kind = AlarmKind.Process)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("报警代码不能为空。", nameof(code));
        }

        if (delayOn < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delayOn), "确认延时不能为负。");
        }

        if (delayOff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delayOff), "恢复延时不能为负。");
        }

        Code = code;
        Level = level;
        DelayOn = delayOn;
        DelayOff = delayOff;
        SoundEnabled = soundEnabled;
        Enabled = enabled;
        Kind = kind;
    }

    /// <summary>报警代码，如 ALM-PRESS-HI。</summary>
    public string Code { get; }

    public AlarmLevel Level { get; }

    /// <summary>条件需持续多久才确认报警。</summary>
    public TimeSpan DelayOn { get; }

    /// <summary>条件消失后需持续多久才确认恢复。</summary>
    public TimeSpan DelayOff { get; }

    public bool SoundEnabled { get; }

    public bool Enabled { get; }

    /// <summary>工艺报警或系统报警，决定通信异常时是否冻结。</summary>
    public AlarmKind Kind { get; }
}
