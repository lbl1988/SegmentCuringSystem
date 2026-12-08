using HydraulicMonitor.Contracts.Auth;
using HydraulicMonitor.Contracts.Infrastructure;
using Serilog;

namespace HydraulicMonitor.Application.Auth;

/// <summary>
/// 用户管理服务（规格书 9.1：仅管理员可用）。
/// 所有公共方法第一行都做 RequirePermission(ManageUsers)，UI 隐藏按钮只是辅助。
/// </summary>
public sealed class UserManagementService
{
    private readonly IAppUserRepository _userRepo;
    private readonly IAuditLogRepository _auditRepo;
    private readonly ILogger _log;
    private readonly TimeProvider _time;

    public UserManagementService(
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

    public async Task<long> CreateUserAsync(
        UserSession session,
        string userName,
        string displayName,
        string initialPassword,
        UserRole role,
        CancellationToken ct = default)
    {
        AuthService.Require(session, Permission.ManageUsers);
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(initialPassword);
        ValidatePassword(initialPassword);

        var existing = await _userRepo.FindByUserNameAsync(userName, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            throw new InvalidOperationException($"用户名 {userName} 已存在。");
        }

        var now = _time.GetUtcNow();
        var user = new AppUser(
            Id: 0,
            UserName: userName,
            DisplayName: displayName,
            PasswordHash: PasswordHasher.Hash(initialPassword),
            Role: role,
            IsEnabled: true,
            FailedCount: 0,
            LockedUntil: null,
            CreatedAt: now,
            LastLoginAt: null);

        var id = await _userRepo.InsertAsync(user, ct).ConfigureAwait(false);

        await WriteAuditAsync(session.UserName, "UserCreate", userName,
            newValue: $"Role={role}, DisplayName={displayName}", result: "Success", ct: ct).ConfigureAwait(false);

        _log.Information("管理员 {Admin} 创建用户 {User}，角色 {Role}", session.UserName, userName, role);
        return id;
    }

    public async Task UpdateProfileAsync(
        UserSession session,
        string userName,
        string displayName,
        UserRole role,
        bool isEnabled,
        CancellationToken ct = default)
    {
        AuthService.Require(session, Permission.ManageUsers);

        var isSelf = string.Equals(session.UserName, userName, StringComparison.OrdinalIgnoreCase);

        // 防止管理员把自己禁用/降级导致系统失管
        if (isSelf && !isEnabled)
        {
            throw new InvalidOperationException("不能禁用当前登录的管理员账号。");
        }
        if (isSelf && role != UserRole.Admin)
        {
            throw new InvalidOperationException("不能降低当前登录管理员自身的管理员角色。");
        }

        var existing = await _userRepo.FindByUserNameAsync(userName, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"用户 {userName} 不存在。");

        // 不能把最后一名启用状态的管理员禁用或降级
        if (existing.Role == UserRole.Admin && existing.IsEnabled &&
            (role != UserRole.Admin || !isEnabled))
        {
            await EnsureAnotherEnabledAdminAsync(userName, ct).ConfigureAwait(false);
        }

        await _userRepo.UpdateProfileAsync(userName, displayName, role, isEnabled, ct).ConfigureAwait(false);

        await WriteAuditAsync(session.UserName, "UserUpdate", userName,
            oldValue: $"Role={existing.Role}, Enabled={existing.IsEnabled}",
            newValue: $"Role={role}, Enabled={isEnabled}",
            result: "Success", ct: ct).ConfigureAwait(false);
    }

    public async Task ResetPasswordAsync(
        UserSession session,
        string userName,
        string newPassword,
        CancellationToken ct = default)
    {
        AuthService.Require(session, Permission.ManageUsers);
        ArgumentException.ThrowIfNullOrWhiteSpace(newPassword);
        ValidatePassword(newPassword);

        _ = await _userRepo.FindByUserNameAsync(userName, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"用户 {userName} 不存在。");

        var hash = PasswordHasher.Hash(newPassword);
        await _userRepo.ResetPasswordAsync(userName, hash, ct).ConfigureAwait(false);

        await WriteAuditAsync(session.UserName, "UserResetPassword", userName,
            result: "Success", ct: ct).ConfigureAwait(false);

        _log.Information("管理员 {Admin} 重置了用户 {User} 的密码", session.UserName, userName);
    }

    public async Task DeleteUserAsync(
        UserSession session,
        string userName,
        CancellationToken ct = default)
    {
        AuthService.Require(session, Permission.ManageUsers);

        if (string.Equals(session.UserName, userName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("不能删除当前登录的管理员账号。");
        }

        var target = await _userRepo.FindByUserNameAsync(userName, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"用户 {userName} 不存在。");
        if (target.Role == UserRole.Admin && target.IsEnabled)
        {
            await EnsureAnotherEnabledAdminAsync(userName, ct).ConfigureAwait(false);
        }

        var affected = await _userRepo.DeleteAsync(userName, ct).ConfigureAwait(false);
        if (affected == 0)
        {
            throw new InvalidOperationException($"用户 {userName} 不存在。");
        }

        await WriteAuditAsync(session.UserName, "UserDelete", userName,
            result: "Success", ct: ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<AppUser>> ListUsersAsync(
        UserSession session,
        CancellationToken ct = default)
    {
        AuthService.Require(session, Permission.ManageUsers);
        return _userRepo.ListAllAsync(ct);
    }

    /// <summary>最小密码策略：至少 8 位，且同时包含字母与数字。</summary>
    public static void ValidatePassword(string password)
    {
        if (password.Length < 8 || !password.Any(char.IsLetter) || !password.Any(char.IsDigit))
        {
            throw new InvalidOperationException("密码至少 8 位，且必须同时包含字母和数字。");
        }
    }

    /// <summary>除指定用户外，必须还存在至少一名启用状态的管理员。</summary>
    private async Task EnsureAnotherEnabledAdminAsync(string excludeUserName, CancellationToken ct)
    {
        var users = await _userRepo.ListAllAsync(ct).ConfigureAwait(false);
        var other = users.Any(u =>
            u.IsEnabled && u.Role == UserRole.Admin &&
            !string.Equals(u.UserName, excludeUserName, StringComparison.OrdinalIgnoreCase));
        if (!other)
        {
            throw new InvalidOperationException("系统必须保留至少一名启用状态的管理员。");
        }
    }

    private async Task WriteAuditAsync(
        string operatorName,
        string action,
        string targetUser,
        string? oldValue = null,
        string? newValue = null,
        string result = "Success",
        CancellationToken ct = default)
    {
        try
        {
            var row = new AuditLogRow(
                Id: 0,
                TsUtc: _time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                UserName: operatorName,
                Action: action,
                Target: $"AppUser.{targetUser}",
                OldValue: oldValue,
                NewValue: newValue,
                Result: result,
                Message: null);

            await _auditRepo.InsertAsync(row, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "用户管理审计写入失败：{Action} {Target}", action, targetUser);
        }
    }
}
