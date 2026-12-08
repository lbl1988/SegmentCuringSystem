using HydraulicMonitor.Contracts.Auth;
using System.Security.Claims;

namespace HydraulicMonitor.Web.Services;

/// <summary>
/// 浏览器连接（Circuit）级登录会话。Scoped 注册，每个连接独立。
/// 权限校验仍在应用层执行，这里只负责持有当前 UserSession 供页面使用。
/// </summary>
public sealed class WebSession
{
    public UserSession? Current { get; private set; }
    public bool IsAuthenticated => Current is not null;

    public event Action? Changed;

    public void SignIn(UserSession session)
    {
        Current = session;
        Changed?.Invoke();
    }

    public void SignOut()
    {
        Current = null;
        Changed?.Invoke();
    }

    /// <summary>
    /// 从认证 Cookie 的 ClaimsPrincipal 恢复会话。
    /// 由布局在首次渲染前同步调用，因此页面第一帧即为已登录状态，无加载占位或闪烁。
    /// </summary>
    public void SetFromPrincipal(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true) return;

        var userName = principal.Identity.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName)) return;

        var displayName = principal.FindFirstValue("display_name") ?? userName;
        var roleText = principal.FindFirstValue(ClaimTypes.Role);
        var role = Enum.TryParse<UserRole>(roleText, out var parsedRole) ? parsedRole : UserRole.Operator;
        var loginAt = DateTimeOffset.TryParse(principal.FindFirstValue("login_at"), out var at)
            ? at
            : DateTimeOffset.UtcNow;

        SignIn(new UserSession(userName, displayName, role, loginAt));
    }
}
