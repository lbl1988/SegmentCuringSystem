namespace HydraulicMonitor.Domain.Alarms;

/// <summary>报警代码常量，与规格书 7.1 规则表一致。</summary>
public static class AlarmCodes
{
    public const string PressureHigh = "ALM-PRESS-HI";

    public const string TemperatureHigh = "ALM-TEMP-HI";

    public const string LevelLow = "ALM-LEVEL-LO";

    public const string PumpFault = "ALM-PUMP-FAULT";

    public const string CommunicationLoss = "ALM-COMM-LOSS";

    public const string PlcStopped = "ALM-PLC-STOP";
}
