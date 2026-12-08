# 管片养护系统 · 数据结构

> 适用范围：`lbl1988/segmentCuringSystem`（main 分支，基线提交 `eebde87`，2026-12-08）
> 事实来源：`S7CuringDriver.cs`、`Models.cs`、`CuringStore.cs`、`SqliteDatabase.cs`、`Program.cs`

---

## 1. 数据分布总览

```mermaid
flowchart LR
    PLC[("PLC 侧<br/>DB100 ~ DB111<br/>32 B / 窑")] -->|S7 整块读| DRV["ICuringDriver<br/>快照对象"]
    DRV --> MEM["内存态<br/>CuringChamberState<br/>曲线 600 点 / 批次 / 进度"]
    MEM --> WEB["Blazor 页面<br/>REST API"]
    DRV --> STORE["CuringStore"]
    STORE --> DB1[("curing.db<br/>曲线 / 报警 / 管片 / 配方 / 质检")]
    STORE --> XLS["Data/Exports/*.xlsx<br/>Excel 报表"]
    AUTH["AuthService / 审计"] --> DB2[("curing-system.db<br/>用户 / 审计")]
```

| 数据域 | 载体 | 生命周期 |
|---|---|---|
| 实时工艺数据 | PLC DB | PLC 持续刷新 |
| 采样快照 | 内存 `CuringChamberState` | 进程内，重启丢失 |
| 曲线采样 | `curing.db/CuringCurve` | 持久，每 30 s 批量写入 |
| 报警事件 | `curing.db/CuringAlarm` | 持久，状态变化时写入 |
| 管片档案 | `curing.db/CuringSegment` | 持久，一轮养护 6 片 |
| 配方 | `curing.db/CuringRecipeConfig`（JSON） | 持久，工程师编辑后覆盖 |
| 质检记录 | `curing.db/QualityInspection` | 持久 |
| 用户 / 审计 | `curing-system.db` | 持久 |

---

## 2. PLC 数据结构

### 2.1 单窑数据块（DB100 + i，32 字节）

| 偏移 | 类型 | 字段 | 解析方式 | 是否使用 |
|---|---|---|---|---|
| `DBD0` | Real | 窑内温度 ℃ | `ReadSingleBigEndian(b[0..4])` | ✅ |
| `DBD4` | Real | 窑内湿度 %RH | `ReadSingleBigEndian(b[4..8])` | ✅ |
| `DBD8` | Real | 蒸汽压力 MPa | 未解析 | ⚠️ 预留 |
| `DBW12` | Int | 当前阶段 0~4 | `ReadInt16BigEndian(b[12..14])` | ✅ |
| `DBW14` | Int | 阶段已运行分钟 | `ReadInt16BigEndian(b[14..16])` | ✅ |
| `DBW16` | Int | 配方索引 | `ReadInt16BigEndian(b[16..18])` | ✅ |
| `DBX18.0` | Bool | 窑门关闭 | `(b[18] & 0x01) != 0` | ✅ |
| `DBX18.1` | Bool | 循环风机运行 | `(b[18] & 0x02) != 0` | ✅ |
| `DBX18.2` | Bool | 蒸汽阀开启 | `(b[18] & 0x04) != 0` | ✅ |
| `DBX18.3` | Bool | 故障 | `(b[18] & 0x08) != 0` | ✅ |
| `DBW20` | Int | 蒸汽阀开度 % | 未解析 | ⚠️ 预留 |
| `DBW22` | Int | 心跳 | `ReadInt16BigEndian(b[22..24])` | 采集未判定 |
| `DBW24` | Int | 批次轮次 | `ReadInt16BigEndian(b[24..26])`，`<=0` 归 1 | ✅ |
| `DBW26~31` | — | 预留 | — | — |

### 2.2 解析后的内存快照

```csharp
public sealed record CuringChamberSnapshot(
    string ChamberNo,        // "01" ~ "12"
    string Name,             // "养护窑 1"
    double TempC,            // 保留 2 位
    double HumPct,           // 保留 1 位
    CuringStage Stage,       // 越界值夹到 PreStop
    int StageElapsedMin,     // 负数归 0
    int StagePlannedMin,     // 按配方查得
    double TempRateCPerHour, // 驱动用两次采样时间差计算
    bool DoorClosed,
    bool FanRunning,
    bool SteamValveOpen,
    bool Fault,
    int Heartbeat,
    string RecipeNo,         // 由配方索引映射
    int Round,
    DateTimeOffset TimestampUtc);
```

> 温度速率在驱动内计算：`(本次温度 − 上次温度) / 两次采样时间差(h)`，保留 1 位小数；首次采样速率为 0。

---

## 3. `curing.db`（养护业务库）

路径：`Curing:DbPath`，默认 `Data/curing.db`。
初始化 PRAGMA：`journal_mode=WAL`、`synchronous=NORMAL`、`busy_timeout=5000`。
每次操作新建连接（`Cache=Shared`），不启用连接池。

### 3.1 `CuringCurve` — 曲线采样

| 列 | 类型 | 约束 | 说明 |
|---|---|---|---|
| `Id` | INTEGER | PK AUTOINCREMENT | |
| `TsUtc` | TEXT | NOT NULL | ISO-8601（`O` 格式，UTC） |
| `ChamberNo` | TEXT | NOT NULL | 窑号 |
| `Temp` | REAL | NOT NULL | ℃ |
| `Hum` | REAL | NOT NULL | %RH |
| `Stage` | INTEGER | NOT NULL | 0~4 |

索引：`IX_CuringCurve_Chamber_Ts (ChamberNo, TsUtc)`

写入策略：每 15 帧（约 30 s）批量插入一次，事务包裹；每帧 12 条（12 窑）。

### 3.2 `CuringAlarm` — 报警事件

| 列 | 类型 | 约束 | 说明 |
|---|---|---|---|
| `Id` | INTEGER | PK AUTOINCREMENT | |
| `AlarmCode` | TEXT | NOT NULL | 如 `ALM-CURE-OVERTEMP` |
| `ChamberNo` | TEXT | NOT NULL | 窑号 |
| `Level` | INTEGER | NOT NULL | 1 一级 / 2 二级 |
| `Message` | TEXT | NOT NULL | 中文描述 |
| `RaisedAt` | TEXT | NOT NULL | UTC |
| `ClearedAt` | TEXT | NULL | 恢复时间，`NULL` 表示未恢复 |
| `AckedAt` | TEXT | NULL | 确认时间 |
| `AckedBy` | TEXT | NULL | 确认人 |
| `TriggerValue` | REAL | NULL | 触发值 |
| `Threshold` | REAL | NULL | 阈值 |

索引：`IX_CuringAlarm_Open (ChamberNo, AlarmCode, ClearedAt)`

状态约定：

- 只在状态机产生 `Raised` / `Cleared` 时写库，**不随轮询重复插入**。
- `ClearAlarmAsync` 只更新该 `(AlarmCode, ChamberNo)` 下 `ClearedAt IS NULL` 的最新一条。
- `AckAlarmAsync` 只对 `AckedAt IS NULL` 的记录生效（幂等）。

### 3.3 `CuringSegment` — 管片档案

| 列 | 类型 | 约束 | 说明 |
|---|---|---|---|
| `SegmentNo` | TEXT | PK | `{窑号}-B{轮次:0000}-{序号:00}` |
| `BatchNo` | TEXT | NOT NULL | `{窑号}-B{轮次:0000}` |
| `ChamberNo` | TEXT | NOT NULL | 窑号 |
| `Spec` | TEXT | NOT NULL | 规格（来自配方） |
| `InAt` | TEXT | NOT NULL | 入窑时间（UTC） |
| `OutAt` | TEXT | NULL | 出窑时间（UTC） |
| `PeakTemp` | REAL | NULL | 本轮峰值温度 |
| `TotalMinutes` | INTEGER | NULL | **配方理论总时长**（默认 720） |
| `Status` | TEXT | NOT NULL | 当前固定写"合格" |
| `StrengthEstimate` | REAL | NULL | 强度推定 MPa |

索引：`IX_CuringSegment_Batch (BatchNo)`
写入：`INSERT OR REPLACE`，一轮 6 片，事务包裹。

> `TotalMinutes` 的口径是**配方理论值**，不是 `OutAt − InAt`。模拟驱动的时间被加速，用时间差会导致"累计 2 分钟"的错误；真实 S7 驱动下两者数量级一致。历史库中 `StrengthEstimate` 列由启动时的 `ALTER TABLE` 兼容补齐。

### 3.4 `CuringRecipeConfig` — 配方配置

| 列 | 类型 | 约束 |
|---|---|---|
| `RecipeNo` | TEXT | PK |
| `Json` | TEXT | NOT NULL |
| `UpdatedAt` | TEXT | NOT NULL |

写入：`INSERT ... ON CONFLICT(RecipeNo) DO UPDATE`。

JSON 结构示例（`System.Text.Json` 默认序列化，枚举输出为数字）：

```json
{
  "RecipeNo": "R-01",
  "Name": "标准蒸养",
  "Spec": "Φ6.2m 管片",
  "Stages": [
    { "Stage": 0, "TargetTempC": 25, "TargetHumPct": 60, "DurationMin": 120, "MaxRateUpCPerHour": 15, "MaxRateDownCPerHour": 10 },
    { "Stage": 1, "TargetTempC": 55, "TargetHumPct": 85, "DurationMin": 180, "MaxRateUpCPerHour": 15, "MaxRateDownCPerHour": 10 },
    { "Stage": 2, "TargetTempC": 55, "TargetHumPct": 92, "DurationMin": 240, "MaxRateUpCPerHour": 15, "MaxRateDownCPerHour": 10 },
    { "Stage": 3, "TargetTempC": 25, "TargetHumPct": 60, "DurationMin": 180, "MaxRateUpCPerHour": 15, "MaxRateDownCPerHour": 10 }
  ]
}
```

### 3.5 `QualityInspection` — 质检记录

| 列 | 类型 | 约束 | 说明 |
|---|---|---|---|
| `Id` | INTEGER | PK AUTOINCREMENT | |
| `SegmentNo` | TEXT | NOT NULL | 管片编号 |
| `CheckedAt` | TEXT | NOT NULL | 检测时间（UTC） |
| `Result` | TEXT | NOT NULL | `合格` / `疑似缺陷` |
| `DefectType` | TEXT | NULL | 如 `表面气孔` |
| `Confidence` | REAL | NULL | 0~1 |
| `ReviewedBy` | TEXT | NULL | 人工复核人 |
| `ReviewedAt` | TEXT | NULL | 复核时间 |
| `ReviewResult` | TEXT | NULL | 放行 / 返工 |

索引：`IX_Quality_Segment (SegmentNo)`

---

## 4. `curing-system.db`（用户与审计库）

路径：`Database:Path`，默认 `Data/curing-system.db`。
由 `SqliteDatabase` 管理：单写连接（WAL + `synchronous=NORMAL` + `busy_timeout=5000` + `foreign_keys=ON`）、只读连接（`query_only=ON`）、`SchemaInfo` 版本迁移。

| 表 | 用途 | 关键列 |
|---|---|---|
| `AppUser` | 登录账号 | `UserName`(UNIQUE)、`PasswordHash`、`Role`(0/1/2)、`IsEnabled`、`FailedCount`、`LockedUntil`、`CreatedAt`、`LastLoginAt` |
| `AuditLog` | 操作审计 | `TsUtc`、`UserName`、`Action`、`Target`、`OldValue`、`NewValue`、`Result`、`Message` |
| `SchemaInfo` | 迁移版本 | `Version`、`AppliedAt` |
| `RealTimeData` | 液压业务遗留表 | `Pressure`、`Temperature`、`Level`、`PumpRunning`、`Quality` —— **养护系统不使用** |
| `AlarmEvent` | 液压业务遗留表 | 养护系统改用 `curing.db/CuringAlarm` |

> `RealTimeData` / `AlarmEvent` 是共享底层 `SqliteDatabase` 的 V1 迁移脚本一并建出来的表，在养护仓库中处于空置状态。

---

## 5. 领域模型（C#）

| 类型 | 成员 | 说明 |
|---|---|---|
| `CuringStage`（enum） | `PreStop=0, Heating=1, Holding=2, Cooling=3, Completed=4` | 四阶段 + 完成 |
| `CuringStageSpec`（record） | `Stage, TargetTempC, TargetHumPct, DurationMin, MaxRateUpCPerHour, MaxRateDownCPerHour` | 单阶段工艺规格 |
| `CuringRecipe`（record） | `RecipeNo, Name, Spec, Stages`；派生 `TotalMinutes` | 配方 |
| `CuringStageProgress`（record） | `Stage, StageName, PlannedMin, ElapsedMin, Done, Current` | 甘特/进度 |
| `CurvePoint`（record） | `TempC, HumPct, Stage, AtUtc` | 曲线点 |
| `CuringAlarmRow`（record） | 与 `CuringAlarm` 表一一对应 | 报警行 |
| `SegmentRow`（record） | 与 `CuringSegment` 表一一对应 | 管片档案 |
| `QualityInspectionRow`（record） | 与 `QualityInspection` 表一一对应 | 质检行 |
| `CuringKpi`（record） | `ActiveChambers, TodayOutput, TotalSegments, PassRate, ActiveAlarmCount, AvgPeakTemp` | 看板 KPI |
| `CuringChamberState`（class） | `ChamberNo, Name, Recipe, Snapshot, Points(≤600), Progress, ActiveAlarms, BatchNo, RemainingMin, Online, PeakTemp` | 单窑内存态 |
| `AlarmRule`（class） | `Code, Level, DelayOn, DelayOff, SoundEnabled, Enabled, Kind` | 报警规则 |
| `AlarmTransition`（record） | `AlarmCode, Level, Kind(Raised/Cleared), AtUtc, FromState` | 状态迁移事件 |

---

## 6. 标识与编号规则

| 对象 | 规则 | 示例 |
|---|---|---|
| 窑号 `ChamberNo` | 两位数字，从 01 开始，与 DB 序号绑定 | `01` → `DB100`，`12` → `DB111` |
| 批次 `BatchNo` | `{窑号}-B{轮次:0000}` | `03-B0007` |
| 管片 `SegmentNo` | `{批次}-{序号:00}`，每轮固定 6 片 | `03-B0007-04` |
| 配方号 | `R-01`、`R-02` | 由驱动配方列表顺序决定 `DBW16` 的含义 |
| 报警代码 | `ALM-CURE-*` / `ALM-COMM-LOSS` | 见软件架构 5.1 |
| 导出文件 | `curing_report_yyyyMMdd_HHmmss.xlsx` | |

---

## 7. 时间语义与单位

| 字段 | 语义 | 注意 |
|---|---|---|
| `TimestampUtc`（快照） | 模拟驱动：虚拟工艺时间 = 批次起始 + 已跑工艺分钟；真实驱动：`UtcNow` | 决定 `InAt/OutAt` 与曲线横轴 |
| `TsUtc`（库） | 统一 `DateTimeOffset.UtcDateTime.ToString("O")` 存 TEXT | 展示层 `ToLocalTime()` |
| `TotalMinutes` | **配方理论总时长**，非时间差 | 默认 720 |
| `StageElapsedMin` | 来自 PLC `DBW14`（模拟驱动自算） | 单位：工艺分钟 |
| `TempRateCPerHour` | ℃/h | 驱动计算，非 PLC 提供 |
| `RemainingMin` | 配方总时长 − 已完成阶段时长 − 当前阶段已运行 | 仅展示，不落库 |

> 时间加速只影响演示节奏：`TimeScale=300` 时 1 真实秒 = 5 工艺分钟，一轮 720 min 约 2.4 真实分钟跑完。

---

## 8. 接口数据结构

### 8.1 `GET /api/curing/chambers`

```json
[
  {
    "chamberNo": "01",
    "name": "养护窑 1",
    "stage": "恒温",
    "tempC": 55.2,
    "humPct": 92.1,
    "remainingMin": 312,
    "batchNo": "01-B0003",
    "alarmCount": 0
  }
]
```

### 8.2 `GET /api/curing/segments?limit=100`

```json
[
  {
    "segmentNo": "01-B0002-03",
    "batchNo": "01-B0002",
    "chamberNo": "01",
    "spec": "Φ6.2m 管片",
    "inAt": "2026-12-08T02:11:03.0000000+00:00",
    "outAt": "2026-12-08T14:11:03.0000000+00:00",
    "peakTemp": 55.8,
    "totalMinutes": 720,
    "status": "合格",
    "strengthEstimate": 27.9
  }
]
```

### 8.3 `POST /api/curing/quality`（AI 视觉上报）

请求：

```json
{ "segmentNo": "01-B0002-03", "result": "合格", "defectType": null, "confidence": 0.96 }
```

- `segmentNo` 为空 → 400 `{ "error": "segmentNo 不能为空" }`
- `result` 为空 → 默认 `合格`
- 成功 → `{ "ok": true }`

### 8.4 Excel 导出结构（`CuringExportService`）

| 工作表 | 列 |
|---|---|
| 管片档案 | 管片编号 / 批次 / 养护窑 / 规格 / 入窑时间 / 出窑时间 / 峰值温度 / 累计时长 / 状态 |
| 报警记录 | 报警代码 / 养护窑 / 级别 / 消息 / 发生时间 / 恢复时间 / 触发值 / 阈值 / 确认人 |

---

## 9. 文件与目录

| 路径 | 说明 |
|---|---|
| `Data/curing.db` | 养护业务库（曲线/报警/管片/配方/质检） |
| `Data/curing-system.db` | 用户与审计库 |
| `Data/Exports/*.xlsx` | 导出报表，`/exports/{file}` 下载 |
| `logs/curing-YYYYMMDD.log` | Serilog 文件日志，保留 14 天 |
| `/app/Data`（容器卷） | Docker 数据挂载点 |

---

## 10. 容量估算（12 窑，2 s 周期）

| 数据 | 速率 | 日增 | 说明 |
|---|---|---|---|
| 曲线 | 12 行 / 30 s = 24 行/min | ≈ 3.5 万行/天 | 单行 < 100 B，含索引约 3~4 MB/天、~100 MB/月 |
| 报警 | 事件驱动 | 通常 < 100 行/天 | 抖动抑制后写入量很小 |
| 管片 | 每轮 6 片 × 12 窑 | 模拟加速下约 3.5 千片/天；真实工况远低 | 单行 < 200 B |
| 质检 | 与管片同量级 | 同上 | |

> 生产现场一轮 720 min，12 窑日产量约百片量级，实际写入量远低于演示模式。

---

## 相关文档

- [PLC 硬件架构](hardware-architecture.md)
- [软件架构](software-architecture.md)
