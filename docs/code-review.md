# 管片养护系统 · 代码审查报告

> 审查对象：`lbl1988/segmentCuringSystem`（main 分支）
> 代码基线：`eebde87`（源码未改动），文档基线：`9a56695`
> 审查日期：2026-12-08
> 审查范围：全部后端源码（驱动 / 服务 / 存储 / 认证 / API）+ 9 个页面交互逻辑；CSS 与 SVG 仅核对视觉与数据逻辑，未逐像素检查
> 严重度：**P0** 数据错误或丢失 · **P1** 现场可用性 / 安全 · **P2** 一致性与工程卫生

---

## 0. 结论摘要

| 级别 | 数量 | 核心风险 |
|---|---|---|
| P0 | 6 | PLC 离线导致应用起不来；报警重复与幽灵报警；重启后批次档案被覆盖；配方改动不生效；写连接并发不安全；落库失败整批丢数据 |
| P1 | 6 | 通信中断无报警；UI 并发枚举崩溃；API 与导出无鉴权；KPI 被截断；报警历史查询放大 |
| P2 | 11 | 数据口径矛盾、权限与账号自锁、会话易失、死代码与无用依赖、文档与实现不一致、无测试 |

**建议先修 P0 第 1~6 条**，改动集中在 `Program.cs`、`CuringMonitorService.cs`、`CuringStore.cs`、`SqliteDatabase.cs` 四个文件，可一次提交并补关键单测。

---

## 1. P0：会导致数据错误或丢失

### P0-1 PLC 离线时应用无法启动

- **位置**：`src/SegmentCuring.Web/Program.cs`
- **现象**：`app.Run()` 之前 `await app.Services.GetRequiredService<CuringMonitorService>().InitializeAsync()`，其中会同步执行一次 `_driver.ReadAllAsync(0)`。
- **影响**：`Curing__UseFake=false` 且 PLC 未上电 / 断网 / DB 未建时，`S7CuringDriver` 抛 `InvalidOperationException`，进程直接退出；容器平台会反复重启，现场表现为"系统打不开"。
- **建议**：初始化只建表与创建空窑状态；首次采集放到 `CuringHostedService` 内 try/catch，失败时保持"离线"状态并在页面提示。

### P0-2 报警重复与幽灵报警

- **位置**：`src/HydraulicMonitor.Curing/CuringStore.cs`、`CuringMonitorService.cs`
- **现象**：
  1. `CuringAlarm` 没有"同一窑 + 同一代码仅一条未恢复"的约束（液压侧 `AlarmEvent` 有部分唯一索引，养护侧漏了）。
  2. 重启后状态机全部回到 `Normal`，库里旧的 `ClearedAt IS NULL` 记录不会被清理；条件持续时会再插一条新记录。
  3. `ClearAlarmAsync` 用 `ORDER BY Id DESC LIMIT 1` 只关闭最新一条，旧记录永久停留在活动列表。
- **影响**：活动报警列表出现重复项与永不消失的幽灵报警，现场无法据此判断真实工况。
- **建议**：加部分唯一索引 `(AlarmCode, ChamberNo) WHERE ClearedAt IS NULL`；启动时对未恢复报警做一次对账（重建或关闭），`ClearAlarmAsync` 改为关闭该组合下所有未恢复记录。

### P0-3 重启后批次档案被 INSERT OR REPLACE 覆盖

- **位置**：`CuringMonitorService.cs`（`_batches`）、`CuringStore.InsertSegmentsAsync`
- **现象**：批次只存在于内存字典，`SegmentNo = {窑号}-B{轮次:0000}-{序号:00}` 同时是主键；重启后以当前 PLC 轮次重建批次，写库使用 `INSERT OR REPLACE`。
- **影响**：同一轮次号会被重新生成，直接覆盖上一轮 6 片的历史记录（入/出窑时间、峰值、强度全部被改写）；PLC 轮次复位到 1 时会覆盖最早一批。
- **建议**：持久化批次表（`CuringBatch`：窑号、轮次、批次号、入窑时间、配方），启动时按库内最大轮次续接；`SegmentNo` 中引入批次 GUID 或启动序号，禁用 REPLACE。

### P0-4 配方修改不影响报警判定

- **位置**：`CuringMonitorService.InitializeAsync` / `ChamberCompliance`
- **现象**：每个窑的 `ChamberCompliance` 在初始化时以当时配方构造并长期持有；页面修改配方后只更新 `state.Recipe` 与驱动缓存。
- **影响**：超温/低温/速率等阈值的判定基准仍是旧配方，改配方后报警行为与页面显示不一致，直到重启。
- **建议**：配方保存成功后重建该窑 `ChamberCompliance`，或让判定每次从 `state.Recipe` 读取当前值。

### P0-5 全局单写连接被并发使用

- **位置**：`src/HydraulicMonitor.Infrastructure/Database/SqliteDatabase.cs`
- **现象**：`WriterConnection` 为单例连接，`RunInTransactionAsync` 直接 `BeginTransaction`，没有串行化保护；调用方包括登录、审计、用户管理，均来自不同 Blazor Circuit 的线程池线程。
- **影响**：并发登录或审计写入时出现"嵌套事务 / database is locked / 连接正在使用"等异常，表现为偶发登录失败。
- **建议**：写路径加 `SemaphoreSlim(1,1)`，或每次写新建连接（WAL + busy_timeout 已具备）。

### P0-6 落库失败导致整批数据丢失

- **位置**：`CuringMonitorService.PollOnceAsync`
- **现象**：先更新内存（含 `_batches` 换轮与管片生成），再调用 `InsertSegmentsAsync`；任何写库异常都会跳过后续步骤（曲线落盘、报警刷新），而内存批次已经推进。
- **影响**：该轮 6 片档案永久缺失；报警写入失败后状态机不再产生迁移事件，报警可能永不落库。
- **建议**：落库成功后再提交内存状态；管片生成与写入做成幂等重试；每个窑、每个存储步骤独立捕获异常。

---

## 2. P1：现场可用性与安全

### P1-1 通信中断无报警、故障位未使用、在线状态恒真

- **位置**：`ChamberCompliance.cs`、`S7CuringDriver.cs`、`CuringMonitorService.cs`
- **现象**：
  - `ALM-COMM-LOSS` 规则存在，但 `ChamberCompliance` 对系统类规则固定传 `false`，永不触发。
  - `DBX18.3` 故障位已解析，未映射任何报警。
  - `state.Online` 每帧被置 `true`，断线时没有帧，也没有置 `false` 的路径，界面无离线标识。
- **影响**：PLC 断线、CPU 故障、现场设备故障在看板上都表现为"数据停住但一切正常"。
- **建议**：按帧成败驱动通信报警；补故障位规则；`Online` 按最近成功采集时间判定并展示。

### P1-2 采集线程与 UI 并发枚举同一集合

- **位置**：`CuringMonitorService.Chambers`、`CuringChamberState.Points / ActiveAlarms`、`ChamberDetail.razor`、`SvgCuringChart.razor`、`Board.razor`
- **现象**：`Chambers` 返回 `_chambers.ToList()` 浅拷贝，元素内部 `Points`、`ActiveAlarms` 仍是普通 `List`；采集线程在锁内 `Add / RemoveAt / Clear / AddRange`，页面在锁外枚举。
- **影响**：偶发 `InvalidOperationException: Collection was modified`，表现为页面突然 500 或 Circuit 断开。
- **建议**：对外返回不可变快照（`ToArray()`），或对列表读写统一加锁；图表组件接收副本。

### P1-3 外部接口与导出无鉴权

- **位置**：`Program.cs`、`CuringRecipes.razor`、`CuringQuality.razor`、`CuringAlarms.razor`
- **现象**：`/api/curing/*` 与 `/exports/{file}` 无任何认证；配方保存、质检复核、报警确认只在 UI 上做角色判断，未调用 `AuthService.Require`。
- **影响**：任何能访问地址的人可读取生产数据、下载报表、写入质检结果；操作员可绕过界面修改配方。
- **建议**：API 加 Token 或网关鉴权；所有写操作在应用层执行 `Require(session, permission)`；导出链接加签名或鉴权。

### P1-4 `/api/curing/segments` 漏传 limit 返回 400

- **位置**：`Program.cs`
- **现象**：处理函数签名为 `int limit`，非可空且无默认值，最小 API 视为必填。
- **影响**：第三方按 README 直接调用不带参数时得到 400，容易被误判为服务故障。
- **建议**：改为 `int? limit` 或 `int limit = 100`。

### P1-5 KPI 被 1000 条截断且日界时区错误

- **位置**：`CuringMonitorService.GetKpiAsync`
- **现象**：`QuerySegmentsAsync(1000)` 后在此基础上统计 `TotalSegments / TodayOutput / PassRate / AvgPeakTemp`；"当日"用 `DateTime.Today`（服务器本地时区，Render 为 UTC）。
- **影响**：累计数超过 1000 后不再增长；国内 08:00 前"当日产量"统计的是前一天。
- **建议**：KPI 改为聚合 SQL；时区统一 `Asia/Shanghai`；`limit` 只用于列表展示。

### P1-6 报警历史查询放大

- **位置**：`CuringAlarms.razor`、`CuringStore`
- **现象**：每 3 秒、每个客户端执行一次近 7 天报警查询，`CuringAlarm.RaisedAt` 无索引。
- **影响**：报表页同时打开多个时数据库读压力线性放大，表增长后明显变慢。
- **建议**：加 `(RaisedAt)` 索引；活动报警走推送或 5~10 秒轮询，历史按需加载。

---

## 3. P2：一致性与工程卫生

| 编号 | 位置 | 问题 | 建议 |
|---|---|---|---|
| P2-1 | `CuringSegment.Status` | 质检可能判"疑似缺陷"，管片状态恒写"合格"，两页面口径矛盾 | 状态由质检结论驱动，或增加独立"质检状态"字段 |
| P2-2 | `CuringRecipes.razor`、`S7CuringDriver.cs` | 页面称"下发生效（S7 驱动写 PLC DB）"，实际真实驱动只改内存；保存无审计、无版本、无回滚 | 修正文案；补审计与版本号；PLC 写入单独实现并回读校验 |
| P2-3 | `Users.razor`、`UserManagementService` | 管理员可把自己降级；可禁用/删除"最后一个管理员"；密码无长度与复杂度要求 | 增加"最后一名管理员"保护与自我降级拦截；定义最小密码策略 |
| P2-4 | `Login.razor` | 锁定时长用 `TimeSpan.Minutes`（分量）而非 `TotalMinutes`，`+1` 写法易误读 | 统一用 `TotalMinutes` 向上取整 |
| P2-5 | `Users.razor` | 页面标题写成"液压站监控系统" | 改为管片养护系统 |
| P2-6 | `WebSession` | 会话只存在 Circuit 内存，刷新页面即退出登录 | 改用 Cookie 认证或持久化会话票据 |
| P2-7 | `SqliteDatabase.CreateReader` | 连接 Dispose 后仍留在 `ConcurrentBag` 中，只增不减 | 移除登记逻辑或改为有界池 |
| P2-8 | `Board.razor` | `DailyTargetSegments = 120`（注释 5 片/批）与实际 6 片/批矛盾；`TargetBarH()` 恒 60；"平均峰值目标 60±3"与配方 55 ℃ 不符；"累计管片"面积图由窑批次号拼接，与真实累计无关；每 2 秒重复查 1000 行 + 每屏各查报警 | 目标值改为配置；修正文案；面积图改用真实统计；KPI 缓存 5~10 秒 |
| P2-9 | `SvgCuringChart.razor` | 横轴固定按 600 点满量程，重启后少量点挤在左侧 | 按实际点数缩放 |
| P2-10 | 全仓库 | 拆分遗留：3 个 `Class1.cs`、液压侧 `MonitorService/PlcPollingService/ThresholdWriteService/ArchiveService/RetentionService/ExportService`、`SqliteAlarmRepository/SqliteRealTimeDataRepository/IPlcDriver` 未使用；`Directory.Packages.props` 仍挂 LiveCharts(WPF)、CommunityToolkit、xunit 等无关包；`curing-system.db` 中 `RealTimeData`/`AlarmEvent` 为空表 | 删除死代码与无用依赖；或明确标注为"共享底层，保留" |
| P2-11 | `README.md` | 多处仍写"5 窑 / 5 窑错峰 / 5 窑状态灯"，实际默认 12；写"支持 S7-1200/1500"，DI 未暴露 `CpuType`；端口说明与 `launchSettings.json`（5096/1191）不一致 | 按实际实现统一修订 |
| P2-12 | 工程流程 | 无测试项目；`/health` 恒返回 ok，PLC 断线也显示健康 | 补状态机/合规/强度推定单测；健康检查纳入"最近一次采集成功时间" |

---

## 4. 建议处理顺序

1. **P0-1 ~ P0-6**：启动健壮性、报警对账、批次持久化、配方热更新、写连接串行化、落库与内存提交顺序。
2. **P1-1、P1-2**：离线可见性、集合并发安全。
3. **P1-3、P1-4**：接口鉴权、参数默认值。
4. **P1-5、P1-6**：KPI 口径与查询优化。
5. **P2 全量**：结合一次"口径统一 + 死代码清理 + 文档修订"的专项提交处理。

---

## 5. 验证建议

| 场景 | 验证方法 | 预期 |
|---|---|---|
| PLC 离线启动 | `Curing__UseFake=false` 指向不存在的 IP 启动 | 应用正常起，页面显示离线，日志有重连记录 |
| 报警重启一致性 | 触发超温后重启进程 | 活动报警仍为 1 条，无重复、无幽灵 |
| 批次覆盖 | 记录一轮管片后重启，等待下一轮 | 历史记录数量增加，旧记录字段不变 |
| 配方热更新 | 改恒温目标温度后观察判定 | 报警阈值立即按新配方生效 |
| 并发登录 | 10 个浏览器同时登录 | 无 500、无锁库异常 |
| 并发渲染 | 4 个大屏 + 持续采集 | 无 `Collection was modified` |
| KPI 口径 | 造 1200 片数据后查看 KPI | 累计数 > 1000，日界按东八区 |

---

## 6. 实施记录（2026-12-08）

本轮已按上述顺序完成修复，`dotnet build SegmentCuring.sln -c Release` 为 0 警告 0 错误，
新增 `tests/SegmentCuring.Tests`（xunit）8 个用例全部通过。
P2-6（会话持久化）与 P2-10（死代码清理）已在后续补充提交中完成，全部 23 项均已闭环。

| 编号 | 状态 | 修复要点 |
|---|---|---|
| P0-1 | ✅ | 启动初始化 try/catch；首次读 PLC 失败用离线占位快照启动；轮询失败不抛异常 |
| P0-2 | ✅ | 报警表加部分唯一索引 `(ChamberNo,AlarmCode) WHERE ClearedAt IS NULL`；启动对账关闭历史未恢复记录；`InsertAlarm` 改 UPSERT；`ClearAlarm` 关闭该组合全部记录 |
| P0-3 | ✅ | 新增 `CuringBatch` 持久化批次表；批次号改为库内最大序号续接；管片写入改 `ON CONFLICT DO NOTHING`，不再 REPLACE 覆盖 |
| P0-4 | ✅ | 每帧比对驱动配方，变化时重建该窑 `ChamberCompliance` 并清理残留报警 |
| P0-5 | ✅ | `SqliteDatabase.RunInTransactionAsync` 加 `SemaphoreSlim(1,1)` 串行；移除只增不减的 reader 登记 |
| P0-6 | ✅ | 批次/管片/质检/报警/曲线各步骤独立 try/catch；批次落库成功后才提交内存 tracker，失败下一帧重试 |
| P1-1 | ✅ | 新增 `EvaluateSystem` 驱动 `ALM-COMM-LOSS`；补 `ALM-CURE-FAULT`（DBX18.3 故障位）；`Online` 按成功/失败帧切换并展示离线 |
| P1-2 | ✅ | `CuringChamberState.Points / ActiveAlarms` 改为加锁内部集合 + 快照属性 |
| P1-3 | ✅ | 新增 `Api:Key` 与 `X-Api-Key` 中间件；配方保存/报警确认/质检复核补应用层 `Require`；配方保存写审计 |
| P1-4 | ✅ | `/api/curing/segments` 的 `limit` 默认 100 |
| P1-5 | ✅ | KPI 改聚合 SQL（累计/当日/合格/平均峰值 + 近 7 天曲线），日界按 `Asia/Shanghai`，服务内缓存 5 秒 |
| P1-6 | ✅ | 新增 `IX_CuringAlarm_Raised`、`IX_Quality_Checked`；报警页活动 3 秒、历史 30 秒刷新 |
| P2-1 | ✅ | 质检疑似缺陷回写管片状态为“待复检”，人工复核后回写“合格/返工” |
| P2-2 | ✅ | 修正配方页“写 PLC DB”文案；配方保存写审计 |
| P2-3 | ✅ | 阻止自我降级；禁用/删除/降级最后一名启用管理员被拒绝；密码策略 ≥8 位且含字母数字 |
| P2-4 | ✅ | 锁定提示改用 `TotalMinutes` 向上取整 |
| P2-5 | ✅ | 用户管理页标题改为“管片养护系统” |
| P2-6 | ✅ | 改用服务端 Cookie 认证（`curing.auth`，HttpOnly/Lax，12 小时滑动过期）。登录由 `/auth/login` 端点校验后 `SignInAsync` 写入 Cookie，注销走 `/auth/logout` 清除；`WebSession` 在布局首次渲染前从 Cookie 的 ClaimsPrincipal 同步装配，刷新时首个请求即完成身份识别，无加载占位、无闪烁。Data Protection 密钥环显式持久化到 `Data/keys`（可用 `DataProtection:KeyPath` 覆盖），随 `/app/Data` 数据卷保留，容器重建后登录态不失效。已实测登录→F5 保持登录、重启进程后旧 Cookie 仍有效、注销→F5 仍为登录页 |
| P2-7 | ✅ | 移除 `CreateReader` 的 `ConcurrentBag` 登记 |
| P2-8 | ✅ | 当日目标按实际窑数×2 批×6 片计算；修正“平均峰值 55±3”文案；累计管片图改用近 7 天真实完工数；KPI 缓存 5 秒 |
| P2-9 | ✅ | 曲线横轴按实际点数缩放 |
| P2-10 | ✅ | 已删除 3 个 `Class1.cs`、液压侧 `MonitorService/PlcPollingService/ThresholdWriteService/ArchiveService/RetentionService/ExportService/AlarmPersistenceHandler/ThresholdValidationService`、`SqliteAlarmRepository/SqliteRealTimeDataRepository/SqliteArchiveStore`、`IPlcDriver`；移除 `LiveCharts(WPF)`、`CommunityToolkit` 无用包版本 |
| P2-11 | ✅ | README 与 launchSettings 统一为 12 窑、S7-1200 默认、8090 端口、API limit、`Api:Key` |
| P2-12 | ✅ | `/health` 增加 driver/lastPollUtc/stale；新增 xunit 测试项目并加入解决方案 |

---

## 相关文档

- [PLC 硬件架构](hardware-architecture.md)
- [软件架构](software-architecture.md)
- [数据结构](data-structures.md)
