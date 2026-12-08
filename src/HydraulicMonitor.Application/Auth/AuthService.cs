using HydraulicMonitor.Contracts.Auth;
using HydraulicMonitor.Contracts.Infrastructure;
using Serilog;

namespace HydraulicMonitor.Application.Auth;

/// <summary>
/// 认证服务（规格书 9.2）：
///   - 登录：查用户 → 校验锁定 → 校验启用 → 校验密码 → 成功/失败处理。
///   - 连续失败 5 次锁定 5 分钟；锁定期间不接受任何密码。
///   - 登录成功/失败均写审计日志。
///   - 会话由调用方（UI）持有，AuthService 不维护全局状态。
/// </summary>
public sealed class AuthService
{
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(5);

    private readonly IAppUserRepository _userRepo;
    private readonly IAuditLogRepository _auditRepo;
    private readonly ILogger _log;
    private readonly TimeProvider _time;

    public AuthService(
        IAppUserRepository userRepo,
        IAuditLogRepository auditRepo,
        ILogger log,
        TimeProvider? timeProvider = null)
    {
        _userRepo = userRepo ?? throw new ArgumentNullException(nameof(userRepo));
        _auditRepo = auditRepo ?? throw new ArgumentNullException(nameof(auditRepo));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>尝试登录。任何失败原因都不抛异常（避免泄露用户是否存在），通过 AuthResult.Outcome 区分。</summary>
    public async Task<AuthResult> LoginAsync(
        string userName,
        string password,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        ArgumentNullException.ThrowIfNull(password);

        var user = await _userRepo.FindByUserNameAsync(userName, ct).ConfigureAwait(false);
        if (user is null)
        {
            // 用户不存在也走一次哈希，避免响应时间差泄露
            _ = PasswordHasher.Verify(password, DummyHash);
            await WriteAuditAsync(userName, "LoginFail", "用户不存在", ct).ConfigureAwait(false);
            return AuthResult.Failure(AuthOutcome.InvalidCredentials);
        }

        var now = _time.GetUtcNow();

        // 锁定检查优先于密码校验：锁定期间任何密码都不接受
        if (user.LockedUntil is { } lockedUntil && lockedUntil > now)
        {
            await WriteAuditAsync(userName, "LoginFail", $"账号锁定中，解锁时间 {lockedUntil:O}", ct).ConfigureAwait(false);
            return AuthResult.Failure(AuthOutcome.LockedOut, user.FailedCount, lockedUntil);
        }

        if (!user.IsEnabled)
        {
            await WriteAuditAsync(userName, "LoginFail", "账号已禁用", ct).ConfigureAwait(false);
            return AuthResult.Failure(AuthOutcome.Disabled, user.FailedCount);
        }

        if (!PasswordHasher.Verify(password, user.PasswordHash))
        {
            var newFailed = user.FailedCount + 1;
            DateTimeOffset? newLockUntil = null;
            if (newFailed >= MaxFailedAttempts)
            {
                newLockUntil = now + LockDuration;
            }

            await _userRepo.RecordLoginFailureAsync(userName, newFailed, newLockUntil, ct).ConfigureAwait(false);

            var message = newLockUntil is null
                ? $"密码错误（第 {newFailed} 次）"
                : $"连续失败 {MaxFailedAttempts} 次，账号锁定至 {newLockUntil:O}";
            await WriteAuditAsync(userName, "LoginFail", message, ct).ConfigureAwait(false);

            return newLockUntil is null
                ? AuthResult.Failure(AuthOutcome.InvalidCredentials, newFailed)
                : AuthResult.Failure(AuthOutcome.LockedOut, newFailed, newLockUntil);
        }

        // 登录成功
        await _userRepo.RecordLoginSuccessAsync(userName, now, ct).ConfigureAwait(false);
        await WriteAuditAsync(userName, "LoginSuccess", "登录成功", ct).ConfigureAwait(false);

        var session = new UserSession(user.UserName, user.DisplayName, user.Role, now);
        _log.Information("用户 {User} 登录成功，角色 {Role}", userName, user.Role);
        return AuthResult.Success(session);
    }

    /// <summary>权限校验辅助：会话为 null 或权限不足时抛 UnauthorizedAccessException。</summary>
    public static void Require(UserSession? session, Permission permission)
    {
        if (session is null)
        {
            throw new UnauthorizedAccessException("尚未登录。");
        }
        session.RequirePermission(permission);
    }

    private async Task WriteAuditAsync(
        string userName,
        string action,
        string message,
        CancellationToken ct)
    {
        try
        {
            var row = new AuditLogRow(
                Id: 0,
                TsUtc: _time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                UserName: userName,
                Action: action,
                Target: "Auth",
                OldValue: null,
                NewValue: null,
                Result: action == "LoginSuccess" ? "Success" : "Fail",
                Message: message);

            await _auditRepo.InsertAsync(row, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 审计失败不影响登录主流程
            _log.Error(ex, "登录审计写入失败：{User} {Action}", userName, action);
        }
    }

    /// <summary>用于用户不存在时的等时哈希（避免时序侧信道泄露用户是否存在）。</summary>
    private static readonly string DummyHash =
        "PBKDF2$210000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
}
