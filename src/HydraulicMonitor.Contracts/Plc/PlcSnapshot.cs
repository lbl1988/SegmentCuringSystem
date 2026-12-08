namespace HydraulicMonitor.Contracts.Plc;

/// <summary>DB1 一次整块读取后的工程量快照。</summary>
public sealed record PlcSnapshot(
    double PressureMpa,
    double TemperatureC,
    int LevelPercent,
    bool PumpRunning,
    bool PumpFault,
    short Heartbeat,
    PlcSampleQuality Quality,
    DateTimeOffset TimestampUtc);
