using HydraulicMonitor.Application.Auth;
using HydraulicMonitor.Contracts.Auth;
using HydraulicMonitor.Contracts.Infrastructure;
using HydraulicMonitor.Curing;
using HydraulicMonitor.Infrastructure.Database;
using HydraulicMonitor.Infrastructure.Repositories;
using HydraulicMonitor.Web.Components;
using HydraulicMonitor.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;
using System.Security.Claims;

var builder = WebApplication.CreateBuilder(args);

// 端口：云平台注入 PORT；本地默认 8090（与液压站系统 8080 区分）
var port = Environment.GetEnvironmentVariable("PORT");
builder.WebHost.UseUrls($"http://0.0.0.0:{(string.IsNullOrWhiteSpace(port) ? "8090" : port)}");

// 反向代理：信任 X-Forwarded-For/Proto
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownNetworks.Clear();
    o.KnownProxies.Clear();
});

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .WriteTo.File(Path.Combine(AppContext.BaseDirectory, "logs", "curing-.log"),
        rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14)
    .CreateLogger();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddSingleton<Serilog.ILogger>(Log.Logger);

// 用户与审计（复用通用基础设施，仅需这两张表）
var dbPath = builder.Configuration["Database:Path"] ?? "Data/curing-system.db";
builder.Services.AddSingleton(new SqliteDatabase(dbPath));
builder.Services.AddSingleton<IAppUserRepository, SqliteAppUserRepository>();
builder.Services.AddSingleton<IAuditLogRepository, SqliteAuditLogRepository>();

builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<UserManagementService>();

// 养护域：独立 curing.db，模拟 / 真实 S7 可切换
var curingDbPath = builder.Configuration["Curing:DbPath"] ?? "Data/curing.db";
builder.Services.AddSingleton(new CuringStore(curingDbPath));

var curingUseFake = builder.Configuration.GetValue("Curing:UseFake", true);
var curingChambers = builder.Configuration.GetValue("Curing:ChamberCount", 12);
builder.Services.AddSingleton<ICuringDriver>(_ => curingUseFake
    ? new CuringSimulationDriver(
        chamberCount: curingChambers,
        timeScale: builder.Configuration.GetValue("Curing:TimeScale", 300.0))
    : new S7CuringDriver(
        builder.Configuration["Curing:IpAddress"] ?? "192.168.0.2",
        chamberCount: curingChambers));

builder.Services.AddSingleton<CuringMonitorService>();
builder.Services.AddSingleton<CuringExportService>();
builder.Services.AddHostedService<CuringHostedService>();

builder.Services.AddScoped<WebSession>();

// Data Protection 密钥环：Cookie 的加密与签名依赖它。
// 默认位置在 $HOME/.aspnet/DataProtection-Keys，不在 /app/Data 挂载卷内，
// 容器重建/重新部署后会生成新密钥导致所有登录态失效，因此显式落到 Data/keys。
var dataProtectionKeys = builder.Configuration["DataProtection:KeyPath"];
if (string.IsNullOrWhiteSpace(dataProtectionKeys))
{
    dataProtectionKeys = Path.Combine(builder.Environment.ContentRootPath, "Data", "keys");
}
Directory.CreateDirectory(dataProtectionKeys);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeys))
    .SetApplicationName("SegmentCuring");
Log.Information("Data Protection 密钥环目录：{KeysPath}", Path.GetFullPath(dataProtectionKeys));

// Cookie 认证：登录态由服务端 Cookie 承载，页面刷新时首个请求即完成身份识别，
// 无需等待前端存储恢复，渲染结果从第一帧就是已登录状态（无闪烁）。
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "curing.auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
        options.LoginPath = "/login";
    });
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

var app = builder.Build();

// 初始化用户库 + 种子管理员
{
    var dbDir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
    if (!string.IsNullOrEmpty(dbDir)) Directory.CreateDirectory(dbDir);

    var db = app.Services.GetRequiredService<SqliteDatabase>();
    await db.InitializeAsync();
    var userRepo = app.Services.GetRequiredService<IAppUserRepository>();
    if ((await userRepo.ListAllAsync()).Count == 0)
    {
        await userRepo.InsertAsync(new AppUser(
            Id: 0, UserName: "admin", DisplayName: "系统管理员",
            PasswordHash: PasswordHasher.Hash("Admin@123"),
            Role: UserRole.Admin, IsEnabled: true, FailedCount: 0,
            LockedUntil: null, CreatedAt: DateTimeOffset.UtcNow, LastLoginAt: null));
        Log.Information("已创建默认管理员账号 admin（首次部署）");
    }
}

// 养护看板初始化（建表 + 建立窑状态）。PLC 离线或数据库异常都不能阻断应用启动。
try
{
    await app.Services.GetRequiredService<CuringMonitorService>().InitializeAsync();
}
catch (Exception ex)
{
    Log.Error(ex, "养护服务初始化失败，应用继续启动（页面将显示离线，后台自动重试）");
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseForwardedHeaders();
app.UseAuthentication();
app.UseAuthorization();

// 登录：浏览器原生表单 POST，校验通过后写入认证 Cookie 并跳回首页。
app.MapPost("/auth/login", async (HttpContext ctx, AuthService auth) =>
{
    var form = await ctx.Request.ReadFormAsync();
    var userName = (form["userName"].ToString() ?? string.Empty).Trim();
    var password = form["password"].ToString() ?? string.Empty;

    if (userName.Length == 0 || password.Length == 0)
    {
        return Results.Redirect("/login?error=" + Uri.EscapeDataString("请输入用户名和密码。"));
    }

    var result = await auth.LoginAsync(userName, password);
    if (!result.Succeeded)
    {
        var message = result.Outcome switch
        {
            AuthOutcome.LockedOut => LockedMessage(result.LockedUntil),
            AuthOutcome.Disabled => "账号已禁用，请联系管理员。",
            _ => result.FailedCount > 0
                ? $"用户名或密码错误（第 {result.FailedCount} 次，连续 {AuthService.MaxFailedAttempts} 次将锁定 5 分钟）。"
                : "用户名或密码错误。",
        };
        return Results.Redirect("/login?error=" + Uri.EscapeDataString(message));
    }

    var session = result.Session!;
    var claims = new[]
    {
        new Claim(ClaimTypes.Name, session.UserName),
        new Claim("display_name", session.DisplayName),
        new Claim(ClaimTypes.Role, session.Role.ToString()),
        new Claim("login_at", session.LoginAtUtc.ToString("O")),
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await ctx.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    return Results.Redirect("/");
});

// 注销：清除认证 Cookie 后回到登录页。
app.MapPost("/auth/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
});

static string LockedMessage(DateTimeOffset? lockedUntil)
{
    if (lockedUntil is not { } until) return "账号已锁定，请稍后再试。";
    var minutes = (int)Math.Ceiling((until - DateTimeOffset.UtcNow).TotalMinutes);
    if (minutes < 1) minutes = 1;
    return $"账号已锁定，请 {minutes} 分钟后再试。";
}

// UptimeRobot 默认用 HEAD 探测站点存活；ASP.NET Core minimal API 只响应 GET，
// 对 HEAD 返回 405 导致监控误报 DOWN。这里对所有 HEAD 短路返回 200（无 body），
// 监控只看状态码，等价于存活探测。
app.Use(async (ctx, next) =>
{
    if (HttpMethods.IsHead(ctx.Request.Method))
    {
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentLength = 0;
        return;
    }
    await next();
});

app.UseStaticFiles();
app.UseAntiforgery();

// 外部 API / 导出文件鉴权：配置 Api:Key 后要求请求头 X-Api-Key 匹配；
// 未配置时保持向后兼容直接放行，但启动日志给出告警。
var apiKey = builder.Configuration["Api:Key"];
if (string.IsNullOrWhiteSpace(apiKey))
{
    Log.Warning("未配置 Api:Key，/api/* 与 /exports/* 当前对所有访问者开放，生产环境请务必配置。");
}
app.Use(async (ctx, next) =>
{
    if (!string.IsNullOrWhiteSpace(apiKey) &&
        (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/exports")))
    {
        if (!ctx.Request.Headers.TryGetValue("X-Api-Key", out var provided) ||
            !string.Equals(provided.ToString(), apiKey, StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsync("invalid api key");
            return;
        }
    }
    await next();
});

app.MapGet("/health", (CuringMonitorService s) => Results.Ok(new
{
    status = "ok",
    system = "segment-curing",
    utc = DateTimeOffset.UtcNow,
    driver = s.DriverName,
    lastPollUtc = s.LastSuccessUtc,
    stale = s.IsStale,
}));

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// 养护报警页导出养护报表：浏览器直接下载，走 Cookie 认证
app.MapGet("/curing-alarms/report", async (CuringStore store, CuringExportService export) =>
{
    var segments = await store.QuerySegmentsAsync(2000);
    var alarms = await store.QueryAlarmsAsync(
        DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow);
    var bytes = export.BuildReportWorkbook(segments, alarms);
    var fileName = $"curing_report_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
}).RequireAuthorization();

// 管片追溯页导出：浏览器直接下载，走 Cookie 认证（不经过 /exports 的 X-Api-Key 通道）
app.MapGet("/segments/export", async (CuringStore store, CuringExportService export) =>
{
    // 与页面列结构一致；上限 10 万条，避免异常数据量拖垮内存
    var rows = await store.QuerySegmentsAsync(100000);
    var bytes = export.BuildSegmentsWorkbook(rows);
    var fileName = $"管片档案_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
}).RequireAuthorization();

// 质检复核导出：检测记录 + 复核流水，走 Cookie 认证
app.MapGet("/curing-quality/export", async (CuringStore store, CuringExportService export) =>
{
    var records = await store.QueryQualityAsync(100000);
    var logs = await store.QueryQualityReviewLogsAsync(100000);
    var bytes = export.BuildQualityWorkbook(records, logs);
    var fileName = $"质检复核_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";
    return Results.File(bytes,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
}).RequireAuthorization();

// 导出文件下载（仅限导出目录内文件，防目录穿越）
app.MapGet("/exports/{file}", (string file) =>
{
    var safeName = Path.GetFileName(file);
    var path = Path.Combine(AppContext.BaseDirectory, "Data", "Exports", safeName);
    return File.Exists(path)
        ? Results.File(path, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", safeName)
        : Results.NotFound();
});

// ===== 外部集成：养护只读 REST API（供 MES / 第三方大屏集成） =====
app.MapGet("/api/curing/kpi", async (CuringMonitorService s) => Results.Ok(await s.GetKpiAsync()));

app.MapGet("/api/curing/chambers", (CuringMonitorService s) => Results.Ok(
    s.Chambers.Select(c => new
    {
        c.ChamberNo,
        c.Name,
        Stage = CuringMonitorService.StageName(c.Snapshot.Stage),
        c.Snapshot.TempC,
        c.Snapshot.HumPct,
        c.RemainingMin,
        c.BatchNo,
        AlarmCount = c.ActiveAlarms.Count,
    })));

app.MapGet("/api/curing/alarms", async (CuringStore st) => Results.Ok(await st.QueryOpenAlarmsAsync()));

app.MapGet("/api/curing/segments", async (CuringStore st, int limit = 100) =>
    Results.Ok(await st.QuerySegmentsAsync(limit <= 0 ? 100 : Math.Min(limit, 1000))));

app.MapGet("/api/curing/quality", async (CuringStore st) => Results.Ok(await st.QueryQualityAsync(200)));

// 供真实 AI 视觉模型上报检测结果
app.MapPost("/api/curing/quality", async (CuringStore st, QualityReport report) =>
{
    if (string.IsNullOrWhiteSpace(report.SegmentNo))
    {
        return Results.BadRequest(new { error = "segmentNo 不能为空" });
    }

    await st.InsertQualityAsync(
        report.SegmentNo,
        DateTimeOffset.UtcNow,
        string.IsNullOrWhiteSpace(report.Result) ? "合格" : report.Result,
        report.DefectType,
        report.Confidence);
    return Results.Ok(new { ok = true });
});

app.Run();

/// <summary>AI 视觉检测上报载荷。</summary>
public sealed record QualityReport(string SegmentNo, string? Result, string? DefectType, double? Confidence);
