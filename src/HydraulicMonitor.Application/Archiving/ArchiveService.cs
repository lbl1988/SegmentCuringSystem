using HydraulicMonitor.Contracts.Infrastructure;
using Serilog;

namespace HydraulicMonitor.Application.Archiving;

/// <summary>
/// 按月归档服务（规格书 8.4）：
///   选择月份 → 创建 Data/Archive/Hydraulic_yyyyMM.db（同 schema）
///   → 搬运该月 RealTimeData 与已恢复 AlarmEvent → 校验行数一致
///   → 从主库删除 → 审计留痕。
/// 活动报警（未恢复）不搬运；归档库不参与实时写入。
/// </summary>
public sealed class ArchiveService
{
    private readonly IRealTimeDataRepository _mainRt;
    private readonly IAlarmRepository _mainAlarms;
    private readonly IArchiveStoreFactory _archiveFactory;
    private readonly IAuditLogRepository _auditRepo;
    private readonly ILogger _log;
    private readonly TimeProvider _time;

    public ArchiveService(
        IRealTimeDataRepository mainRt,
        IAlarmRepository mainAlarms,
        IArchiveStoreFactory archiveFactory,
        IAuditLogRepository auditRepo,
        ILogger log,
        TimeProvider? timeProvider = null)
    {
        _mainRt = mainRt ?? throw new ArgumentNullException(nameof(mainRt));
        _mainAlarms = mainAlarms ?? throw new ArgumentNullException(nameof(mainAlarms));
        _archiveFactory = archiveFactory ?? throw new ArgumentNullException(nameof(archiveFactory));
        _auditRepo = auditRepo ?? throw new ArgumentNullException(nameof(auditRepo));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>归档结果。</summary>
    public sealed record ArchiveResult(
        string ArchiveFilePath,
        int RealTimeRows,
        int AlarmRows);

    /// <summary>
    /// 归档指定自然月（UTC）。归档文件已存在时抛错，避免覆盖历史归档。
    /// </summary>
    public async Task<ArchiveResult> ArchiveMonthAsync(
        int year,
        int month,
        string archiveDirectory,
        string operatorName,
        CancellationToken ct = default)
    {
        if (month is < 1 or > 12) throw new ArgumentOutOfRangeException(nameof(month));
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorName);

        // 月份区间 [from, to)
        var from = new DateTimeOffset(year, month, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddMonths(1).AddTicks(-1); // 闭区间结束

        Directory.CreateDirectory(archiveDirectory);
        var archivePath = Path.Combine(archiveDirectory, $"Hydraulic_{year:D4}{month:D2}.db");
        if (File.Exists(archivePath))
        {
            throw new InvalidOperationException($"归档文件已存在：{archivePath}。为避免覆盖历史归档，操作已中止。");
        }

        // 1. 读主库该月数据
        var rtRows = await _mainRt.QueryRangeAsync(from, to, ct).ConfigureAwait(false);
        var alarmRows = (await _mainAlarms.QueryHistoryAsync(from, to, ct).ConfigureAwait(false))
            .Where(a => a.ClearedAt is not null) // 活动报警不搬运
            .ToList();

        if (rtRows.Count == 0 && alarmRows.Count == 0)
        {
            throw new InvalidOperationException($"{year:D4}-{month:D2} 没有可归档的数据。");
        }

        // 2. 创建归档库并搬运
        await using var archive = _archiveFactory.Create(archivePath);
        await archive.InitializeAsync(ct).ConfigureAwait(false);

        if (rtRows.Count > 0)
        {
            await archive.RealTime.InsertBatchAsync(rtRows, ct).ConfigureAwait(false);
        }
        foreach (var row in alarmRows)
        {
            await archive.Alarms.InsertFullAsync(row, ct).ConfigureAwait(false);
        }

        // 3. 行数校验：归档库行数必须与主库读出的行数一致
        var archivedRtCount = await archive.RealTime.CountRangeAsync(from, to, ct).ConfigureAwait(false);
        var archivedAlarmCount = await archive.Alarms.CountClearedRangeAsync(from, to, ct).ConfigureAwait(false);

        if (archivedRtCount != rtRows.Count || archivedAlarmCount != alarmRows.Count)
        {
            // 校验失败：删除半成品归档文件，主库不动
            await archive.DisposeAsync();
            TryDelete(archivePath);
            await WriteAuditAsync(operatorName, "Fail",
                $"归档行数校验失败：实时 {archivedRtCount}/{rtRows.Count}，报警 {archivedAlarmCount}/{alarmRows.Count}。主库未改动。", ct)
                .ConfigureAwait(false);
            throw new InvalidOperationException("归档行数校验失败，已回滚（主库未改动）。");
        }

        // 4. 校验通过 → 主库删除该月数据
        var deletedRt = await _mainRt.DeleteRangeAsync(from, to, ct).ConfigureAwait(false);
        var deletedAlarms = await _mainAlarms.DeleteClearedRangeAsync(from, to, ct).ConfigureAwait(false);

        // 5. 审计留痕
        await WriteAuditAsync(operatorName, "Success",
            $"归档 {year:D4}-{month:D2} → {archivePath}：实时 {deletedRt} 行 / 历史报警 {deletedAlarms} 行", ct)
            .ConfigureAwait(false);

        _log.Information("按月归档完成：{Month} → {File}（实时 {Rt} 行，报警 {Al} 行）",
            $"{year:D4}-{month:D2}", archivePath, deletedRt, deletedAlarms);

        return new ArchiveResult(archivePath, deletedRt, deletedAlarms);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private async Task WriteAuditAsync(string user, string result, string message, CancellationToken ct)
    {
        try
        {
            await _auditRepo.InsertAsync(new AuditLogRow(
                Id: 0,
                TsUtc: _time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                UserName: user,
                Action: "Archive",
                Target: "RealTimeData+AlarmEvent",
                OldValue: null,
                NewValue: null,
                Result: result,
                Message: message), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "归档审计写入失败");
        }
    }
}
