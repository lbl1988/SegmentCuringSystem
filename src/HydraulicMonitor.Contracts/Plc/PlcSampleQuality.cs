namespace HydraulicMonitor.Contracts.Plc;

/// <summary>采样数据质量。</summary>
public enum PlcSampleQuality
{
    Good = 0,

    /// <summary>连接正常但心跳停滞，数据可能未刷新。</summary>
    Stale = 1,

    /// <summary>数值超出物理量程，视为坏值。</summary>
    Bad = 2,
}
