namespace HydraulicMonitor.Curing;

/// <summary>管片蒸养四阶段。</summary>
public enum CuringStage
{
    PreStop = 0,   // 静停（预养）
    Heating = 1,   // 升温
    Holding = 2,   // 恒温
    Cooling = 3,   // 降温
    Completed = 4, // 完成
}

/// <summary>单个养护阶段的工艺规格。</summary>
public sealed record CuringStageSpec(
    CuringStage Stage,
    double TargetTempC,
    double TargetHumPct,
    int DurationMin,
    double MaxRateUpCPerHour,
    double MaxRateDownCPerHour);

/// <summary>养护配方（分阶段）。不同规格/窑可使用不同配方。</summary>
public sealed record CuringRecipe(
    string RecipeNo,
    string Name,
    string Spec,
    IReadOnlyList<CuringStageSpec> Stages)
{
    public int TotalMinutes => Stages.Sum(s => s.DurationMin);

    /// <summary>默认配方：静停 120min → 升温至 55℃ → 恒温 240min → 降温至 25℃。</summary>
    public static CuringRecipe CreateDefault(
        string recipeNo = "R-01",
        string name = "标准蒸养",
        string spec = "Φ6.2m 管片") => new(recipeNo, name, spec, new[]
        {
            new CuringStageSpec(CuringStage.PreStop, 25, 60, 120, 15, 10),
            new CuringStageSpec(CuringStage.Heating, 55, 85, 180, 15, 10),
            new CuringStageSpec(CuringStage.Holding, 55, 92, 240, 15, 10),
            new CuringStageSpec(CuringStage.Cooling, 25, 60, 180, 15, 10),
        });
}

/// <summary>一次窑内采样（模拟驱动或真实 S7 驱动产出）。</summary>
public sealed record CuringChamberSnapshot(
    string ChamberNo,
    string Name,
    double TempC,
    double HumPct,
    CuringStage Stage,
    int StageElapsedMin,
    int StagePlannedMin,
    double TempRateCPerHour,
    bool DoorClosed,
    bool FanRunning,
    bool SteamValveOpen,
    bool Fault,
    int Heartbeat,
    string RecipeNo,
    int Round,
    DateTimeOffset TimestampUtc);

/// <summary>阶段进度（用于甘特与剩余时间）。</summary>
public sealed record CuringStageProgress(
    CuringStage Stage,
    string StageName,
    int PlannedMin,
    int ElapsedMin,
    bool Done,
    bool Current);

/// <summary>曲线采样点。</summary>
public sealed record CurvePoint(double TempC, double HumPct, CuringStage Stage, DateTimeOffset AtUtc);

/// <summary>报警记录行（页面与存储共用）。</summary>
public sealed record CuringAlarmRow(
    long Id,
    string AlarmCode,
    string ChamberNo,
    int Level,
    string Message,
    DateTimeOffset RaisedAt,
    DateTimeOffset? ClearedAt,
    DateTimeOffset? AckedAt,
    string? AckedBy,
    double? TriggerValue,
    double? Threshold);

/// <summary>养护批次（持久化，批次号全局单调递增，避免重启后覆盖历史）。</summary>
public sealed record CuringBatchRow(
    string BatchNo,
    string ChamberNo,
    int RoundNo,
    string RecipeNo,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    double? PeakTemp);

/// <summary>单片管片追溯档案。</summary>
public sealed record SegmentRow(
    string SegmentNo,
    string BatchNo,
    string ChamberNo,
    string Spec,
    DateTimeOffset InAt,
    DateTimeOffset? OutAt,
    double? PeakTemp,
    int? TotalMinutes,
    string Status,
    double? StrengthEstimate = null);

/// <summary>质检复核流水（每次放行/退回/改判都追加一条）。</summary>
public sealed record QualityReviewLogRow(
    long Id,
    long InspectionId,
    string SegmentNo,
    string ReviewedBy,
    DateTimeOffset ReviewedAt,
    string ReviewResult);

/// <summary>AI/人工质检记录。</summary>
public sealed record QualityInspectionRow(
    long Id,
    string SegmentNo,
    DateTimeOffset CheckedAt,
    string Result,
    string? DefectType,
    double? Confidence,
    string? ReviewedBy,
    DateTimeOffset? ReviewedAt,
    string? ReviewResult);

/// <summary>
/// 单窑运行状态（服务内存态，供页面实时读取）。
/// Points / ActiveAlarms 由采集线程写、UI 线程读，必须通过方法访问并返回快照，
/// 避免跨线程枚举时出现 "Collection was modified"。
/// </summary>
public sealed class CuringChamberState
{
    private readonly object _pointsLock = new();
    private readonly object _alarmsLock = new();
    private readonly List<CurvePoint> _points = new();
    private CurvePoint[]? _pointsSnapshot;
    private readonly List<CuringAlarmRow> _activeAlarms = new();

    public required string ChamberNo { get; init; }
    public required string Name { get; init; }
    public CuringRecipe Recipe { get; set; } = CuringRecipe.CreateDefault();

    public CuringChamberSnapshot Snapshot { get; set; } = null!;
    public CuringStageProgress[] Progress { get; set; } = Array.Empty<CuringStageProgress>();

    /// <summary>曲线点快照（线程安全，返回副本）。</summary>
    public IReadOnlyList<CurvePoint> Points
    {
        // 页面一次渲染可能多次读取 Points；缓存快照，仅在追加新点时失效，避免重复复制整条曲线。
        get { lock (_pointsLock) return _pointsSnapshot ??= _points.ToArray(); }
    }

    public int PointCount
    {
        get { lock (_pointsLock) return _points.Count; }
    }

    /// <summary>活动报警快照（线程安全，返回副本）。</summary>
    public IReadOnlyList<CuringAlarmRow> ActiveAlarms
    {
        get { lock (_alarmsLock) return _activeAlarms.ToArray(); }
    }

    public string BatchNo { get; set; } = "";
    public int RemainingMin { get; set; }
    public bool Online { get; set; } = true;
    public double PeakTemp { get; set; }

    public bool HasActiveAlarm
    {
        get { lock (_alarmsLock) return _activeAlarms.Count > 0; }
    }

    /// <summary>追加曲线点，超过容量时丢弃最旧的点。</summary>
    public void AddPoint(CurvePoint point, int capacity = 600)
    {
        lock (_pointsLock)
        {
            _points.Add(point);
            if (_points.Count > capacity) _points.RemoveAt(0);
            _pointsSnapshot = null;
        }
    }

    /// <summary>整体替换活动报警集合。</summary>
    public void SetActiveAlarms(IEnumerable<CuringAlarmRow> rows)
    {
        lock (_alarmsLock)
        {
            _activeAlarms.Clear();
            _activeAlarms.AddRange(rows);
        }
    }
}

/// <summary>看板 KPI 汇总。DailyOutput 为最近 7 天按东八区口径的完工数（旧→新）。</summary>
public sealed record CuringKpi(
    int ActiveChambers,
    int TodayOutput,
    int TotalSegments,
    double PassRate,
    int ActiveAlarmCount,
    double AvgPeakTemp,
    IReadOnlyList<int>? DailyOutput = null);

/// <summary>KPI 聚合查询结果（一次 SQL 得到，避免取 1000 行再统计）。</summary>
public sealed record CuringKpiStats(
    int TotalSegments,
    int TodayOutput,
    int PassCount,
    double? AvgPeakTemp,
    IReadOnlyList<int> DailyOutput);
