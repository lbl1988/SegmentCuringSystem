using HydraulicMonitor.Domain.Alarms;
using Microsoft.Extensions.Logging;

namespace HydraulicMonitor.Curing;

/// <summary>
/// 养护采集编排服务：轮询模拟/真实驱动 → 推进合规判定 → 维护曲线与批次 → 落库。
/// 由 Web 端 HostedService 定时调用 PollOnceAsync。
/// </summary>
public sealed class CuringMonitorService
{
    private readonly ICuringDriver _driver;
    private readonly CuringStore _store;
    private readonly ILogger<CuringMonitorService> _logger;
    private readonly IReadOnlyList<AlarmRule> _rules;
    private readonly Dictionary<string, ChamberCompliance> _compliance = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BatchTracker> _batches = new(StringComparer.Ordinal);
    private readonly List<CuringChamberState> _chambers = new();
    private IReadOnlyList<CuringAlarmRow> _activeAlarms = Array.Empty<CuringAlarmRow>();
    private readonly object _lock = new();
    private readonly object _kpiLock = new();
    private int _tick;
    private int _nextBatchSeq = 1;

    private CuringKpi? _kpiCache;
    private DateTimeOffset _kpiCacheAt;
    private DateTimeOffset? _lastSuccessUtc;
    private DateTimeOffset? _lastAttemptUtc;

    public CuringMonitorService(ICuringDriver driver, CuringStore store, ILogger<CuringMonitorService> logger)
    {
        _driver = driver;
        _store = store;
        _logger = logger;
        _rules = CuringRuleSet.CreateDefault();
    }

    public event EventHandler? Updated;

    /// <summary>实时窑状态快照（线程安全的浅拷贝，元素内部集合也已做快照）。</summary>
    public IReadOnlyList<CuringChamberState> Chambers
    {
        get { lock (_lock) return _chambers.ToList(); }
    }

    /// <summary>当前活动报警（服务内存缓存，由轮询在状态变化时刷新，页面直接读取避免每个客户端每帧查库）。</summary>
    public IReadOnlyList<CuringAlarmRow> ActiveAlarms
    {
        get { lock (_lock) return _activeAlarms; }
    }

    /// <summary>驱动名称（用于健康检查与页面展示）。</summary>
    public string DriverName => _driver.GetType().Name;

    /// <summary>最近一次成功采集 UTC 时间。</summary>
    public DateTimeOffset? LastSuccessUtc => _lastSuccessUtc;

    /// <summary>最近一次采集尝试 UTC 时间。</summary>
    public DateTimeOffset? LastAttemptUtc => _lastAttemptUtc;

    /// <summary>最近一次采集是否已过期（超过 10 秒未成功）。</summary>
    public bool IsStale =>
        _lastSuccessUtc is not { } last || DateTimeOffset.UtcNow - last > TimeSpan.FromSeconds(10);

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

        // 批次号全局单调：从库内最大序号续接，重启后不会覆盖历史批次。
        _nextBatchSeq = await _store.GetMaxBatchSeqAsync(ct) + 1;

        IReadOnlyList<CuringChamberSnapshot> snaps;
        var online = true;
        try
        {
            snaps = await _driver.ReadAllAsync(0, ct);
            _lastSuccessUtc = DateTimeOffset.UtcNow;
        }
        catch (Exception ex)
        {
            // 首次采集失败不阻断启动：用离线占位快照建状态，交给托管服务后续重连。
            _logger.LogError(ex, "首次读取养护 PLC 失败，系统以离线模式启动");
            snaps = BuildOfflineSnapshots();
            online = false;
        }

        _lastAttemptUtc = DateTimeOffset.UtcNow;
        await RegisterChambersAsync(snaps, online, ct);

        try
        {
            await RefreshActiveAlarmsAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "初始化活动报警缓存失败");
        }
    }

    /// <summary>推进一帧。tickSeconds 为真实经过秒数（2s）。</summary>
    public async Task PollOnceAsync(double tickSeconds, CancellationToken ct = default)
    {
        _lastAttemptUtc = DateTimeOffset.UtcNow;

        IReadOnlyList<CuringChamberSnapshot> snaps;
        try
        {
            snaps = await _driver.ReadAllAsync(tickSeconds, ct);
            _lastSuccessUtc = DateTimeOffset.UtcNow;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取养护 PLC 失败，全部窑置离线");
            await HandleCommFailureAsync(ct);
            return;
        }

        var curvePoints = new List<(string, double, double, CuringStage, DateTimeOffset)>();
        var pending = new List<PendingBatch>();
        var recipeRebuilt = new List<string>();

        lock (_lock)
        {
            foreach (var s in snaps)
            {
                var t = s.TimestampUtc; // 驱动时间戳（模拟驱动为虚拟工艺时间，真实 S7 为真实墙钟）
                var state = _chambers.FirstOrDefault(c => c.ChamberNo == s.ChamberNo);
                if (state is null) continue;

                state.Snapshot = s;
                state.Online = true;

                // 配方热更：配方被编辑后立即重建该窑状态机，报警阈值随之生效。
                var latestRecipe = _driver.Recipes.FirstOrDefault(r => r.RecipeNo == s.RecipeNo);
                if (latestRecipe is not null && !Equals(state.Recipe, latestRecipe))
                {
                    state.Recipe = latestRecipe;
                    _compliance[s.ChamberNo] = new ChamberCompliance(latestRecipe, _rules);
                    recipeRebuilt.Add(s.ChamberNo);
                }

                state.AddPoint(new CurvePoint(s.TempC, s.HumPct, s.Stage, t));
                if (s.TempC > state.PeakTemp) state.PeakTemp = s.TempC;

                state.Progress = BuildProgress(state.Recipe, s).ToArray();
                state.RemainingMin = ComputeRemaining(state.Recipe, s);

                // 批次轮次切换：上一轮结束 → 生成 6 片管片档案 + 新批次记录
                var bt = _batches[s.ChamberNo];
                if (bt.Round != s.Round)
                {
                    var te = StrengthEstimator.EquivalentAgeFromRecipe(state.Recipe);
                    var strength = StrengthEstimator.EstimateMpa(te);
                    var seq = _nextBatchSeq + pending.Count;
                    var newBatch = new CuringBatchRow(
                        BatchNo: $"{s.ChamberNo}-B{seq:0000}",
                        ChamberNo: s.ChamberNo,
                        RoundNo: s.Round,
                        RecipeNo: state.Recipe.RecipeNo,
                        StartedAt: t,
                        EndedAt: null,
                        PeakTemp: Math.Round(s.TempC, 1));

                    var rows = new List<SegmentRow>(6);
                    for (var k = 1; k <= 6; k++)
                    {
                        // 累计时长 = 配方理论时长（工艺 720 min）。模拟驱动时间戳经过加速，
                        // 真实墙钟差仅 2-3 分钟；真实 S7 驱动下时间戳为真实墙钟差 ≈ 配方时长。
                        rows.Add(new SegmentRow(
                            SegmentNo: $"{newBatch.BatchNo}-{k:00}",
                            BatchNo: newBatch.BatchNo,
                            ChamberNo: s.ChamberNo,
                            Spec: state.Recipe.Spec,
                            InAt: bt.InAt,
                            OutAt: t,
                            PeakTemp: Math.Round(bt.Peak, 1),
                            TotalMinutes: state.Recipe.TotalMinutes,
                            Status: "合格",
                            StrengthEstimate: strength));
                    }

                    // 注意：这里不替换内存 tracker，只有落库成功后才提交（失败会在下一帧重试）。
                    pending.Add(new PendingBatch(
                        ChamberNo: s.ChamberNo,
                        NewBatch: newBatch,
                        Segments: rows,
                        EndedBatchNo: bt.BatchNo,
                        EndedAt: t,
                        EndedPeak: Math.Round(bt.Peak, 1),
                        NewInAt: t,
                        NewPeak: s.TempC,
                        NewRound: s.Round));
                }
                else if (s.TempC > bt.Peak)
                {
                    bt.Peak = s.TempC;
                }
                state.BatchNo = bt.BatchNo;

                curvePoints.Add((s.ChamberNo, s.TempC, s.HumPct, s.Stage, t));
            }
        }

        // 配方热更后清掉该窑未恢复报警，避免旧状态机残留的幽灵报警。
        foreach (var chamberNo in recipeRebuilt)
        {
            try
            {
                await _store.ClearChamberAlarmsAsync(chamberNo, DateTimeOffset.UtcNow, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "配方热更后清理报警失败：{Chamber}", chamberNo);
            }
        }

        // 批次与管片落库：成功后才提交内存批次；失败保留旧 tracker，下一帧以相同批次号重试。
        foreach (var p in pending)
        {
            try
            {
                await _store.SaveBatchCompletionAsync(
                    p.NewBatch, p.Segments, p.EndedBatchNo, p.EndedAt, p.EndedPeak, ct);

                lock (_lock)
                {
                    _batches[p.ChamberNo] = new BatchTracker
                    {
                        Round = p.NewRound,
                        BatchNo = p.NewBatch.BatchNo,
                        InAt = p.NewInAt,
                        Peak = p.NewPeak,
                    };
                    var seqNo = int.Parse(p.NewBatch.BatchNo[(p.NewBatch.BatchNo.LastIndexOf("-B", StringComparison.Ordinal) + 2)..]);
                    if (_nextBatchSeq <= seqNo) _nextBatchSeq = seqNo + 1;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "批次落库失败，下一帧重试：{Batch}", p.NewBatch.BatchNo);
            }
        }

        // 报警判定（在锁外执行 IO，状态机内部无锁但由单线程轮询调用）
        var hadAlarmChange = false;
        foreach (var s in snaps)
        {
            if (!_compliance.TryGetValue(s.ChamberNo, out var comp)) continue;

            try
            {
                foreach (var tr in comp.EvaluateProcess(s, s.TimestampUtc))
                {
                    hadAlarmChange |= await ApplyTransitionAsync(tr, s.ChamberNo, s.TimestampUtc, comp, ct);
                }
                foreach (var tr in comp.EvaluateSystem(true, s.TimestampUtc))
                {
                    hadAlarmChange |= await ApplyTransitionAsync(tr, s.ChamberNo, s.TimestampUtc, comp, ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "养护报警判定失败：{Chamber}", s.ChamberNo);
            }
        }

        if (pending.Count > 0)
        {
            foreach (var seg in pending.SelectMany(p => p.Segments))
            {
                try
                {
                    // 模拟视觉检测：约 1/9 抽中"疑似缺陷"，其余合格（真实模型可改由 REST 上报）
                    var suspicious = seg.SegmentNo.Sum(ch => ch) % 9 == 0;
                    await _store.InsertQualityAsync(
                        seg.SegmentNo,
                        seg.OutAt ?? DateTimeOffset.UtcNow,
                        suspicious ? "疑似缺陷" : "合格",
                        suspicious ? "表面气孔" : null,
                        suspicious ? 0.72 : 0.98,
                        ct);
                    if (suspicious)
                    {
                        await _store.UpdateSegmentStatusAsync(seg.SegmentNo, "待复检", ct);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "质检记录落库失败：{Segment}", seg.SegmentNo);
                }
            }
        }

        // 曲线降采样落盘：每 15 帧（约 45 秒）一次，减少免费实例的磁盘写入
        _tick++;
        if (_tick % 15 == 0 && curvePoints.Count > 0)
        {
            try
            {
                await _store.AppendCurveAsync(curvePoints, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "曲线落盘失败");
            }
        }

        try
        {
            // 只在报警状态变化时查库；另外每 90 秒兜底同步一次（覆盖页面确认等外部变更）。
            if (hadAlarmChange || _tick % 30 == 0)
            {
                await RefreshActiveAlarmsAsync(ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "刷新活动报警失败");
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>从库刷新活动报警缓存并分配到各窑。</summary>
    public async Task<IReadOnlyList<CuringAlarmRow>> RefreshActiveAlarmsAsync(CancellationToken ct = default)
    {
        var rows = await _store.QueryOpenAlarmsAsync(ct);
        lock (_lock)
        {
            _activeAlarms = rows;
            foreach (var st in _chambers)
            {
                st.SetActiveAlarms(rows.Where(r => r.ChamberNo == st.ChamberNo));
            }
        }
        return rows;
    }

    public async Task<CuringKpi> GetKpiAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_kpiLock)
        {
            // KPI 含全表聚合（累计/合格/平均峰值），30 秒缓存可显著降低免费实例的 CPU；
            // 大屏上的累计值本来就不需要秒级刷新。
            if (_kpiCache is not null && now - _kpiCacheAt < TimeSpan.FromSeconds(30))
            {
                return _kpiCache;
            }
        }

        var localNow = TimeZoneInfo.ConvertTime(now, ShanghaiTz);
        var today = localNow.Date;
        var startLocal = new DateTimeOffset(today, ShanghaiTz.GetUtcOffset(today));
        var startUtc = startLocal.ToUniversalTime();

        var stats = await _store.QueryKpiStatsAsync(
            startUtc, startUtc.AddDays(1), ShanghaiTz.GetUtcOffset(today), 7, ct);
        var activeAlarmCount = ActiveAlarms.Count;

        int active;
        lock (_lock)
        {
            active = _chambers.Count(c => c.Snapshot.Stage != CuringStage.Completed);
        }

        var passRate = stats.TotalSegments == 0 ? 100.0 : stats.PassCount * 100.0 / stats.TotalSegments;
        var kpi = new CuringKpi(
            ActiveChambers: active,
            TodayOutput: stats.TodayOutput,
            TotalSegments: stats.TotalSegments,
            PassRate: Math.Round(passRate, 1),
            ActiveAlarmCount: activeAlarmCount,
            AvgPeakTemp: Math.Round(stats.AvgPeakTemp ?? 0, 1),
            DailyOutput: stats.DailyOutput);

        lock (_kpiLock)
        {
            _kpiCache = kpi;
            _kpiCacheAt = now;
        }
        return kpi;
    }

    public static string StageName(CuringStage stage) => stage switch
    {
        CuringStage.PreStop => "静停",
        CuringStage.Heating => "升温",
        CuringStage.Holding => "恒温",
        CuringStage.Cooling => "降温",
        _ => "完成",
    };

    // ----------------------------------------------------------------
    // 内部
    // ----------------------------------------------------------------

    private static readonly TimeZoneInfo ShanghaiTz = ResolveShanghaiTimeZone();

    private static TimeZoneInfo ResolveShanghaiTimeZone()
    {
        foreach (var id in new[] { "Asia/Shanghai", "China Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch { /* 尝试下一个 ID */ }
        }
        return TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), "CST", "CST");
    }

    private async Task RegisterChambersAsync(
        IReadOnlyList<CuringChamberSnapshot> snaps, bool online, CancellationToken ct)
    {
        var pending = new List<CuringBatchRow>();
        lock (_lock)
        {
            foreach (var s in snaps)
            {
                var recipe = _driver.Recipes.FirstOrDefault(r => r.RecipeNo == s.RecipeNo)
                             ?? _driver.Recipes.FirstOrDefault()
                             ?? CuringRecipe.CreateDefault();

                var state = new CuringChamberState
                {
                    ChamberNo = s.ChamberNo,
                    Name = s.Name,
                    Recipe = recipe,
                    Snapshot = s,
                    PeakTemp = s.TempC,
                    Online = online,
                };
                state.Progress = BuildProgress(recipe, s).ToArray();
                state.RemainingMin = ComputeRemaining(recipe, s);

                var batch = new CuringBatchRow(
                    BatchNo: $"{s.ChamberNo}-B{_nextBatchSeq++:0000}",
                    ChamberNo: s.ChamberNo,
                    RoundNo: s.Round,
                    RecipeNo: recipe.RecipeNo,
                    StartedAt: s.TimestampUtc,
                    EndedAt: null,
                    PeakTemp: s.TempC);

                _chambers.Add(state);
                _compliance[s.ChamberNo] = new ChamberCompliance(recipe, _rules);
                _batches[s.ChamberNo] = new BatchTracker
                {
                    Round = s.Round,
                    BatchNo = batch.BatchNo,
                    InAt = s.TimestampUtc,
                    Peak = s.TempC,
                };
                state.BatchNo = batch.BatchNo;
                pending.Add(batch);
            }
        }

        foreach (var batch in pending)
        {
            try
            {
                await _store.UpsertBatchAsync(batch, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "初始化批次记录失败：{Batch}", batch.BatchNo);
            }
        }
    }

    private IReadOnlyList<CuringChamberSnapshot> BuildOfflineSnapshots()
    {
        var recipe = _driver.Recipes.FirstOrDefault() ?? CuringRecipe.CreateDefault();
        var now = DateTimeOffset.UtcNow;
        var list = new List<CuringChamberSnapshot>(_driver.ChamberCount);
        for (var i = 0; i < _driver.ChamberCount; i++)
        {
            var no = $"{i + 1:00}";
            list.Add(new CuringChamberSnapshot(
                ChamberNo: no,
                Name: $"养护窑 {i + 1}",
                TempC: 0,
                HumPct: 0,
                Stage: CuringStage.PreStop,
                StageElapsedMin: 0,
                StagePlannedMin: 0,
                TempRateCPerHour: 0,
                DoorClosed: false,
                FanRunning: false,
                SteamValveOpen: false,
                Fault: false,
                Heartbeat: 0,
                RecipeNo: recipe.RecipeNo,
                Round: 1,
                TimestampUtc: now));
        }
        return list;
    }

    private async Task HandleCommFailureAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            foreach (var st in _chambers) st.Online = false;
        }

        foreach (var st in Chambers)
        {
            if (!_compliance.TryGetValue(st.ChamberNo, out var comp)) continue;
            try
            {
                foreach (var tr in comp.EvaluateSystem(false, now))
                {
                    await ApplyTransitionAsync(tr, st.ChamberNo, now, comp, ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "通信中断报警判定失败：{Chamber}", st.ChamberNo);
            }
        }

        try
        {
            await RefreshActiveAlarmsAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "通信中断后刷新活动报警失败");
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }

    private async Task<bool> ApplyTransitionAsync(
        AlarmTransition tr, string chamberNo, DateTimeOffset at,
        ChamberCompliance comp, CancellationToken ct)
    {
        try
        {
            if (tr.Kind == AlarmTransitionKind.Raised)
            {
                await _store.InsertAlarmAsync(
                    tr.AlarmCode, chamberNo, (int)tr.Level,
                    CuringAlarmCodes.Describe(tr.AlarmCode), at,
                    comp.LastTrigger(tr.AlarmCode), comp.LastThreshold(tr.AlarmCode), ct);
            }
            else
            {
                await _store.ClearAlarmAsync(tr.AlarmCode, chamberNo, at, ct);
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "报警落库失败：{Code} {Chamber}", tr.AlarmCode, chamberNo);
            return false;
        }
    }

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

    private sealed record PendingBatch(
        string ChamberNo,
        CuringBatchRow NewBatch,
        IReadOnlyList<SegmentRow> Segments,
        string EndedBatchNo,
        DateTimeOffset EndedAt,
        double EndedPeak,
        DateTimeOffset NewInAt,
        double NewPeak,
        int NewRound);
}
