using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;

namespace HydraulicMonitor.Infrastructure.Database;

/// <summary>
/// SQLite 数据库入口：连接工厂、PRAGMA、SchemaInfo 迁移。
/// 读写连接分离，写连接开启 WAL 以保证单写线程 + 读不阻塞。
/// 支持 :memory: 测试场景——每个实例自动获得独立命名的内存库（隔离）。
/// </summary>
public sealed class SqliteDatabase : IAsyncDisposable
{
    /// <summary>当前 schema 版本（迁移脚本版本号）。</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>传入此路径字符串可获得独立内存库（每个 SqliteDatabase 实例唯一）。</summary>
    public const string InMemoryPath = ":memory:";

    private readonly string _dataSource;
    private readonly bool _isInMemory;
    private readonly string _connectionString;
    private readonly Lazy<SqliteConnection> _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _initLock = new();
    private volatile bool _initialized;
    private bool _disposed;

    public SqliteDatabase(string dataSource)
    {
        if (string.IsNullOrWhiteSpace(dataSource))
        {
            throw new ArgumentException("数据库路径不能为空。", nameof(dataSource));
        }

        _dataSource = dataSource;
        _isInMemory = string.Equals(dataSource, InMemoryPath, StringComparison.OrdinalIgnoreCase);

        // 内存库必须用同一命名 + Shared cache，保证读写连接指向同一份库
        var connectionString = _isInMemory
            ? $"Data Source=file:hydraulic_{Guid.NewGuid():N}?mode=memory&cache=shared"
            : dataSource;

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = connectionString,
            Mode = _isInMemory ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        };
        _connectionString = builder.ConnectionString;

        _writer = new Lazy<SqliteConnection>(() =>
        {
            var conn = new SqliteConnection(_connectionString);
            conn.Open();
            ConfigureWriterPragma(conn, _isInMemory);
            return conn;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>写连接（单例，所有写操作串行）。</summary>
    public SqliteConnection WriterConnection => _writer.Value;

    /// <summary>创建只读连接（查询用，用完调用者自行 Dispose）。</summary>
    public SqliteConnection CreateReader()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        ConfigureReaderPragma(conn, _isInMemory);
        return conn;
    }

    /// <summary>首次调用时执行 DDL 并写入 SchemaInfo。幂等。</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;

        lock (_initLock)
        {
            if (_initialized) return;
            Migrate(WriterConnection);
            _initialized = true;
        }

        await Task.CompletedTask;
    }

    /// <summary>在写连接上执行事务内批量操作。</summary>
    public async Task<T> RunInTransactionAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        // 单写连接必须串行：登录、审计、用户管理来自不同 Blazor Circuit 的线程池线程。
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var tx = WriterConnection.BeginTransaction(IsolationLevel.ReadCommitted);
            try
            {
                var result = await action(WriterConnection, tx, cancellationToken).ConfigureAwait(false);
                tx.Commit();
                return result;
            }
            catch
            {
                try { tx.Rollback(); } catch { }
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RunInTransactionAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task> action,
        CancellationToken cancellationToken = default)
    {
        await RunInTransactionAsync<object?>(async (conn, tx, ct) =>
        {
            await action(conn, tx, ct).ConfigureAwait(false);
            return null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;

        if (_writer.IsValueCreated)
        {
            try { _writer.Value.Dispose(); } catch { }
        }

        return ValueTask.CompletedTask;
    }

    // ----------------------------------------------------------------
    // 内部
    // ----------------------------------------------------------------

    private Task EnsureInitializedAsync(CancellationToken ct)
        => _initialized ? Task.CompletedTask : InitializeAsync(ct);

    private static void ConfigureWriterPragma(Microsoft.Data.Sqlite.SqliteConnection conn, bool isInMemory)
    {
        if (!isInMemory) conn.Execute("PRAGMA journal_mode = WAL;");
        conn.Execute("PRAGMA synchronous  = NORMAL;");
        conn.Execute("PRAGMA busy_timeout = 5000;");
        conn.Execute("PRAGMA foreign_keys = ON;");
    }

    private static void ConfigureReaderPragma(Microsoft.Data.Sqlite.SqliteConnection conn, bool isInMemory)
    {
        if (!isInMemory) conn.Execute("PRAGMA journal_mode = WAL;");
        conn.Execute("PRAGMA busy_timeout = 5000;");
        conn.Execute("PRAGMA foreign_keys = ON;");
        conn.Execute("PRAGMA query_only    = ON;");
    }

    // ----------------------------------------------------------------
    // 迁移（事务包裹每个版本）
    // ----------------------------------------------------------------

    private static void Migrate(SqliteConnection conn)
    {
        // SchemaInfo 表创建放在最外层，非事务 DDL（保证幂等）
        conn.Execute("""
            CREATE TABLE IF NOT EXISTS SchemaInfo (
                Version   INTEGER NOT NULL PRIMARY KEY,
                AppliedAt TEXT    NOT NULL
            );
            """);

        var current = conn.QueryFirstOrDefault<int?>(
            "SELECT COALESCE(MAX(Version), 0) FROM SchemaInfo;") ?? 0;

        if (current >= CurrentSchemaVersion) return;

        // 逐个版本应用（无显式事务——SQLite DDL 会隐式提交，
        // 幂等性由 CREATE TABLE IF NOT EXISTS + SchemaInfo MAX(Version) 保证）
        for (var v = current + 1; v <= CurrentSchemaVersion; v++)
        {
            ApplyMigration(conn, v);
            var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            conn.Execute(
                "INSERT INTO SchemaInfo(Version, AppliedAt) VALUES(@v, @now);",
                new { v, now });
        }
    }

    private static void ApplyMigration(SqliteConnection conn, int version)
    {
        switch (version)
        {
            case 1:
                ApplyV1(conn);
                break;
            default:
                throw new InvalidOperationException($"未知的 schema 版本 {version}。");
        }
    }

    private static void ApplyV1(SqliteConnection conn)
    {
        conn.Execute("""
            CREATE TABLE IF NOT EXISTS RealTimeData (
                Id          INTEGER PRIMARY KEY AUTOINCREMENT,
                TsUtc       TEXT    NOT NULL,
                Pressure    REAL    NOT NULL,
                Temperature REAL    NOT NULL,
                Level       INTEGER NOT NULL,
                PumpRunning INTEGER NOT NULL DEFAULT 0,
                Quality     INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS IX_RealTimeData_Ts ON RealTimeData(TsUtc);

            CREATE TABLE IF NOT EXISTS AlarmEvent (
                Id           INTEGER PRIMARY KEY AUTOINCREMENT,
                AlarmCode    TEXT    NOT NULL,
                Level        INTEGER NOT NULL,
                TagName      TEXT,
                Message      TEXT    NOT NULL,
                Threshold    REAL,
                TriggerValue REAL,
                RaisedAt     TEXT    NOT NULL,
                ClearedAt    TEXT,
                ClearValue   REAL,
                CloseReason  TEXT,
                AckedAt      TEXT,
                AckedBy      TEXT,
                Source       TEXT    NOT NULL DEFAULT 'Runtime'
            );
            CREATE INDEX IF NOT EXISTS IX_AlarmEvent_Raised ON AlarmEvent(RaisedAt);
            CREATE UNIQUE INDEX IF NOT EXISTS UX_AlarmEvent_OpenCode
                ON AlarmEvent(AlarmCode) WHERE ClearedAt IS NULL;

            CREATE TABLE IF NOT EXISTS AuditLog (
                Id        INTEGER PRIMARY KEY AUTOINCREMENT,
                TsUtc     TEXT NOT NULL,
                UserName  TEXT NOT NULL,
                Action    TEXT NOT NULL,
                Target    TEXT,
                OldValue  TEXT,
                NewValue  TEXT,
                Result    TEXT NOT NULL,
                Message   TEXT
            );
            CREATE INDEX IF NOT EXISTS IX_AuditLog_Ts ON AuditLog(TsUtc);

            CREATE TABLE IF NOT EXISTS AppUser (
                Id           INTEGER PRIMARY KEY AUTOINCREMENT,
                UserName     TEXT    NOT NULL UNIQUE,
                DisplayName  TEXT    NOT NULL,
                PasswordHash TEXT    NOT NULL,
                Role         INTEGER NOT NULL,
                IsEnabled    INTEGER NOT NULL DEFAULT 1,
                FailedCount  INTEGER NOT NULL DEFAULT 0,
                LockedUntil  TEXT,
                CreatedAt    TEXT    NOT NULL,
                LastLoginAt  TEXT
            );
            """);
    }
}
