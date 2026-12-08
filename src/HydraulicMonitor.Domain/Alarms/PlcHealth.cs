namespace HydraulicMonitor.Domain.Alarms;

/// <summary>PLC 数据健康状态。</summary>
public enum PlcHealth
{
    /// <summary>通信正常且 PLC 心跳在变化。</summary>
    Good = 0,

    /// <summary>通信中断，采样值不可信。</summary>
    CommunicationFault = 1,

    /// <summary>连接正常但心跳停滞，PLC 程序可能已停止。</summary>
    PlcStopped = 2,
}
