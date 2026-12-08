namespace HydraulicMonitor.Contracts.Auth;

/// <summary>用户仓储接口。只暴露读与有限字段更新，密码相关更新走专用方法。</summary>
public interface IAppUserRepository
{
    Task<AppUser?> FindByUserNameAsync(string userName, CancellationToken ct = default);

    Task<IReadOnlyList<AppUser>> ListAllAsync(CancellationToken ct = default);

    Task<long> InsertAsync(AppUser user, CancellationToken ct = default);

    /// <summary>更新显示名/角色/启用状态（不改密码）。</summary>
    Task<int> UpdateProfileAsync(
        string userName,
        string displayName,
        UserRole role,
        bool isEnabled,
        CancellationToken ct = default);

    /// <summary>重置密码：覆盖 PasswordHash 并清零 FailedCount / LockedUntil。</summary>
    Task<int> ResetPasswordAsync(
        string userName,
        string newPasswordHash,
        CancellationToken ct = default);

    /// <summary>记录登录失败：FailedCount+1，达到阈值时写入 LockedUntil。</summary>
    Task<int> RecordLoginFailureAsync(
        string userName,
        int failedCount,
        DateTimeOffset? lockedUntil,
        CancellationToken ct = default);

    /// <summary>记录登录成功：清零 FailedCount / LockedUntil，写入 LastLoginAt。</summary>
    Task<int> RecordLoginSuccessAsync(
        string userName,
        DateTimeOffset loginAtUtc,
        CancellationToken ct = default);

    Task<int> DeleteAsync(string userName, CancellationToken ct = default);
}
