using HydraulicMonitor.Domain.Alarms;

namespace HydraulicMonitor.Curing;

/// <summary>
/// 单窑的养护合规判定器：为每条规则维护一个 AlarmStateMachine（复用液压站系统的四态防抖机）。
/// 每次采样推进一次，产出报警迁移事件。
/// </summary>
public sealed class ChamberCompliance
{
    private readonly Dictionary<string, AlarmStateMachine> _machines;
    private readonly CuringRecipe _recipe;

    /// <summary>静停累计时长（工艺分钟），用于判定"静停不足即升温"。</summary>
    private int _preStopAccumMin;

    public ChamberCompliance(CuringRecipe recipe, IEnumerable<AlarmRule> rules)
    {
        _recipe = recipe;
        _machines = new Dictionary<string, AlarmStateMachine>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            _machines[rule.Code] = new AlarmStateMachine(rule);
        }
    }

    public IReadOnlyCollection<AlarmStateMachine> Machines => _machines.Values;

    public AlarmState GetState(string code) =>
        _machines.TryGetValue(code, out var m) ? m.State : AlarmState.Normal;

    /// <summary>推进一帧工艺类规则（超温、低湿、速率等）。</summary>
    public IReadOnlyList<AlarmTransition> EvaluateProcess(CuringChamberSnapshot s, DateTimeOffset nowUtc)
    {
        // 累计静停时长
        if (s.Stage == CuringStage.PreStop)
        {
            _preStopAccumMin = Math.Max(_preStopAccumMin, s.StageElapsedMin);
        }

        var transitions = new List<AlarmTransition>();

        foreach (var machine in _machines.Values)
        {
            var rule = machine.Rule;
            if (rule.Kind == AlarmKind.System) continue;

            var (cond, trigger, threshold) = Condition(rule.Code, s, _recipe, _preStopAccumMin);
            _lastTrigger[rule.Code] = trigger;
            _lastThreshold[rule.Code] = threshold;

            if (machine.Evaluate(cond, nowUtc) is { } t)
            {
                transitions.Add(t);
            }
        }

        return transitions;
    }

    /// <summary>
    /// 推进系统类规则（通信中断）。commOk=false 表示本帧读取 PLC 失败。
    /// </summary>
    public IReadOnlyList<AlarmTransition> EvaluateSystem(bool commOk, DateTimeOffset nowUtc)
    {
        var transitions = new List<AlarmTransition>();

        foreach (var machine in _machines.Values)
        {
            if (machine.Rule.Kind != AlarmKind.System) continue;

            // 系统类规则的"报警条件"是通信异常，因此传 !commOk。
            if (machine.Evaluate(!commOk, nowUtc) is { } t)
            {
                transitions.Add(t);
            }
        }

        return transitions;
    }

    private readonly Dictionary<string, double?> _lastTrigger = new();
    private readonly Dictionary<string, double?> _lastThreshold = new();

    public double? LastTrigger(string code) => _lastTrigger.GetValueOrDefault(code);
    public double? LastThreshold(string code) => _lastThreshold.GetValueOrDefault(code);

    private static (bool Condition, double? Trigger, double? Threshold) Condition(
        string code,
        CuringChamberSnapshot s,
        CuringRecipe recipe,
        int preStopAccumMin)
    {
        var hold = recipe.Stages.FirstOrDefault(x => x.Stage == CuringStage.Holding);
        var heat = recipe.Stages.FirstOrDefault(x => x.Stage == CuringStage.Heating);
        var cool = recipe.Stages.FirstOrDefault(x => x.Stage == CuringStage.Cooling);

        return code switch
        {
            CuringAlarmCodes.OverTemp =>
                (s.Stage == CuringStage.Holding && hold is not null && s.TempC > hold.TargetTempC + 5,
                 s.TempC, hold?.TargetTempC + 5),

            CuringAlarmCodes.LowTemp =>
                (s.Stage == CuringStage.Holding && hold is not null && s.TempC < hold.TargetTempC - 5,
                 s.TempC, hold?.TargetTempC - 5),

            CuringAlarmCodes.LowHum =>
                (s.Stage == CuringStage.Holding && hold is not null && s.HumPct < 90,
                 s.HumPct, 90),

            CuringAlarmCodes.HeatFast =>
                (s.Stage == CuringStage.Heating && heat is not null &&
                 s.TempRateCPerHour > heat.MaxRateUpCPerHour,
                 s.TempRateCPerHour, heat?.MaxRateUpCPerHour),

            CuringAlarmCodes.CoolFast =>
                (s.Stage == CuringStage.Cooling && cool is not null &&
                 Math.Abs(s.TempRateCPerHour) > cool.MaxRateDownCPerHour,
                 Math.Abs(s.TempRateCPerHour), cool?.MaxRateDownCPerHour),

            // 静停不足 60 分钟就进入升温
            CuringAlarmCodes.PreStopShort =>
                (s.Stage == CuringStage.Heating && preStopAccumMin > 0 && preStopAccumMin < 60,
                 preStopAccumMin, 60),

            // 出窑（完成）时表面与环境温差 > 20℃
            CuringAlarmCodes.DeltaT =>
                (s.Stage == CuringStage.Completed && s.TempC - 25 > 20,
                 s.TempC - 25, 20),

            CuringAlarmCodes.DoorOpen =>
                (!s.DoorClosed && s.Stage is CuringStage.Heating or CuringStage.Holding,
                 null, null),

            CuringAlarmCodes.Steam =>
                (s.Stage is CuringStage.Heating or CuringStage.Holding && !s.SteamValveOpen,
                 null, null),

            // DBX18.3 现场故障位
            CuringAlarmCodes.Fault => (s.Fault, null, null),

            _ => (false, null, null),
        };
    }
}
