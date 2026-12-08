using System.Data;
using Dapper;
using HydraulicMonitor.Contracts.Infrastructure;
using HydraulicMonitor.Infrastructure.Database;

namespace HydraulicMonitor.Infrastructure.Repositories;

public sealed class SqliteAuditLogRepository : IAuditLogRepository
{
    private readonly SqliteDatabase _db;

    public SqliteAuditLogRepository(SqliteDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<long> InsertAsync(AuditLogRow row, CancellationToken ct = default)
    {
        if (row is null) throw new ArgumentNullException(nameof(row));

        await _db.InitializeAsync(ct).ConfigureAwait(false);

        return await _db.RunInTransactionAsync<long>(async (conn, tx, _) =>
        {
            await conn.ExecuteAsync(
                @"INSERT INTO AuditLog
                    (TsUtc, UserName, Action, Target, OldValue, NewValue, Result, Message)
                  VALUES
                    (@TsUtc, @UserName, @Action, @Target, @OldValue, @NewValue, @Result, @Message);",
                new
                {
                    TsUtc = row.TsUtc,
                    UserName = row.UserName,
                    Action = row.Action,
                    Target = row.Target,
                    OldValue = row.OldValue,
                    NewValue = row.NewValue,
                    Result = row.Result,
                    Message = row.Message,
                },
                tx,
                commandType: CommandType.Text).ConfigureAwait(false);

            return await conn.QueryFirstAsync<long>(
                "SELECT last_insert_rowid();",
                transaction: tx,
                commandType: CommandType.Text);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AuditLogRow>> QueryRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        using var reader = _db.CreateReader();
        var rows = (await reader.QueryAsync<AuditLogRow>(
            @"SELECT Id, TsUtc, UserName, Action, Target, OldValue, NewValue, Result, Message
                FROM AuditLog
               WHERE TsUtc >= @FromTs AND TsUtc <= @ToTs
               ORDER BY TsUtc DESC;",
            new
            {
                FromTs = from.ToIsoString(),
                ToTs = to.ToIsoString()
            },
            commandType: CommandType.Text)).ToList();

        return rows;
    }
}
