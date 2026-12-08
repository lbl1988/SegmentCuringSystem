using HydraulicMonitor.Contracts.Infrastructure;
using HydraulicMonitor.Infrastructure.Database;

namespace HydraulicMonitor.Infrastructure.Repositories;

/// <summary>基于 SqliteDatabase 的归档库实现：同 schema，独立的实时/报警仓储。</summary>
public sealed class SqliteArchiveStore : IArchiveStore
{
    private readonly SqliteDatabase _db;

    public SqliteArchiveStore(string archiveFilePath)
    {
        _db = new SqliteDatabase(archiveFilePath);
        RealTime = new SqliteRealTimeDataRepository(_db);
        Alarms = new SqliteAlarmRepository(_db);
    }

    public IRealTimeDataRepository RealTime { get; }
    public IAlarmRepository Alarms { get; }

    public Task InitializeAsync(CancellationToken ct = default) => _db.InitializeAsync(ct);

    public ValueTask DisposeAsync() => _db.DisposeAsync();
}

/// <summary>归档库工厂实现。</summary>
public sealed class SqliteArchiveStoreFactory : IArchiveStoreFactory
{
    public IArchiveStore Create(string archiveFilePath) => new SqliteArchiveStore(archiveFilePath);
}
