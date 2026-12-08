namespace HydraulicMonitor.Curing;

/// <summary>养护域报警代码。</summary>
public static class CuringAlarmCodes
{
    public const string OverTemp = "ALM-CURE-OVERTEMP";
    public const string LowTemp = "ALM-CURE-LOWTEMP";
    public const string LowHum = "ALM-CURE-LOWHUM";
    public const string HeatFast = "ALM-CURE-HEATFAST";
    public const string CoolFast = "ALM-CURE-COOLFAST";
    public const string PreStopShort = "ALM-CURE-PRESTOP";
    public const string DeltaT = "ALM-CURE-DELTAT";
    public const string DoorOpen = "ALM-CURE-DOOR";
    public const string Steam = "ALM-CURE-STEAM";
    public const string Fault = "ALM-CURE-FAULT";
    public const string CommLoss = "ALM-COMM-LOSS";

    /// <summary>报警代码的中文说明，用于提示与落库。</summary>
    public static string Describe(string code) => code switch
    {
        OverTemp => "恒温段超温",
        LowTemp => "恒温段温度不足",
        LowHum => "恒温段湿度不足",
        HeatFast => "升温速率超限",
        CoolFast => "降温速率超限",
        PreStopShort => "静停时间不足",
        DeltaT => "出窑温差超限",
        DoorOpen => "养护阶段窑门未关",
        Steam => "蒸汽阀未开启",
        Fault => "现场设备故障",
        CommLoss => "与 PLC 通信中断",
        _ => code,
    };
}
