namespace SegmentCuring.Curing;

/// <summary>
/// 养护窑模拟驱动：模拟 N 个窑，按配方时间轴推进四阶段。
/// 时间加速（默认 1 秒真实 = 5 分钟工艺），使演示能在几分钟内看到完整养护周期。
/// 按窑号注入不同"故障画像"，用于演示超温/低湿/升温过快等报警。
///
/// 时间戳语义：
///   - Driver 维护每个窑独立的"虚拟工艺时钟"。
///   - 每窑有一个"批次起始虚拟时刻"(_roundStartUtc)，Round 切换时强制推进 Recipe.TotalMinutes。
///   - TimestampUtc = _roundStartUtc + _processMin（批次内进度）。
///   - 这样业务层 Round 切换时 InAt→OutAt 差值 = 配方理论时长（720 min），
///     而不是模拟加速后的真实墙钟差（仅 2-3 分钟）。
///   - 真实 S7 驱动下，InAt/OutAt 为真实墙钟，差值天然就是养护周期长度。
/// </summary>
public sealed class CuringSimulationDriver : ICuringDriver
{
    private readonly List<ChamberSim> _chambers;

    public CuringSimulationDriver(int chamberCount = 12, double timeScale = 300)
    {
        _chambers = new List<ChamberSim>();
        // 故障画像：前两窑完全合规，后续窑演示不同故障，超过长度时循环复用
        var faults = new[] { null, null, "overtemp", "lowhum", "heatfast", null, "overtemp", null, "lowhum", null, "heatfast", null };

        for (var i = 0; i < chamberCount; i++)
        {
            var recipe = i % 3 == 1
                ? CuringRecipe.CreateDefault($"R-02", "早强蒸养", "Φ5.4m 管片")
                : CuringRecipe.CreateDefault($"R-01", "标准蒸养", "Φ6.2m 管片");

            var fault = i < faults.Length ? faults[i] : null;
            var offsetRatio = i * 0.18; // 错峰，避免所有窑同步
            _chambers.Add(new ChamberSim(
                ChamberNo: $"{i + 1:00}",
                Name: $"养护窑 {i + 1}",
                recipe,
                timeScale,
                offsetRatio,
                fault));
        }
    }

    public int ChamberCount => _chambers.Count;

    public IReadOnlyList<CuringRecipe> Recipes =>
        _chambers.Select(c => c.Recipe).DistinctBy(r => r.RecipeNo).ToList();

    /// <summary>推进一帧并返回全部窑快照。tickSeconds 为真实经过秒数。</summary>
    public Task<IReadOnlyList<CuringChamberSnapshot>> ReadAllAsync(
        double tickSeconds, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<CuringChamberSnapshot>>(
            _chambers.Select(c => c.Advance(tickSeconds)).ToList());

    /// <summary>更新指定配方号的所有窑配方（模拟驱动即时生效）。</summary>
    public Task UpdateRecipeAsync(string recipeNo, CuringRecipe recipe, CancellationToken cancellationToken = default)
    {
        foreach (var c in _chambers)
        {
            if (string.Equals(c.Recipe.RecipeNo, recipeNo, StringComparison.Ordinal))
            {
                c.SetRecipe(recipe);
            }
        }
        return Task.CompletedTask;
    }

    private sealed class ChamberSim
    {
        private readonly double _timeScale;
        private readonly string? _fault;
        private DateTimeOffset _roundStartUtc;  // 当前批次"虚拟入窑时刻"（InAt 应落在这个时间点）
        private double _processMin;              // 当前批次内已跑工艺分钟数
        private int _round = 1;
        private int _heartbeat;

        public ChamberSim(
            string ChamberNo,
            string Name,
            CuringRecipe recipe,
            double timeScale,
            double offsetRatio,
            string? fault)
        {
            this.ChamberNo = ChamberNo;
            this.Name = Name;
            Recipe = recipe;
            _timeScale = timeScale;
            _fault = fault;

            // 错峰：让各窑从不同"虚拟入窑时刻"启动
            // 窑 1 (ratio=0):       Round 1 入窑 = UtcNow
            // 窑 2 (ratio=0.18):    Round 1 入窑 = UtcNow - 130 min（"虚拟已跑 130 min"）
            // 所有窑 Round 切换时刻 = _roundStartUtc + Recipe.TotalMinutes
            // → OutAt - InAt 必然 = 配方理论时长 ✅
            var utc = DateTimeOffset.UtcNow;
            var phaseOffsetMin = (recipe.TotalMinutes * offsetRatio) % recipe.TotalMinutes;
            _roundStartUtc = utc.AddMinutes(-phaseOffsetMin);
            _processMin = phaseOffsetMin;   // 工艺进度也错峰，各窑处于不同阶段
        }

        public string ChamberNo { get; }
        public string Name { get; }
        public CuringRecipe Recipe { get; private set; }

        public void SetRecipe(CuringRecipe recipe) => Recipe = recipe;

        public CuringChamberSnapshot Advance(double tickSeconds)
        {
            var total = Recipe.TotalMinutes;
            _processMin += tickSeconds * _timeScale / 60.0;

            // Round 切换：跑完整一个配方周期
            if (_processMin >= total)
            {
                _processMin -= total;
                _round++;
                _roundStartUtc = _roundStartUtc.AddMinutes(total);
            }

            // 当前帧虚拟时刻 = 批次起始 + 已跑进度
            var virtualUtc = _roundStartUtc.AddMinutes(_processMin);

            var pre = Spec(CuringStage.PreStop);
            var heat = Spec(CuringStage.Heating);
            var hold = Spec(CuringStage.Holding);
            var cool = Spec(CuringStage.Cooling);

            var preEnd = (double)pre.DurationMin;
            var heatEnd = preEnd + heat.DurationMin;
            var holdEnd = heatEnd + hold.DurationMin;
            var coolEnd = holdEnd + cool.DurationMin;

            CuringStage stage;
            double elapsedInStage;
            int stagePlanned;

            if (_processMin < preEnd)
            {
                stage = CuringStage.PreStop;
                elapsedInStage = _processMin;
                stagePlanned = pre.DurationMin;
            }
            else if (_processMin < heatEnd)
            {
                stage = CuringStage.Heating;
                elapsedInStage = _processMin - preEnd;
                stagePlanned = heat.DurationMin;
            }
            else if (_processMin < holdEnd)
            {
                stage = CuringStage.Holding;
                elapsedInStage = _processMin - heatEnd;
                stagePlanned = hold.DurationMin;
            }
            else if (_processMin < coolEnd)
            {
                stage = CuringStage.Cooling;
                elapsedInStage = _processMin - holdEnd;
                stagePlanned = cool.DurationMin;
            }
            else
            {
                stage = CuringStage.Completed;
                elapsedInStage = 0;
                stagePlanned = 0;
            }

            _heartbeat = (_heartbeat + 1) % short.MaxValue;
            var noise = Math.Sin(_heartbeat * 0.3) * 0.4;

            double temp;
            double hum;
            double rate;

            switch (stage)
            {
                case CuringStage.PreStop:
                    temp = pre.TargetTempC + noise;
                    hum = pre.TargetHumPct;
                    rate = 0;
                    break;

                case CuringStage.Heating:
                {
                    var p = heat.DurationMin == 0 ? 1 : elapsedInStage / heat.DurationMin;
                    temp = pre.TargetTempC + (heat.TargetTempC - pre.TargetTempC) * p + noise;
                    hum = pre.TargetHumPct + (heat.TargetHumPct - pre.TargetHumPct) * p;
                    // 故障画像：升温过快 → 压缩到 60% 时长，速率约 16.7℃/h
                    var effectiveMin = _fault == "heatfast" ? heat.DurationMin * 0.6 : heat.DurationMin;
                    rate = (heat.TargetTempC - pre.TargetTempC) / (effectiveMin / 60.0);
                    break;
                }

                case CuringStage.Holding:
                {
                    var target = _fault == "overtemp" ? hold.TargetTempC + 6 : hold.TargetTempC;
                    temp = target + noise;
                    hum = _fault == "lowhum" ? 86 : hold.TargetHumPct + noise;
                    rate = 0;
                    break;
                }

                case CuringStage.Cooling:
                {
                    var p = cool.DurationMin == 0 ? 1 : elapsedInStage / cool.DurationMin;
                    temp = hold.TargetTempC - (hold.TargetTempC - cool.TargetTempC) * p + noise;
                    hum = hold.TargetHumPct - (hold.TargetHumPct - cool.TargetHumPct) * p;
                    rate = -(hold.TargetTempC - cool.TargetTempC) / (cool.DurationMin / 60.0);
                    break;
                }

                default:
                    temp = cool.TargetTempC;
                    hum = cool.TargetHumPct;
                    rate = 0;
                    break;
            }

            // 装窑 / 出窑窗口窑门开启，便于演示数字孪生的门体动作
            var doorClosed = true;
            if (stage == CuringStage.PreStop && elapsedInStage < 40) doorClosed = false;
            else if (stage == CuringStage.Cooling && coolEnd - _processMin <= 40) doorClosed = false;

            return new CuringChamberSnapshot(
                ChamberNo: ChamberNo,
                Name: Name,
                TempC: Math.Round(temp, 2),
                HumPct: Math.Round(hum, 1),
                Stage: stage,
                StageElapsedMin: (int)elapsedInStage,
                StagePlannedMin: stagePlanned,
                TempRateCPerHour: Math.Round(rate, 1),
                DoorClosed: doorClosed,
                FanRunning: stage == CuringStage.Cooling,
                SteamValveOpen: stage is CuringStage.Heating or CuringStage.Holding,
                Fault: false,
                Heartbeat: _heartbeat,
                RecipeNo: Recipe.RecipeNo,
                Round: _round,
                TimestampUtc: virtualUtc);
        }

        private CuringStageSpec Spec(CuringStage stage) =>
            Recipe.Stages.First(s => s.Stage == stage);
    }
}
