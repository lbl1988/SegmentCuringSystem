using System.Data;
using Dapper;
using HydraulicMonitor.Contracts.Infrastructure;
using HydraulicMonitor.Infrastructure.Database;

namespace HydraulicMonitor.Infrastructure.Repositories;

public sealed class SqliteAlarmRepository : IAlarmRepository
{
    private readonly SqliteDatabase _db;

    public SqliteAlarmRepository(SqliteDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<long> InsertRaisedAsync(AlarmEventRow row, CancellationToken ct = default)
    {
        if (row is null) throw new ArgumentNullException(nameof(row));
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        // last_insert_rowid() 必须和 INSERT 在同一 connection
        return await _db.RunInTransactionAsync<long>(async (conn, tx, _) =>
        {
            await conn.ExecuteAsync(
                @"INSERT INTO AlarmEvent
                    (AlarmCode, Level, TagName, Message, Threshold, TriggerValue,
                     RaisedAt, ClearedAt, ClearValue, CloseReason, AckedAt, AckedBy, Source)
                  VALUES
                    (@AlarmCode, @Level, @TagName, @Message, @Threshold, @TriggerValue,
                     @RaisedAt, @ClearedAt, @ClearValue, @CloseReason, @AckedAt, @AckedBy, @Source);",
                new
                {
                    row.AlarmCode, row.Level, row.TagName, row.Message,
                    row.Threshold, row.TriggerValue, row.RaisedAt,
                    ClearedAt = (string?)null,
                    ClearValue = (double?)null,
                    CloseReason = (string?)null,
                    AckedAt = (string?)null,
                    AckedBy = (string?)null,
                    row.Source,
                },
                tx,
                commandType: CommandType.Text).ConfigureAwait(false);

            return await conn.QueryFirstAsync<long>(
                "SELECT last_insert_rowid();",
                transaction: tx,
                commandType: CommandType.Text);
        }, ct).ConfigureAwait(false);
    }

    public async Task<long> InsertFullAsync(AlarmEventRow row, CancellationToken ct = default)
    {
        if (row is null) throw new ArgumentNullException(nameof(row));
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        // 归档搬运：保留全部字段（含 ClearedAt/ClearValue/CloseReason/AckedAt/AckedBy）
        return await _db.RunInTransactionAsync<long>(async (conn, tx, _) =>
        {
            await conn.ExecuteAsync(
                @"INSERT INTO AlarmEvent
                    (AlarmCode, Level, TagName, Message, Threshold, TriggerValue,
                     RaisedAt, ClearedAt, ClearValue, CloseReason, AckedAt, AckedBy, Source)
                  VALUES
                    (@AlarmCode, @Level, @TagName, @Message, @Threshold, @TriggerValue,
                     @RaisedAt, @ClearedAt, @ClearValue, @CloseReason, @AckedAt, @AckedBy, @Source);",
                new
                {
                    row.AlarmCode, row.Level, row.TagName, row.Message,
                    row.Threshold, row.TriggerValue, row.RaisedAt,
                    row.ClearedAt, row.ClearValue, row.CloseReason,
                    row.AckedAt, row.AckedBy, row.Source,
                },
                tx,
                commandType: CommandType.Text).ConfigureAwait(false);

            return await conn.QueryFirstAsync<long>(
                "SELECT last_insert_rowid();",
                transaction: tx,
                commandType: CommandType.Text);
        }, ct).ConfigureAwait(false);
    }

    public async Task<int> MarkClearedAsync(
        string alarmCode,
        DateTimeOffset clearedAt,
        double? clearValue,
        string closeReason,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(alarmCode)) throw new ArgumentException(nameof(alarmCode));

        await _db.InitializeAsync(ct).ConfigureAwait(false);

        var affected = await _db.RunInTransactionAsync<int>(async (conn, tx, _) =>
        {
            var result = await conn.ExecuteAsync(
                @"UPDATE AlarmEvent
                      SET ClearedAt   = @ClearedAt,
                          ClearValue  = @ClearValue,
                          CloseReason = @CloseReason
                    WHERE AlarmCode = @AlarmCode
                      AND ClearedAt IS NULL;",
                new
                {
                    AlarmCode = alarmCode,
                    ClearedAt = clearedAt.ToIsoString(),
                    ClearValue = clearValue,
                    CloseReason = closeReason,
                },
                tx,
                commandType: CommandType.Text).ConfigureAwait(false);

            return result;
        }, ct).ConfigureAwait(false);

        return affected;
    }

    public async Task<int> MarkAckedAsync(
        string alarmCode,
        DateTimeOffset ackedAt,
        string ackedBy,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(alarmCode)) throw new ArgumentException(nameof(alarmCode));
        if (string.IsNullOrWhiteSpace(ackedBy)) throw new ArgumentException(nameof(ackedBy));

        await _db.InitializeAsync(ct).ConfigureAwait(false);

        var affected = await _db.RunInTransactionAsync<int>(async (conn, tx, _) =>
        {
            var result = await conn.ExecuteAsync(
                @"UPDATE AlarmEvent
                      SET AckedAt = @AckedAt,
                          AckedBy = @AckedBy
                    WHERE AlarmCode = @AlarmCode
                      AND ClearedAt IS NULL;",
                new
                {
                    AlarmCode = alarmCode,
                    AckedAt = ackedAt.ToIsoString(),
                    AckedBy = ackedBy,
                },
                tx,
                commandType: CommandType.Text).ConfigureAwait(false);

            return result;
        }, ct).ConfigureAwait(false);

        return affected;
    }

    public async Task<IReadOnlyList<AlarmEventRow>> QueryOpenAsync(CancellationToken ct = default)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        using var reader = _db.CreateReader();
        var rows = (await reader.QueryAsync<AlarmEventRow>(
            @"SELECT Id, AlarmCode, Level, TagName, Message, Threshold, TriggerValue,
                     RaisedAt, ClearedAt, ClearValue, CloseReason, AckedAt, AckedBy, Source
                FROM AlarmEvent
               WHERE ClearedAt IS NULL
               ORDER BY RaisedAt ASC;",
            commandType: CommandType.Text)).ToList();

        return rows;
    }

    public async Task<IReadOnlyList<AlarmEventRow>> QueryHistoryAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        using var reader = _db.CreateReader();
        var rows = (await reader.QueryAsync<AlarmEventRow>(
            @"SELECT Id, AlarmCode, Level, TagName, Message, Threshold, TriggerValue,
                     RaisedAt, ClearedAt, ClearValue, CloseReason, AckedAt, AckedBy, Source
                FROM AlarmEvent
               WHERE RaisedAt >= @FromTs AND RaisedAt <= @ToTs
               ORDER BY RaisedAt DESC;",
            new
            {
                FromTs = from.ToIsoString(),
                ToTs = to.ToIsoString()
            },
            commandType: CommandType.Text)).ToList();

        return rows;
    }

    public async Task<int> DeleteClearedBeforeAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        return await ExecDeleteAsync(
            "DELETE FROM AlarmEvent WHERE ClearedAt IS NOT NULL AND RaisedAt < @Cutoff;",
            new { Cutoff = cutoff.ToIsoString() }, ct).ConfigureAwait(false);
    }

    public async Task<int> DeleteClearedRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        return await ExecDeleteAsync(
            "DELETE FROM AlarmEvent WHERE ClearedAt IS NOT NULL AND RaisedAt >= @FromTs AND RaisedAt <= @ToTs;",
            new { FromTs = from.ToIsoString(), ToTs = to.ToIsoString() }, ct).ConfigureAwait(false);
    }

    public async Task<long> CountClearedRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        using var reader = _db.CreateReader();
        return await reader.QueryFirstAsync<long>(
            "SELECT COUNT(*) FROM AlarmEvent WHERE ClearedAt IS NOT NULL AND RaisedAt >= @FromTs AND RaisedAt <= @ToTs;",
            new { FromTs = from.ToIsoString(), ToTs = to.ToIsoString() },
            commandType: CommandType.Text).ConfigureAwait(false);
    }

    private async Task<int> ExecDeleteAsync(string sql, object param, CancellationToken ct)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        return await _db.RunInTransactionAsync<int>(async (conn, tx, _) =>
            await conn.ExecuteAsync(sql, param, tx, commandType: CommandType.Text).ConfigureAwait(false),
            ct).ConfigureAwait(false);
    }
}
