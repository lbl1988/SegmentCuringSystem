using System.Data;
using Dapper;
using HydraulicMonitor.Contracts.Infrastructure;
using HydraulicMonitor.Infrastructure.Database;

namespace HydraulicMonitor.Infrastructure.Repositories;

public sealed class SqliteRealTimeDataRepository : IRealTimeDataRepository
{
    private readonly SqliteDatabase _db;

    public SqliteRealTimeDataRepository(SqliteDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<int> InsertBatchAsync(
        IReadOnlyList<RealTimeDataRow> rows,
        CancellationToken ct = default)
    {
        if (rows is null || rows.Count == 0)
        {
            return 0;
        }

        await _db.InitializeAsync(ct).ConfigureAwait(false);

        var affected = await _db.RunInTransactionAsync<int>(async (conn, tx, _) =>
        {
            // Dapper 自动识别 IEnumerable<T>，逐条执行同一 SQL（性能接近手写动态拼接，且安全）
            var result = await conn.ExecuteAsync(
                @"INSERT INTO RealTimeData
                    (TsUtc, Pressure, Temperature, Level, PumpRunning, Quality)
                  VALUES
                    (@TsUtc, @Pressure, @Temperature, @Level, @PumpRunning, @Quality);",
                rows,
                tx,
                commandType: CommandType.Text).ConfigureAwait(false);

            return result;
        }, ct).ConfigureAwait(false);

        return affected;
    }

    public async Task<IReadOnlyList<RealTimeDataRow>> QueryRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        using var reader = _db.CreateReader();
        var rows = (await reader.QueryAsync<RealTimeDataRow>(
            @"SELECT Id, TsUtc, Pressure, Temperature, Level, PumpRunning, Quality
                FROM RealTimeData
               WHERE TsUtc >= @FromTs AND TsUtc <= @ToTs
               ORDER BY TsUtc ASC;",
            new
            {
                FromTs = from.ToIsoString(),
                ToTs = to.ToIsoString()
            },
            commandType: CommandType.Text)).ToList();

        return rows;
    }

    public async Task<RealTimeDataRow?> QueryLatestAsync(CancellationToken ct = default)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        using var reader = _db.CreateReader();
        return await reader.QueryFirstOrDefaultAsync<RealTimeDataRow>(
            @"SELECT Id, TsUtc, Pressure, Temperature, Level, PumpRunning, Quality
                FROM RealTimeData
               ORDER BY TsUtc DESC
               LIMIT 1;",
            commandType: CommandType.Text);
    }

    public async Task<int> DeleteBeforeAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        return await ExecDeleteAsync(
            "DELETE FROM RealTimeData WHERE TsUtc < @Cutoff;",
            new { Cutoff = cutoff.ToIsoString() }, ct).ConfigureAwait(false);
    }

    public async Task<int> DeleteRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        return await ExecDeleteAsync(
            "DELETE FROM RealTimeData WHERE TsUtc >= @FromTs AND TsUtc <= @ToTs;",
            new { FromTs = from.ToIsoString(), ToTs = to.ToIsoString() }, ct).ConfigureAwait(false);
    }

    public async Task<long> CountRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        using var reader = _db.CreateReader();
        return await reader.QueryFirstAsync<long>(
            "SELECT COUNT(*) FROM RealTimeData WHERE TsUtc >= @FromTs AND TsUtc <= @ToTs;",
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
