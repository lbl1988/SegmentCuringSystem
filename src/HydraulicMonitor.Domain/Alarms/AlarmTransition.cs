namespace HydraulicMonitor.Domain.Alarms;

/// <summary>状态机产生的报警事件类型。</summary>
public enum AlarmTransitionKind
{
    /// <summary>报警发生，需要新增一条记录。</summary>
    Raised,

    /// <summary>报警恢复，回填已有记录。</summary>
    Cleared,
}

/// <summary>
/// 一次状态迁移产生的事件。只有 Raise/Clear 才产生事件，其余迁移返回 null。
/// </summary>
public sealed record AlarmTransition(
    string AlarmCode,
    AlarmLevel Level,
    AlarmTransitionKind Kind,
    DateTimeOffset OccurredAtUtc,
    AlarmState PreviousState);
