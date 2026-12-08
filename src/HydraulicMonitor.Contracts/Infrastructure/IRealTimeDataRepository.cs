namespace HydraulicMonitor.Contracts.Infrastructure;

/// <summary>实时数据仓储。采样节流由调用方控制。</summary>
public interface IRealTimeDataRepository
{
    /// <summary>批量插入（Dapper 自动批处理）。返回受影响行数。</summary>
    Task<int> InsertBatchAsync(IReadOnlyList<RealTimeDataRow> rows, CancellationToken ct = default);

    Task<IReadOnlyList<RealTimeDataRow>> QueryRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default);

    Task<RealTimeDataRow?> QueryLatestAsync(CancellationToken ct = default);

    /// <summary>删除 cutoff 之前的所有记录（保留期清理用）。返回删除行数。</summary>
    Task<int> DeleteBeforeAsync(DateTimeOffset cutoff, CancellationToken ct = default);

    /// <summary>删除 [from, to] 区间内的记录（按月归档搬运后用）。返回删除行数。</summary>
    Task<int> DeleteRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    /// <summary>统计区间内行数（归档行数校验用）。</summary>
    Task<long> CountRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}
