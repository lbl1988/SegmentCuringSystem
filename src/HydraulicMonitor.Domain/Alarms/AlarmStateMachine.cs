namespace HydraulicMonitor.Domain.Alarms;

/// <summary>
/// 单条报警的四态状态机：Normal → PendingOn → Active → PendingOff。
/// 只依赖条件与时间戳，不访问数据库、PLC 或 UI，可直接单元测试。
/// </summary>
public sealed class AlarmStateMachine
{
    private readonly AlarmRule _rule;
    private DateTimeOffset? _conditionSinceUtc;

    public AlarmStateMachine(AlarmRule rule)
    {
        _rule = rule ?? throw new ArgumentNullException(nameof(rule));
    }

    public AlarmRule Rule => _rule;

    public AlarmState State { get; private set; } = AlarmState.Normal;

    /// <summary>计时起点：PendingOn 为条件成立时刻，PendingOff 为条件消失时刻。</summary>
    public DateTimeOffset? ConditionSinceUtc => _conditionSinceUtc;

    /// <summary>最近一次进入 Active 的时刻；Normal 状态下为 null。</summary>
    public DateTimeOffset? ActiveSinceUtc { get; private set; }

    /// <summary>
    /// 冻结计时但保持当前状态。用于通信中断：工艺报警不能因时间流逝而被误确认或误恢复。
    /// </summary>
    public void Hold(DateTimeOffset nowUtc)
    {
        if (State is AlarmState.PendingOn or AlarmState.PendingOff)
        {
            _conditionSinceUtc = nowUtc;
        }
    }

    /// <summary>
    /// 用一次采样推进状态机。返回本次产生的事件，未产生事件时返回 null。
    /// </summary>
    public AlarmTransition? Evaluate(bool condition, DateTimeOffset nowUtc)
    {
        if (!_rule.Enabled)
        {
            return null;
        }

        switch (State)
        {
            case AlarmState.Normal:
                if (!condition)
                {
                    return null;
                }

                // 确认延时为 0 表示不做防抖，本次采样立即确认
                if (_rule.DelayOn == TimeSpan.Zero)
                {
                    State = AlarmState.Active;
                    ActiveSinceUtc = nowUtc;
                    return new AlarmTransition(
                        _rule.Code, _rule.Level, AlarmTransitionKind.Raised, nowUtc, AlarmState.Normal);
                }

                State = AlarmState.PendingOn;
                _conditionSinceUtc = nowUtc;
                return null;

            case AlarmState.PendingOn:
                if (!condition)
                {
                    // 确认延时内条件消失：不算一次报警，也不留记录
                    State = AlarmState.Normal;
                    _conditionSinceUtc = null;
                    return null;
                }

                if (_conditionSinceUtc is { } sinceOn && nowUtc - sinceOn >= _rule.DelayOn)
                {
                    var previous = State;
                    State = AlarmState.Active;
                    _conditionSinceUtc = null;
                    ActiveSinceUtc = nowUtc;
                    return new AlarmTransition(
                        _rule.Code, _rule.Level, AlarmTransitionKind.Raised, nowUtc, previous);
                }

                return null;

            case AlarmState.Active:
                if (condition)
                {
                    return null;
                }

                // 恢复延时为 0 表示立即恢复
                if (_rule.DelayOff == TimeSpan.Zero)
                {
                    State = AlarmState.Normal;
                    ActiveSinceUtc = null;
                    return new AlarmTransition(
                        _rule.Code, _rule.Level, AlarmTransitionKind.Cleared, nowUtc, AlarmState.Active);
                }

                State = AlarmState.PendingOff;
                _conditionSinceUtc = nowUtc;
                return null;

            case AlarmState.PendingOff:
                if (condition)
                {
                    // 恢复延时内条件重新成立：回到 Active，不新增记录
                    State = AlarmState.Active;
                    _conditionSinceUtc = null;
                    return null;
                }

                if (_conditionSinceUtc is { } sinceOff && nowUtc - sinceOff >= _rule.DelayOff)
                {
                    var previous = State;
                    State = AlarmState.Normal;
                    _conditionSinceUtc = null;
                    ActiveSinceUtc = null;
                    return new AlarmTransition(
                        _rule.Code, _rule.Level, AlarmTransitionKind.Cleared, nowUtc, previous);
                }

                return null;

            default:
                throw new InvalidOperationException($"未知的报警状态：{State}");
        }
    }
}
