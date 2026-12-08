using HydraulicMonitor.Domain.Alarms;

namespace HydraulicMonitor.Curing;

/// <summary>
/// 养护采集编排服务：轮询模拟/真实驱动 → 推进合规判定 → 维护曲线与批次 → 落库。
/// 由 Web 端 HostedService 定时调用 PollOnceAsync。
/// </summary>
public sealed class CuringMonitorService
{
    private readonly ICuringDriver _driver;
    private readonly CuringStore _store;
    private readonly IReadOnlyList<AlarmRule> _rules;
    private readonly Dictionary<string, ChamberCompliance> _compliance = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BatchTracker> _batches = new(StringComparer.Ordinal);
    private readonly List<CuringChamberState> _chambers = new();
    private readonly object _lock = new();
    private int _tick;

    public CuringMonitorService(ICuringDriver driver, CuringStore store)
    {
        _driver = driver;
        _store = store;
        _rules = CuringRuleSet.CreateDefault();
    }

    public event EventHandler? Updated;

    /// <summary>实时窑状态快照（线程安全的浅拷贝）。</summary>
    public IReadOnlyList<CuringChamberState> Chambers
    {
        get { lock (_lock) return _chambers.ToList(); }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_chambers.Count > 0) return; // 幂等：页面与托管服务可能重复调用

        await _store.InitializeAsync(ct);

        // 加载已保存的配方覆盖默认（重启后保持工程师配置）
        foreach (var recipe in _driver.Recipes.ToList())
        {
            var json = await _store.LoadRecipeJsonAsync(recipe.RecipeNo, ct);
            if (string.IsNullOrEmpty(json)) continue;
            try
            {
                var loaded = System.Text.Json.JsonSerializer.Deserialize<CuringRecipe>(json);
                if (loaded is not null)
                {
                    await _driver.UpdateRecipeAsync(recipe.RecipeNo, loaded, ct);
                }
            }
            catch
            {
                // 配置损坏时回退默认配方
            }
        }

        var snaps = await _driver.ReadAllAsync(0, ct);
        lock (_lock)
        {
            foreach (var s in snaps)
            {
                var recipe = _driver.Recipes.FirstOrDefault(r => r.RecipeNo == s.RecipeNo)
                             ?? _driver.Recipes.First();

                var state = new CuringChamberState
                {
                    ChamberNo = s.ChamberNo,
                    Name = s.Name,
                    Recipe = recipe,
                    Snapshot = s,
                    PeakTemp = s.TempC,
                };
                state.Progress = BuildProgress(recipe, s);
                state.RemainingMin = ComputeRemaining(recipe, s);

                _chambers.Add(state);
                _compliance[s.ChamberNo] = new ChamberCompliance(recipe, _rules);
                _batches[s.ChamberNo] = new BatchTracker
                {
                    Round = s.Round,
                    BatchNo = $"{s.ChamberNo}-B{s.Round:0000}",
                    InAt = s.TimestampUtc,
                    Peak = s.TempC,
                };
                state.BatchNo = _batches[s.ChamberNo].BatchNo;
            }
        }
    }

    /// <summary>推进一帧。tickSeconds 为真实经过秒数（2s）。</summary>
    public async Task PollOnceAsync(double tickSeconds, CancellationToken ct = default)
    {
        var snaps = await _driver.ReadAllAsync(tickSeconds, ct);
        var curvePoints = new List<(string, double, double, CuringStage, DateTimeOffset)>();
        var newSegments = new List<SegmentRow>();

        lock (_lock)
        {
            foreach (var s in snaps)
            {
                var t = s.TimestampUtc; // 驱动时间戳（模拟驱动为虚拟工艺时间，真实 S7 为真实墙钟）
                var state = _chambers.FirstOrDefault(c => c.ChamberNo == s.ChamberNo);
                if (state is null) continue;

                state.Snapshot = s;
                state.Online = true;

                // 配方可能被编辑更新，按配方号同步
                var latestRecipe = _driver.Recipes.FirstOrDefault(r => r.RecipeNo == s.RecipeNo);
                if (latestRecipe is not null) state.Recipe = latestRecipe;

                state.Points.Add(new CurvePoint(s.TempC, s.HumPct, s.Stage, t));
                if (state.Points.Count > 600) state.Points.RemoveAt(0);
                if (s.TempC > state.PeakTemp) state.PeakTemp = s.TempC;

                state.Progress = BuildProgress(state.Recipe, s);
                state.RemainingMin = ComputeRemaining(state.Recipe, s);

                // 批次轮次切换：上一轮结束 → 生成 6 片管片档案
                var bt = _batches[s.ChamberNo];
                if (bt.Round != s.Round)
                {
                    var te = StrengthEstimator.EquivalentAgeFromRecipe(state.Recipe);
                    var strength = StrengthEstimator.EstimateMpa(te);

                    for (var k = 1; k <= 6; k++)
                    {
                        // 累计时长 = 配方理论时长（工艺 720 min）
                        // 模拟驱动下 Driver 时间戳经过了加速，真实墙钟差仅 2-3 分钟；
                        // 真实 S7 驱动下 Driver 时间戳为真实墙钟差 ≈ 配方时长。
                        // 统一用配方理论时长，避免模拟时间加速导致时长异常。
                        var recipeTotalMin = state.Recipe.TotalMinutes;
                        newSegments.Add(new SegmentRow(
                            SegmentNo: $"{bt.BatchNo}-{k:00}",
                            BatchNo: bt.BatchNo,
                            ChamberNo: s.ChamberNo,
                            Spec: state.Recipe.Spec,
                            InAt: bt.InAt,
                            OutAt: t,
                            PeakTemp: Math.Round(bt.Peak, 1),
                            TotalMinutes: recipeTotalMin,
                            Status: "合格",
                            StrengthEstimate: strength));
                    }

                    bt = new BatchTracker
                    {
                        Round = s.Round,
                        BatchNo = $"{s.ChamberNo}-B{s.Round:0000}",
                        InAt = t,
                        Peak = s.TempC,
                    };
                    _batches[s.ChamberNo] = bt;
                }
                if (s.TempC > bt.Peak) bt.Peak = s.TempC;
                state.BatchNo = bt.BatchNo;

                curvePoints.Add((s.ChamberNo, s.TempC, s.HumPct, s.Stage, t));
            }
        }

        // 报警判定（在锁外执行 IO，状态机内部无锁但由单线程轮询调用）
        foreach (var s in snaps)
        {
            var t = s.TimestampUtc;
            if (!_compliance.TryGetValue(s.ChamberNo, out var comp)) continue;

            var transitions = comp.Evaluate(s, t);
            foreach (var tr in transitions)
            {
                if (tr.Kind == AlarmTransitionKind.Raised)
                {
                    await _store.InsertAlarmAsync(
                        tr.AlarmCode, s.ChamberNo, (int)tr.Level,
                        CuringAlarmCodes.Describe(tr.AlarmCode), t,
                        comp.LastTrigger(tr.AlarmCode), comp.LastThreshold(tr.AlarmCode), ct);
                }
                else
                {
                    await _store.ClearAlarmAsync(tr.AlarmCode, s.ChamberNo, t, ct);
                }
            }
        }

        if (newSegments.Count > 0)
        {
            await _store.InsertSegmentsAsync(newSegments, ct);

            // 模拟视觉检测：约 1/9 抽中"疑似缺陷"，其余合格（真实模型可改由 REST 上报）
            foreach (var seg in newSegments)
            {
                var suspicious = seg.SegmentNo.Sum(ch => ch) % 9 == 0;
                await _store.InsertQualityAsync(
                    seg.SegmentNo,
                    seg.OutAt ?? DateTimeOffset.UtcNow,
                    suspicious ? "疑似缺陷" : "合格",
                    suspicious ? "表面气孔" : null,
                    suspicious ? 0.72 : 0.98,
                    ct);
            }
        }

        // 曲线降采样落盘：每 15 帧（约 30 秒）一次
        _tick++;
        if (_tick % 15 == 0 && curvePoints.Count > 0)
        {
            await _store.AppendCurveAsync(curvePoints, ct);
        }

        await RefreshActiveAlarmsAsync(ct);
        Updated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>从库刷新活动报警并分配到各窑。</summary>
    public async Task<IReadOnlyList<CuringAlarmRow>> RefreshActiveAlarmsAsync(CancellationToken ct = default)
    {
        var rows = await _store.QueryOpenAlarmsAsync(ct);
        lock (_lock)
        {
            foreach (var st in _chambers)
            {
                st.ActiveAlarms.Clear();
                st.ActiveAlarms.AddRange(rows.Where(r => r.ChamberNo == st.ChamberNo));
            }
        }
        return rows;
    }

    public async Task<CuringKpi> GetKpiAsync(CancellationToken ct = default)
    {
        var segs = await _store.QuerySegmentsAsync(1000, ct);
        var alarms = await _store.QueryOpenAlarmsAsync(ct);

        int active;
        lock (_lock)
        {
            active = _chambers.Count(c => c.Snapshot.Stage != CuringStage.Completed);
        }

        var today = segs.Where(s => s.OutAt?.ToLocalTime().Date == DateTime.Today).ToList();
        var passRate = segs.Count == 0 ? 100.0 : segs.Count(s => s.Status == "合格") * 100.0 / segs.Count;
        var avgPeak = segs.Count == 0 ? 0 : segs.Average(s => s.PeakTemp ?? 0);

        return new CuringKpi(
            ActiveChambers: active,
            TodayOutput: today.Count,
            TotalSegments: segs.Count,
            PassRate: Math.Round(passRate, 1),
            ActiveAlarmCount: alarms.Count,
            AvgPeakTemp: Math.Round(avgPeak, 1));
    }

    public static string StageName(CuringStage stage) => stage switch
    {
        CuringStage.PreStop => "静停",
        CuringStage.Heating => "升温",
        CuringStage.Holding => "恒温",
        CuringStage.Cooling => "降温",
        _ => "完成",
    };

    private static List<CuringStageProgress> BuildProgress(CuringRecipe recipe, CuringChamberSnapshot s)
    {
        var list = new List<CuringStageProgress>(recipe.Stages.Count);
        foreach (var sp in recipe.Stages)
        {
            var done = (int)sp.Stage < (int)s.Stage;
            var current = sp.Stage == s.Stage;
            var elapsed = current ? s.StageElapsedMin : done ? sp.DurationMin : 0;
            list.Add(new CuringStageProgress(sp.Stage, StageName(sp.Stage), sp.DurationMin, elapsed, done, current));
        }
        return list;
    }

    private static int ComputeRemaining(CuringRecipe recipe, CuringChamberSnapshot s)
    {
        var done = 0;
        foreach (var sp in recipe.Stages)
        {
            if (sp.Stage == s.Stage)
            {
                done += s.StageElapsedMin;
                break;
            }
            done += sp.DurationMin;
        }
        return Math.Max(0, recipe.TotalMinutes - done);
    }

    private sealed class BatchTracker
    {
        public int Round { get; set; } = 1;
        public string BatchNo { get; set; } = "";
        public DateTimeOffset InAt { get; set; }
        public double Peak { get; set; }
    }
}
