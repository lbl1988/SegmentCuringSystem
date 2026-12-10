namespace SegmentCuring.Contracts.Infrastructure;

/// <summary>
/// 归档库抽象：与主库同 schema 的独立 SQLite 文件（SegmentCuring_yyyyMM.db）。
/// 由 Infrastructure 实现，Application 层通过本接口操作归档库而不依赖具体存储。
/// </summary>
public interface IArchiveStore : IAsyncDisposable
{
    IRealTimeDataRepository RealTime { get; }
    IAlarmRepository Alarms { get; }

    /// <summary>创建归档文件并执行 schema 迁移（幂等）。</summary>
    Task InitializeAsync(CancellationToken ct = default);
}

/// <summary>归档库工厂：按文件路径创建归档库实例。</summary>
public interface IArchiveStoreFactory
{
    IArchiveStore Create(string archiveFilePath);
}
