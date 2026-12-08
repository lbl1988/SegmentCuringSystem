namespace HydraulicMonitor.Contracts.Plc;

/// <summary>DB2 阈值配置。</summary>
public sealed record PlcThresholds(
    double PressureHi,
    double PressureHiClear,
    double TemperatureHi,
    double TemperatureHiClear,
    int LevelLo,
    int LevelLoClear,
    short ConfigVersion)
{
    /// <summary>与 DB2 出厂默认值一致。</summary>
    public static PlcThresholds Default { get; } = new(
        PressureHi: 25.0,
        PressureHiClear: 24.0,
        TemperatureHi: 60.0,
        TemperatureHiClear: 58.0,
        LevelLo: 10,
        LevelLoClear: 15,
        ConfigVersion: 1);
}
