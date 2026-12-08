using HydraulicMonitor.Contracts.Auth;

namespace HydraulicMonitor.Web.Services;

/// <summary>
/// 浏览器连接（Circuit）级登录会话。Scoped 注册，每个连接独立。
/// 权限校验仍在应用层执行，这里只负责持有当前 UserSession 供页面使用。
/// </summary>
public sealed class WebSession
{
    /// <summary>持久化会话的最长有效期；超过后需重新登录。</summary>
    public static readonly TimeSpan MaxSessionAge = TimeSpan.FromHours(12);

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
}
