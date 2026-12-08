namespace HydraulicMonitor.Contracts.Auth;

/// <summary>登录结果分类。</summary>
public enum AuthOutcome
{
    /// <summary>登录成功。</summary>
    Success = 0,

    /// <summary>用户名不存在或密码错误（不区分以避免用户枚举）。</summary>
    InvalidCredentials = 1,

    /// <summary>账号被禁用。</summary>
    Disabled = 2,

    /// <summary>账号被锁定，仍处于 LockedUntil 之前。</summary>
    LockedOut = 3,
}

/// <summary>登录结果详情（含锁定剩余时间等）。</summary>
public sealed record AuthResult(
    AuthOutcome Outcome,
    UserSession? Session,
    DateTimeOffset? LockedUntil,
    int FailedCount)
{
    public bool Succeeded => Outcome == AuthOutcome.Success;

    public static AuthResult Success(UserSession session) =>
        new(AuthOutcome.Success, session, null, 0);

    public static AuthResult Failure(AuthOutcome outcome, int failedCount = 0, DateTimeOffset? lockedUntil = null) =>
        new(outcome, null, lockedUntil, failedCount);
}

/// <summary>当前已登录会话。UI 层持有并在每个受保护操作上携带。</summary>
public sealed record UserSession(
    string UserName,
    string DisplayName,
    UserRole Role,
    DateTimeOffset LoginAtUtc)
{
    /// <summary>校验指定权限。UI 隐藏按钮只是辅助，真正的边界在应用层调用本方法。</summary>
    public bool HasPermission(Permission p) => p switch
    {
        Permission.View => true,
        Permission.AcknowledgeAlarm => true,
        Permission.Export => true,
        Permission.WriteThresholds => Role >= UserRole.Engineer,
        Permission.Archive => Role >= UserRole.Engineer,
        Permission.ManageUsers => Role == UserRole.Admin,
        _ => false,
    };

    public void RequirePermission(Permission p)
    {
        if (!HasPermission(p))
        {
            throw new UnauthorizedAccessException(
                $"用户 {UserName}（角色 {Role}）没有权限执行 {p}。");
        }
    }
}

/// <summary>应用层权限点。对应规格书 9.1 矩阵。</summary>
public enum Permission
{
    View,
    AcknowledgeAlarm,
    Export,
    WriteThresholds,
    Archive,
    ManageUsers,
}
