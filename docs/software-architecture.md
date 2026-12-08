# 管片养护系统 · 软件架构

> 适用范围：`lbl1988/segmentCuringSystem`（main 分支，基线提交 `eebde87`，2026-12-08）
> 事实来源：`SegmentCuring.sln`、`src/SegmentCuring.Web/Program.cs`、`CuringMonitorService.cs`、`CuringStore.cs`、`ChamberCompliance.cs`、`AlarmStateMachine.cs` 等源码

---

## 1. 技术栈

| 类别 | 选型 | 版本 / 说明 |
|---|---|---|
| 运行时 | .NET 8 | `global.json` 锁定 SDK 8.0.400 + `latestFeature` |
| 语言 | C# 12 | `ImplicitUsings` / `Nullable` 全开 |
| Web | ASP.NET Core Blazor Server | 交互式服务端渲染（SignalR） |
| PLC 通信 | S7netplus | 0.20.0，S7-1200 / 1500 |
| 数据库 | SQLite（Microsoft.Data.Sqlite + Dapper） | WAL 模式，双库分离 |
| 日志 | Serilog | 控制台 + `logs/curing-*.log` 按天滚动，保留 14 天 |
| 导入导出 | ClosedXML | Excel 报表 |
| 包管理 | Directory.Packages.props | 集中版本管理 |
| 部署 | Docker + Render Blueprint | 健康检查 `/health` |

> 说明：项目名仍沿用 `HydraulicMonitor.*` 前缀——本仓库是从液压监控系统拆分出来的，**只保留共享底层库 + 养护域 + 养护 Web**，液压业务代码不在本仓库。

---

## 2. 分层与项目依赖

```mermaid
flowchart TD
    Web["SegmentCuring.Web<br/>Blazor Server · :8090"]
    Curing["HydraulicMonitor.Curing<br/>养护域核心"]
    App["HydraulicMonitor.Application<br/>认证 / 导出 / 归档"]
    Infra["HydraulicMonitor.Infrastructure<br/>SQLite 仓储"]
    Contracts["HydraulicMonitor.Contracts<br/>接口与数据契约"]
    Domain["HydraulicMonitor.Domain<br/>报警状态机"]

    Web --> Curing
    Web --> App
    Web --> Infra
    Web --> Contracts
    Curing --> Domain
    Infra --> Contracts
    Infra --> Domain
    App --> Contracts
    App --> Infra
    Contracts --> Domain
```

| 项目 | 职责 | 关键类型 |
|---|---|---|
| `SegmentCuring.Web` | 页面、REST API、DI 装配、托管服务、Excel 导出 | `Program.cs`、`Board.razor`、`CuringHostedService`、`CuringExportService` |
| `HydraulicMonitor.Curing` | 养护领域：驱动抽象、四阶段模型、合规判定、强度推定、养护存储 | `ICuringDriver`、`S7CuringDriver`、`CuringSimulationDriver`、`CuringMonitorService`、`CuringStore`、`ChamberCompliance`、`CuringRuleSet`、`StrengthEstimator` |
| `HydraulicMonitor.Domain` | 通用四态报警状态机与报警引擎（与液压系统共享） | `AlarmStateMachine`、`AlarmRule`、`AlarmTransition`、`AlarmEngine` |
| `HydraulicMonitor.Contracts` | 用户/审计/PLC 接口与 DTO | `IAppUserRepository`、`IAuditLogRepository`、`UserRole`、`IPlcDriver`（液压侧保留） |
| `HydraulicMonitor.Application` | 认证、密码哈希、用户管理、审计写入、导出与归档服务 | `AuthService`、`PasswordHasher`、`UserManagementService`、`ArchiveService` |
| `HydraulicMonitor.Infrastructure` | SQLite 连接工厂、迁移、仓储实现 | `SqliteDatabase`、`SqliteAppUserRepository`、`SqliteAuditLogRepository` |

> 本仓库**没有测试项目**；养护域的关键逻辑（状态机、合规条件）当前依赖手工验证。

---

## 3. 运行时装配（Program.cs）

启动顺序：

1. **端口**：优先读环境变量 `PORT`，否则 `8090`；绑定 `0.0.0.0`。
2. **反向代理**：清空 `KnownNetworks` / `KnownProxies`，信任 `X-Forwarded-For/Proto`（适配 Render）。
3. **日志**：Serilog 控制台 + 文件。
4. **Razor**：`AddRazorComponents().AddInteractiveServerComponents()`。
5. **用户库**：`curing-system.db` → `SqliteDatabase` → `SqliteAppUserRepository` / `SqliteAuditLogRepository` → `AuthService` / `UserManagementService`（单例）。
6. **养护域**：`curing.db` → `CuringStore`；按 `Curing:UseFake` 选择 `CuringSimulationDriver` 或 `S7CuringDriver`；注册 `CuringMonitorService`、`CuringExportService`、`CuringHostedService`。
7. **会话**：`WebSession` 以 Scoped 注册，每个 Blazor Circuit 一份。
8. **初始化**：建用户库表 → 无用户时创建 `admin / Admin@123` → `CuringMonitorService.InitializeAsync()` 建表并建立窑状态。
9. **中间件**：异常处理（非开发环境）→ `UseForwardedHeaders` → **HEAD 请求短路返回 200** → 静态文件 → 防伪令牌。
10. **端点**：`/health`、Razor 组件、`/exports/{file}`、`/api/curing/*`。

关键代码事实：

- `CuringHostedService` 用 `PeriodicTimer(2s)` 调 `PollOnceAsync(2)`，**任何轮询异常只记录日志，不停止服务**。
- HEAD 短路是因为 UptimeRobot 用 HEAD 探测，而 minimal API 路由只接受 GET，会返回 405 被误判为 DOWN。
- `/exports/{file}` 用 `Path.GetFileName` 过滤，防目录穿越，只允许下载 `Data/Exports` 下的 xlsx。

---

## 4. 采集主链路

```mermaid
sequenceDiagram
    participant T as PeriodicTimer(2s)
    participant H as CuringHostedService
    participant M as CuringMonitorService
    participant D as ICuringDriver
    participant C as ChamberCompliance
    participant S as CuringStore
    participant U as Blazor UI

    T->>H: WaitForNextTick
    H->>M: PollOnceAsync(2)
    M->>D: ReadAllAsync(2)
    D-->>M: N 个 CuringChamberSnapshot
    M->>M: 更新内存状态 / 曲线缓冲(≤600) / 峰值 / 阶段进度
    M->>M: Round 变化 → 生成 6 片管片档案
    M->>C: Evaluate(snapshot, ts)
    C-->>M: AlarmTransition 列表
    M->>S: InsertAlarm / ClearAlarm
    M->>S: InsertSegments + InsertQuality（模拟质检）
    M->>S: AppendCurve（每 15 帧 ≈ 30s）
    M->>S: QueryOpenAlarms
    M-->>U: Updated 事件 → 页面刷新
```

每帧处理要点：

| 环节 | 行为 |
|---|---|
| 采样 | 驱动返回全部窑快照；真实驱动时间戳为墙钟，模拟驱动为虚拟工艺时间 |
| 曲线 | 内存环形缓冲，单窑最多 600 点（约 20 分钟 @2s 全帧）；落库按 15 帧批量写一次 |
| 批次 | `Round` 变化即认为上一轮结束：生成 6 片管片（编号 `{窑号}-B{轮次:0000}-{1..6}`） |
| 累计时长 | 写入**配方理论总时长**（默认 720 min），不用时间戳差值，避免模拟加速失真 |
| 质检 | 演示逻辑：`SegmentNo` 字符 ASCII 和 `% 9 == 0` 判为"疑似缺陷"（置信度 0.72），其余"合格"（0.98） |
| 报警 | 先落库再刷新活动报警列表，页面按窑分配 |
| KPI | 在养窑数、当日产量、总片数、合格率、活动报警数、平均峰值温度 |

> 报警判定与数据库 IO 都在锁外执行，锁只保护内存状态（`_lock`）；状态机由单线程轮询推进，内部无锁。

---

## 5. 报警子系统

### 5.1 规则集（`CuringRuleSet.CreateDefault()`）

| 代码 | 级别 | 确认延时 | 恢复延时 | 触发条件 |
|---|---|---|---|---|
| `ALM-CURE-OVERTEMP` | 一级 | 5 s | 5 s | 恒温段温度 > 目标 + 5 ℃ |
| `ALM-CURE-LOWTEMP` | 一级 | 15 s | 5 s | 恒温段温度 < 目标 − 5 ℃ |
| `ALM-CURE-LOWHUM` | 二级 | 15 s | 5 s | 恒温段湿度 < 90 %RH |
| `ALM-CURE-HEATFAST` | 一级 | 10 s | 5 s | 升温段速率 > 配方上限（15 ℃/h） |
| `ALM-CURE-COOLFAST` | 一级 | 10 s | 5 s | 降温段速率绝对值 > 上限（10 ℃/h） |
| `ALM-CURE-PRESTOP` | 二级 | 即时 | 5 s | 静停累计 < 60 min 就进入升温 |
| `ALM-CURE-DELTAT` | 一级 | 即时 | 5 s | 完成阶段温度 − 25 ℃ > 20 ℃ |
| `ALM-CURE-DOOR` | 二级 | 10 s | 10 s | 升温/恒温段窑门未关闭 |
| `ALM-CURE-STEAM` | 二级 | 10 s | 10 s | 升温/恒温段蒸汽阀未开启 |
| `ALM-COMM-LOSS` | 一级 | 2 s | 即时 | 通信中断（系统类，当前未接线） |

### 5.2 四态状态机

```mermaid
stateDiagram-v2
    [*] --> Normal
    Normal --> PendingOn: 条件成立（DelayOn > 0）
    Normal --> Active: 条件成立且 DelayOn = 0
    PendingOn --> Normal: 延时内条件消失
    PendingOn --> Active: 持续 ≥ DelayOn
    Active --> PendingOff: 条件消失且 DelayOff > 0
    Active --> Normal: 条件消失且 DelayOff = 0
    PendingOff --> Active: 延时内条件复现
    PendingOff --> Normal: 持续 ≥ DelayOff
    Active --> [*]: 仅产生一次 Raised 事件
```

- 状态机只依赖 `(condition, nowUtc)`，不访问数据库/PLC/UI，可独立单测。
- `Hold(nowUtc)` 会把计时起点推到当前时刻，用于"通信异常期间冻结工艺报警判定"，避免用失效数据误判或误恢复。
- 每次 `Evaluate` 最多返回一个 `AlarmTransition`（`Raised` 或 `Cleared`），服务层据此写库。

### 5.3 与通用报警引擎的关系

- `HydraulicMonitor.Domain.Alarms.AlarmEngine` 是液压侧的单设备聚合器（工艺报警 + 系统报警 + `PlcHealth`），**养护域未直接使用**。
- 养护域用 `ChamberCompliance` 为**每窑 × 每条规则**各建一个 `AlarmStateMachine`，实现了同样的防抖语义。
- 差异点：`ChamberCompliance` 对 `AlarmKind.System` 规则固定传 `false`，所以 `ALM-COMM-LOSS` 永不触发；通信失败只体现在日志与"无新数据"上。

---

## 6. 配方与参数

### 6.1 默认配方

| 阶段 | 目标温度 | 目标湿度 | 时长 | 升温上限 | 降温上限 |
|---|---|---|---|---|---|
| 静停 PreStop | 25 ℃ | 60 %RH | 120 min | 15 ℃/h | 10 ℃/h |
| 升温 Heating | 55 ℃ | 85 %RH | 180 min | 15 ℃/h | 10 ℃/h |
| 恒温 Holding | 55 ℃ | 92 %RH | 240 min | 15 ℃/h | 10 ℃/h |
| 降温 Cooling | 25 ℃ | 60 %RH | 180 min | 15 ℃/h | 10 ℃/h |
| **合计** | | | **720 min** | | |

内置两个配方：`R-01 标准蒸养（Φ6.2m 管片）`、`R-02 早强蒸养（Φ5.4m 管片）`。

### 6.2 配方生命周期

1. 启动时从 `CuringRecipeConfig` 表读取 JSON 覆盖驱动默认配方（解析失败回退默认）。
2. 工程师在 `/curing-recipes` 页面编辑 → `ICuringDriver.UpdateRecipeAsync` + `Store.SaveRecipeAsync`。
3. 模拟驱动：立即更新所有同配方号窑；真实 S7 驱动：**只更新内存缓存**，PLC 侧配方块未写入。
4. 服务层每帧按快照中的 `RecipeNo` 同步最新配方到内存状态。

### 6.3 强度推定（Nurse-Saul 成熟度法）

等效 20 ℃ 龄期：

```text
te = Σ [ max(0, (T_i − (−10)) / (20 − (−10)) ) × Duration_i / 60 ]
```

经验强度：

```text
f = 8.5 × ln(te) + 2.0        结果截断到 [0, 设计强度 60 MPa]
```

以默认 720 min 配方为例：`te ≈ 21.0 h`，`f ≈ 27.9 MPa`。参数 `a / b / 设计强度` 可在现场按试块标定替换。

---

## 7. Web 层

### 7.1 页面与路由

| 路由 | 组件 | 说明 |
|---|---|---|
| `/`、`/board` | `Board.razor` | 9 宫格指挥大屏（KPI / 窑阵 / 成熟度 / 2D 拓扑 / 曲线 / 质检流水线 / 报警 / 甘特 / 系统状态） |
| `/chambers` | `Chambers.razor` | 12 窑卡片总览，异常置顶 |
| `/chambers/{No}` | `ChamberDetail.razor` | 单窑详情：曲线、阶段进度、阀门状态、报警 |
| `/segments` | `Segments.razor` | 管片追溯（一片一档） |
| `/curing-alarms` | `CuringAlarms.razor` | 报警中心（活动 + 历史 + 确认） |
| `/curing-quality` | `CuringQuality.razor` | AI/人工质检闭环，人工复核 |
| `/curing-recipes` | `CuringRecipes.razor` | 配方编辑与保存（工程师/管理员可编辑） |
| `/users` | `Users.razor` | 用户管理（管理员） |
| `/login` | `Login.razor` | 登录 |

### 7.2 认证与权限

| 项 | 实现 |
|---|---|
| 密码哈希 | PBKDF2-SHA256，210000 次迭代，16 B 盐，32 B 输出，自描述串 `PBKDF2$210000$salt$hash` |
| 比较方式 | `CryptographicOperations.FixedTimeEquals` |
| 失败锁定 | 连续 5 次失败锁定 5 分钟；锁定期内即使密码正确也拒绝 |
| 用户不存在 | 走一次等时哈希，避免时序侧信道泄露账号是否存在 |
| 审计 | 登录成功/失败均写 `AuditLog` |
| 角色 | `Operator`(0) / `Engineer`(1) / `Admin`(2) |
| 会话 | `WebSession`（Scoped，Circuit 级，内存态，刷新页面需重新登录） |
| 权限边界 | 配方页 `CanEdit` 仅工程师/管理员；**该限制在 UI 层，非 API 层强制** |

### 7.3 REST API（无鉴权）

| 方法 | 路径 | 返回/说明 |
|---|---|---|
| GET | `/health` | `{status:"ok",system:"segment-curing",utc}` |
| GET | `/api/curing/kpi` | 看板 KPI |
| GET | `/api/curing/chambers` | 全部窑的窑号、名称、阶段、温度、湿度、剩余分钟、批次、报警数 |
| GET | `/api/curing/alarms` | 当前未恢复报警 |
| GET | `/api/curing/segments?limit=N` | 管片追溯（默认 100，上限 1000） |
| GET | `/api/curing/quality` | 最近 200 条质检记录 |
| POST | `/api/curing/quality` | AI 视觉模型上报：`{segmentNo,result,defectType,confidence}` |
| GET | `/exports/{file}` | 下载 `Data/Exports` 下的 Excel |

> 这些端点**没有身份认证**，拿到地址即可读取生产数据、写入质检记录。公网部署时必须加网关鉴权或仅限内网访问。

---

## 8. 部署形态

| 形态 | 适用场景 | 说明 |
|---|---|---|
| 本地 `dotnet run` | 开发 | `dotnet run --project src/SegmentCuring.Web --no-launch-profile` |
| Docker | 现场工控机 / 服务器 | 发布 `SegmentCuring.Web`，暴露 8090，卷挂 `/app/Data` |
| Render Blueprint | 演示 | `render.yaml`：Docker 运行时、`/health` 健康检查、`autoDeploy`、免费层临时磁盘 |
| 现场内网 | 真实 PLC | 必须与 PLC 可路由；云端实例无法访问车间 PLC |

环境变量：

| 变量 | 默认 | 说明 |
|---|---|---|
| `PORT` | 8090 | 监听端口，PaaS 动态注入 |
| `Curing__UseFake` | `true` | `false` 切换真实 S7 驱动 |
| `Curing__IpAddress` | `192.168.0.2` | PLC IP |
| `Curing__ChamberCount` | `12` | 窑数量，必须与 PLC DB 数量一致 |
| `Curing__TimeScale` | `300.0` | 模拟驱动时间加速（1 真实秒 = 5 工艺分钟） |
| `Database__Path` | `Data/curing-system.db` | 用户/审计库 |
| `Curing__DbPath` | `Data/curing.db` | 养护业务库 |
| `ASPNETCORE_ENVIRONMENT` | Production | |
| `DOTNET_gcServer` | 0 | 降低内存占用 |

---

## 9. 已知限制与演进建议

| 类别 | 现状 | 影响 | 建议 |
|---|---|---|---|
| 控制能力 | 纯只读，无任何写 PLC 通道 | 不能远程调节阀门/配方 | 明确由 PLC 负责控制；若要下发配方需新增写入与回读校验 |
| 通信报警 | `ALM-COMM-LOSS` 未接线 | 断线只有日志，看板无红灯 | 服务层按帧失败驱动系统报警 |
| 数据持久性 | Render 免费层临时磁盘 | 重新部署丢历史 | 付费磁盘或现场部署 |
| 曲线存储 | 内存 600 点 + 每 30 s 落库 | 重启丢最近 30 s，长期查询无降采样 | 增加启动回填与按小时聚合表 |
| 归档/保留 | 养护库无归档任务 | 表会无限增长 | 复用 `ArchiveService` 按月归档 |
| 权限 | UI 层限制，REST 无鉴权 | 任意人可读/写质检 | API 加 Token/网关，服务端强制权限 |
| 可观测性 | 仅日志 + `/health` | 无指标、无报警外发 | 增加健康指标、Webhook/短信通知 |
| 测试 | 无测试项目 | 状态机/合规条件回归靠人工 | 为 `ChamberCompliance`、`StrengthEstimator`、状态机补单测 |
| 并发 | 单 `_lock` + 单写连接 | 12 窑 2 s 周期足够；扩展窑数需评估 | 采集与落库分离（Channel 生产者消费者） |
| 模拟数据 | 质检结果由哈希决定 | 看起来像 AI，实则确定性规则 | 明确标注演示数据，接入真实视觉服务 |

---

## 相关文档

- [PLC 硬件架构](hardware-architecture.md)
- [数据结构](data-structures.md)
- [方案设计 v1.0](../管片养护车间数据看板_方案_v1.0.md)
