namespace SegmentCuring.Domain.Alarms;

/// <summary>
/// 报警阈值，权威来源为 PLC 的 DB2。Clear 值为恢复回差值。
/// </summary>
public sealed record SegmentCuringThresholds(
    double PressureHi,
    double PressureHiClear,
    double TemperatureHi,
    double TemperatureHiClear,
    int LevelLo,
    int LevelLoClear)
{
    /// <summary>与 DB2 出厂默认值一致。</summary>
    public static SegmentCuringThresholds Default { get; } = new(
        PressureHi: 25.0,
        PressureHiClear: 24.0,
        TemperatureHi: 60.0,
        TemperatureHiClear: 58.0,
        LevelLo: 10,
        LevelLoClear: 15);
}
