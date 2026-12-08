namespace HydraulicMonitor.Domain.Alarms;

/// <summary>一次采样的工程量快照。换算已在 PLC 侧完成。</summary>
public readonly record struct HydraulicSnapshot(
    double PressureMpa,
    double TemperatureC,
    int LevelPercent,
    bool PumpRunning,
    bool PumpFault);
