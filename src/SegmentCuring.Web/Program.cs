using HydraulicMonitor.Application.Auth;
using HydraulicMonitor.Contracts.Auth;
using HydraulicMonitor.Contracts.Infrastructure;
using HydraulicMonitor.Curing;
using HydraulicMonitor.Infrastructure.Database;
using HydraulicMonitor.Infrastructure.Repositories;
using HydraulicMonitor.Web.Components;
using HydraulicMonitor.Web.Services;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;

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

// 养护看板初始化（建表 + 建立窑状态）
await app.Services.GetRequiredService<CuringMonitorService>().InitializeAsync();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseForwardedHeaders();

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

app.MapGet("/health", () => Results.Ok(new { status = "ok", system = "segment-curing", utc = DateTimeOffset.UtcNow }));

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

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

app.MapGet("/api/curing/segments", async (CuringStore st, int limit) =>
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
