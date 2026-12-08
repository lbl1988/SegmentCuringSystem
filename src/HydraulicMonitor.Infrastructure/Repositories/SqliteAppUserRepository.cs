using System.Data;
using System.Globalization;
using Dapper;
using HydraulicMonitor.Contracts.Auth;
using HydraulicMonitor.Infrastructure.Database;

namespace HydraulicMonitor.Infrastructure.Repositories;

/// <summary>
/// AppUser 表的 SQLite 实现。
/// 表结构与 AppUser record 的差异（bool/enum/DateTimeOffset）在内部 Row 类型上处理。
/// </summary>
public sealed class SqliteAppUserRepository : IAppUserRepository
{
    private readonly SqliteDatabase _db;

    public SqliteAppUserRepository(SqliteDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<AppUser?> FindByUserNameAsync(string userName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        using var reader = _db.CreateReader();
        var row = await reader.QueryFirstOrDefaultAsync<AppUserRow>(
            """
            SELECT Id, UserName, DisplayName, PasswordHash, Role, IsEnabled,
                   FailedCount, LockedUntil, CreatedAt, LastLoginAt
              FROM AppUser
             WHERE UserName = @UserName;
            """,
            new { UserName = userName },
            commandType: CommandType.Text).ConfigureAwait(false);

        return row?.ToDomain();
    }

    public async Task<IReadOnlyList<AppUser>> ListAllAsync(CancellationToken ct = default)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        using var reader = _db.CreateReader();
        var rows = (await reader.QueryAsync<AppUserRow>(
            """
            SELECT Id, UserName, DisplayName, PasswordHash, Role, IsEnabled,
                   FailedCount, LockedUntil, CreatedAt, LastLoginAt
              FROM AppUser
             ORDER BY UserName ASC;
            """,
            commandType: CommandType.Text)).ToList();

        return rows.Select(r => r.ToDomain()).ToList();
    }

    public async Task<long> InsertAsync(AppUser user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        return await _db.RunInTransactionAsync<long>(async (conn, tx, _) =>
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO AppUser
                    (UserName, DisplayName, PasswordHash, Role, IsEnabled,
                     FailedCount, LockedUntil, CreatedAt, LastLoginAt)
                  VALUES
                    (@UserName, @DisplayName, @PasswordHash, @Role, @IsEnabled,
                     @FailedCount, @LockedUntil, @CreatedAt, @LastLoginAt);
                """,
                new
                {
                    user.UserName,
                    user.DisplayName,
                    user.PasswordHash,
                    Role = (long)user.Role,
                    IsEnabled = user.IsEnabled ? 1L : 0L,
                    FailedCount = (long)user.FailedCount,
                    LockedUntil = ToIso(user.LockedUntil),
                    CreatedAt = ToIso(user.CreatedAt)!,
                    LastLoginAt = ToIso(user.LastLoginAt),
                },
                tx,
                commandType: CommandType.Text).ConfigureAwait(false);

            return await conn.QueryFirstAsync<long>(
                "SELECT last_insert_rowid();",
                transaction: tx,
                commandType: CommandType.Text).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public Task<int> UpdateProfileAsync(
        string userName,
        string displayName,
        UserRole role,
        bool isEnabled,
        CancellationToken ct = default)
    {
        return ExecAsync(
            """
            UPDATE AppUser
               SET DisplayName = @DisplayName,
                   Role        = @Role,
                   IsEnabled   = @IsEnabled
             WHERE UserName = @UserName;
            """,
            new
            {
                UserName = userName,
                DisplayName = displayName,
                Role = (long)role,
                IsEnabled = isEnabled ? 1L : 0L,
            },
            ct);
    }

    public Task<int> ResetPasswordAsync(
        string userName,
        string newPasswordHash,
        CancellationToken ct = default)
    {
        return ExecAsync(
            """
            UPDATE AppUser
               SET PasswordHash = @PasswordHash,
                   FailedCount  = 0,
                   LockedUntil  = NULL
             WHERE UserName = @UserName;
            """,
            new { UserName = userName, PasswordHash = newPasswordHash },
            ct);
    }

    public Task<int> RecordLoginFailureAsync(
        string userName,
        int failedCount,
        DateTimeOffset? lockedUntil,
        CancellationToken ct = default)
    {
        return ExecAsync(
            """
            UPDATE AppUser
               SET FailedCount = @FailedCount,
                   LockedUntil = @LockedUntil
             WHERE UserName = @UserName;
            """,
            new
            {
                UserName = userName,
                FailedCount = (long)failedCount,
                LockedUntil = ToIso(lockedUntil),
            },
            ct);
    }

    public Task<int> RecordLoginSuccessAsync(
        string userName,
        DateTimeOffset loginAtUtc,
        CancellationToken ct = default)
    {
        return ExecAsync(
            """
            UPDATE AppUser
               SET FailedCount = 0,
                   LockedUntil = NULL,
                   LastLoginAt = @LastLoginAt
             WHERE UserName = @UserName;
            """,
            new { UserName = userName, LastLoginAt = ToIso(loginAtUtc)! },
            ct);
    }

    public Task<int> DeleteAsync(string userName, CancellationToken ct = default)
    {
        return ExecAsync(
            "DELETE FROM AppUser WHERE UserName = @UserName;",
            new { UserName = userName },
            ct);
    }

    // ----------------------------------------------------------------
    // 内部
    // ----------------------------------------------------------------

    private async Task<int> ExecAsync(string sql, object param, CancellationToken ct)
    {
        await _db.InitializeAsync(ct).ConfigureAwait(false);

        return await _db.RunInTransactionAsync<int>(async (conn, tx, _) =>
        {
            return await conn.ExecuteAsync(sql, param, tx, commandType: CommandType.Text)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static string? ToIso(DateTimeOffset? dt) =>
        dt?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static DateTimeOffset? FromIso(string? s) =>
        string.IsNullOrEmpty(s)
            ? null
            : DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private sealed record AppUserRow(
        long Id,
        string UserName,
        string DisplayName,
        string PasswordHash,
        long Role,
        long IsEnabled,
        long FailedCount,
        string? LockedUntil,
        string CreatedAt,
        string? LastLoginAt)
    {
        public AppUser ToDomain() => new(
            Id,
            UserName,
            DisplayName,
            PasswordHash,
            (UserRole)Role,
            IsEnabled != 0,
            (int)FailedCount,
            FromIso(LockedUntil),
            FromIso(CreatedAt) ?? DateTimeOffset.UtcNow,
            FromIso(LastLoginAt));
    }
}
