namespace HydraulicMonitor.Contracts.Infrastructure;

/// <summary>
/// 报警事件仓储。遵守唯一未恢复约束：同一 AlarmCode 同时只允许一条 ClearedAt IS NULL。
/// </summary>
public interface IAlarmRepository
{
    /// <summary>新增 Raised 记录。返回自增 ID。</summary>
    Task<long> InsertRaisedAsync(AlarmEventRow row, CancellationToken ct = default);

    /// <summary>插入完整记录（归档搬运用，保留 ClearedAt/ClearValue/AckedAt 等全部字段）。返回自增 ID。</summary>
    Task<long> InsertFullAsync(AlarmEventRow row, CancellationToken ct = default);

    Task<int> MarkClearedAsync(
        string alarmCode,
        DateTimeOffset clearedAt,
        double? clearValue,
        string closeReason,
        CancellationToken ct = default);

    Task<int> MarkAckedAsync(
        string alarmCode,
        DateTimeOffset ackedAt,
        string ackedBy,
        CancellationToken ct = default);

    Task<IReadOnlyList<AlarmEventRow>> QueryOpenAsync(CancellationToken ct = default);

    Task<IReadOnlyList<AlarmEventRow>> QueryHistoryAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default);

    /// <summary>删除 cutoff 之前已恢复的历史报警（活动报警不删）。返回删除行数。</summary>
    Task<int> DeleteClearedBeforeAsync(DateTimeOffset cutoff, CancellationToken ct = default);

    /// <summary>删除区间内已恢复的历史报警（按月归档用）。返回删除行数。</summary>
    Task<int> DeleteClearedRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    /// <summary>统计区间内已恢复报警行数（归档行数校验用）。</summary>
    Task<long> CountClearedRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}
