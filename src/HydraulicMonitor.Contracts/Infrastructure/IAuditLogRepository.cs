namespace HydraulicMonitor.Contracts.Infrastructure;

/// <summary>审计日志仓储。只允许插入与查询，不提供删除接口。</summary>
public interface IAuditLogRepository
{
    Task<long> InsertAsync(AuditLogRow row, CancellationToken ct = default);

    Task<IReadOnlyList<AuditLogRow>> QueryRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default);
}
