namespace HydraulicMonitor.Contracts.Plc;

/// <summary>PLC 连接状态。</summary>
public enum PlcConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Faulted = 3,
}
