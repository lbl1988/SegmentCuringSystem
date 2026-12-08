namespace HydraulicMonitor.Contracts.Auth;

/// <summary>
/// 用户领域模型（与 AppUser 表一一对应）。
/// </summary>
public sealed record AppUser(
    long Id,
    string UserName,
    string DisplayName,
    string PasswordHash,
    UserRole Role,
    bool IsEnabled,
    int FailedCount,
    DateTimeOffset? LockedUntil,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt);
