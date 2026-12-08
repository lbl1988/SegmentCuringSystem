namespace HydraulicMonitor.Contracts.Plc;

/// <summary>
/// PLC 驱动契约。实现负责连接、整块读取与阈值写入，不做报警判断。
/// </summary>
public interface IPlcDriver : IAsyncDisposable
{
    PlcConnectionState ConnectionState { get; }

    event EventHandler<PlcConnectionState>? ConnectionStateChanged;

    Task ConnectAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);

    /// <summary>读取 DB1 全部点位，失败时抛出异常。</summary>
    Task<PlcSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>读取 DB2 阈值配置。</summary>
    Task<PlcThresholds> ReadThresholdsAsync(CancellationToken cancellationToken = default);

    /// <summary>整块写入 DB2 并递增 ConfigVersion，实现需自行回读校验。</summary>
    Task WriteThresholdsAsync(PlcThresholds thresholds, CancellationToken cancellationToken = default);
}
