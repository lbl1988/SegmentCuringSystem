namespace SegmentCuring.Domain.Alarms;

/// <summary>
/// 报警聚合器：为每条规则维护一个状态机，按采样快照统一推进。
/// 通信异常时冻结工艺报警（避免用失效数据误判），只更新系统报警。
/// </summary>
public sealed class AlarmEngine
{
    private readonly List<AlarmStateMachine> _machines;
    private readonly Dictionary<string, AlarmStateMachine> _byCode;
    private readonly IReadOnlyList<AlarmRule> _rules;

    public AlarmEngine(IEnumerable<AlarmRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        _machines = new List<AlarmStateMachine>();
        _byCode = new Dictionary<string, AlarmStateMachine>(StringComparer.Ordinal);

        foreach (var rule in rules)
        {
            if (!IsKnownCode(rule.Code))
            {
                throw new ArgumentException($"未知的报警代码：{rule.Code}", nameof(rules));
            }

            var machine = new AlarmStateMachine(rule);
            if (!_byCode.TryAdd(rule.Code, machine))
            {
                throw new ArgumentException($"报警代码重复：{rule.Code}", nameof(rules));
            }

            _machines.Add(machine);
        }

        _rules = _machines.Select(m => m.Rule).ToArray();
    }

    public IReadOnlyList<AlarmRule> Rules => _rules;

    public AlarmState GetState(string code)
    {
        if (!_byCode.TryGetValue(code, out var machine))
        {
            throw new KeyNotFoundException($"未配置的报警代码：{code}");
        }

        return machine.State;
    }

    /// <summary>用一次采样推进所有规则，返回本次产生的事件。</summary>
    public IReadOnlyList<AlarmTransition> Evaluate(
        SegmentCuringSnapshot snapshot,
        SegmentCuringThresholds thresholds,
        PlcHealth health,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(thresholds);

        var transitions = new List<AlarmTransition>();

        foreach (var machine in _machines)
        {
            var rule = machine.Rule;
            bool condition;

            if (rule.Kind == AlarmKind.System)
            {
                condition = IsSystemConditionMet(rule.Code, health);
            }
            else
            {
                // 通信/PLC 异常时工艺数据不可信：冻结状态并暂停计时，避免恢复瞬间误确认
                if (health != PlcHealth.Good)
                {
                    machine.Hold(nowUtc);
                    continue;
                }

                condition = IsProcessConditionMet(rule.Code, snapshot, thresholds);
            }

            var transition = machine.Evaluate(condition, nowUtc);
            if (transition is not null)
            {
                transitions.Add(transition);
            }
        }

        return transitions;
    }

    private static bool IsProcessConditionMet(
        string code,
        SegmentCuringSnapshot snapshot,
        SegmentCuringThresholds thresholds)
        => code switch
        {
            AlarmCodes.PressureHigh => snapshot.PressureMpa >= thresholds.PressureHi,
            AlarmCodes.TemperatureHigh => snapshot.TemperatureC >= thresholds.TemperatureHi,
            AlarmCodes.LevelLow => snapshot.LevelPercent <= thresholds.LevelLo,
            AlarmCodes.PumpFault => snapshot.PumpFault,
            _ => throw new InvalidOperationException($"未知的工艺报警代码：{code}"),
        };

    private static bool IsSystemConditionMet(string code, PlcHealth health)
        => code switch
        {
            AlarmCodes.CommunicationLoss => health == PlcHealth.CommunicationFault,
            AlarmCodes.PlcStopped => health == PlcHealth.PlcStopped,
            _ => throw new InvalidOperationException($"未知的系统报警代码：{code}"),
        };

    private static bool IsKnownCode(string code)
        => code is AlarmCodes.PressureHigh
            or AlarmCodes.TemperatureHigh
            or AlarmCodes.LevelLow
            or AlarmCodes.PumpFault
            or AlarmCodes.CommunicationLoss
            or AlarmCodes.PlcStopped;
}
