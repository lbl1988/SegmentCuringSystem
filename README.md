# 管片养护监控系统 · Segment Curing Monitor

面向地铁/隧道管片蒸养车间的实时监控与智能分析平台。Blazor Server 深色工业大屏，默认 12 窑错峰，支持 S7-1200（默认 CPU，S7-1500 需按现场调整机架/槽位与 DB 规划）PLC 直连，四阶段养护状态机，Nurse-Saul 成熟度强度推定，AI 视觉检测闭环。

默认端口 **8090**（可通过 `PORT` 环境变量覆盖）。

---

## 快速开始

### 前置条件
- [.NET 8 SDK](https://dotnet.microsoft.com/download) 或更高版本
- Windows / Linux / macOS

### 运行

```bash
# 克隆后直接启动
dotnet run --project src/SegmentCuring.Web --no-launch-profile

# 浏览器访问
# http://localhost:8090

# 首次启动会自动创建默认管理员：admin / Admin@123
```

连接真实 S7 养护窑 PLC（默认模拟驱动演示）：

```bash
# 设置环境变量，或修改 src/SegmentCuring.Web/appsettings.json
Curing__UseFake=false
Curing__IpAddress=192.168.0.2
```

---

## 功能架构

```
┌─────────────────────────────────────────────────────────┐
│                    SegmentCuring.Web                     │
│  ┌────┐ ┌────┐ ┌────┐ ┌────┐ ┌────┐ ┌────┐ ┌────┐     │
│  │登录│ │大屏│ │窑区│ │追溯│ │报警│ │质检│ │配方│     │
│  └────┘ └────┘ └────┘ └────┘ └────┘ └────┘ └────┘     │
└──────────────────────┬──────────────────────────────────┘
                       │
┌──────────────────────▼──────────────────────────────────┐
│                HydraulicMonitor.Curing                   │
│  ICuringDriver ─ CuringMonitorService ─ CuringStore    │
│  ├─ CuringSimulationDriver（时间加速 x300，12 窑错峰） │
│  └─ S7CuringDriver（DB100+i 每窑 32 字节大端解析）      │
│  StrengthEstimator（Nurse-Saul 成熟度法）                │
│  ChamberCompliance / CuringRuleSet（10 条报警规则）      │
└──────────────────────┬──────────────────────────────────┘
                       │
┌──────────────────────▼──────────────────────────────────┐
│  Domain  │  Contracts  │  Application  │ Infrastructure  │
│  (报警   │  (接口契约 │  (认证/日志/   │  (SQLite/Dapper │
│   状态机) │   数据模型)│   导出)       │   Serilog)      │
└─────────────────────────────────────────────────────────┘
```

---

## 9 块指挥大屏

| # | 模块 | 可视化 |
|---|---|---|
| 1 | 核心 KPI（跨两列） | 在养窑数 · 当日产量 · 合格率 · 活动报警 · 平均峰值温度 · 累计管片 |
| 2 | 窑状态灯阵 | 按配置窑数（默认 12）状态灯 + 合规度 pill（合规/偏离/超限/故障/离线） |
| 3 | **智能养护 P3** | SVG 成熟度进度环 + Nurse-Saul 强度推定对比卡 + 批次自动轮转说明 |
| 4 | **厂区 2D 拓扑** | SVG 车间平面图（12 窑 × 状态徽章 × 实时温度 × 进度条 × 报警闪烁点） |
| 5 | 实时温湿度曲线 | 双折线（温度蓝 / 湿度橙），最近 600 点滚动 |
| 6 | **AI 质检流程 P3** | 出窑 → 视觉检测 → AI 判定 → 人工复核 → 放行/返工 流水线节点 |
| 7 | 实时报警 | 一级/二级滚动列表，触发值/阈值/时间 |
| 8 | 阶段甘特总览 | 12 窑四阶段进度条对比（静停/升温/恒温/降温） |
| 9 | 系统状态 | 采集周期、时间加速、更新时间、当前用户、驱动类型 |

---

## 项目结构

```
SegmentCuring.sln

src/
├─ HydraulicMonitor.Domain       # 报警引擎 / 状态机 / 规则集
├─ HydraulicMonitor.Contracts    # 用户 / 审计 / PLC 接口契约
├─ HydraulicMonitor.Application   # 认证 / 密码校验 / 会话
├─ HydraulicMonitor.Infrastructure# SQLite 连接 / 用户与审计仓储
├─ HydraulicMonitor.Curing        # ★ 养护核心业务域
│   ├─ ICuringDriver.cs          # 驱动抽象（模拟 / S7 可切换）
│   ├─ CuringSimulationDriver.cs # 12 窑时间加速 x300 错峰模拟
│   ├─ S7CuringDriver.cs          # DB100+i 每窑 32 字节大端解析
│   ├─ CuringMonitorService.cs    # 2s 轮询 · 批次轮转 · 管片档案 · 质检模拟
│   ├─ CuringStore.cs             # SQLite：曲线/报警/批次/管片/配方/质检
│   ├─ StrengthEstimator.cs       # Nurse-Saul 等效龄期 f = 8.5·ln(te)+2.0
│   ├─ CuringRuleSet.cs           # 10 条工艺合规规则
│   └─ ChamberCompliance.cs       # 每窑每规则 AlarmStateMachine
└─ SegmentCuring.Web             # Blazor Server 前端（端口 8090）
    ├─ Program.cs                 # DI 注册 / 健康检查 / REST API
    ├─ Components/                # Razor 组件：Board / Chambers / Segments / CuringQuality / Login ...
    ├─ Services/                  # WebSession / CuringHostedService / CuringExportService
    └─ wwwroot/app.css            # 深色工业大屏主题（360+ 行）

Dockerfile                        # 发布 SegmentCuring.Web，默认端口 8090
render.yaml                       # Render Blueprint 配置
Directory.Packages.props          # 集中包版本
```

---

## 技术栈

| 类别 | 组件 |
|---|---|
| 运行时 | .NET 8 (net8.0) |
| 前端 | Blazor Server · Bootstrap |
| PLC 通信 | S7netplus 0.20.0（默认 S7-1200，大端解析；S7-1500 需按现场调整） |
| 数据存储 | SQLite · Dapper（双库：`curing-system.db` + `curing.db`） |
| 日志 | Serilog（控制台 + 文件滚动） |
| 导入导出 | ClosedXML（Excel 报表） |
| 包管理 | Directory.Packages.props 集中版本 |

---

## REST API（供 MES / 大屏集成）

```
GET  /health                         # {"status":"ok","driver":...,"lastPollUtc":...,"stale":false}
GET  /api/curing/kpi                 # 看板 KPI
GET  /api/curing/chambers            # 所有养护窑实时状态
GET  /api/curing/alarms              # 当前活动报警
GET  /api/curing/segments?limit=100  # 管片追溯列表（limit 可省略，默认 100，最大 1000）
GET  /api/curing/quality             # AI 质检记录
POST /api/curing/quality             # AI 视觉模型上报检测结果
    body: { "segmentNo": "01-B0001-01",
            "result": "合格",
            "defectType": null,
            "confidence": 0.9 }
GET  /exports/{file}                 # 导出文件下载
```

配置 `Api:Key` 后，所有 `/api/*` 与 `/exports/*` 请求必须携带请求头 `X-Api-Key: <key>`；
未配置时保持开放（启动日志会告警）。

---

## 配置说明

### appsettings.json

```json
{
  "Database": { "Path": "Data/curing-system.db" },
  "Curing": {
    "UseFake": true,
    "IpAddress": "192.168.0.2",
    "ChamberCount": 12,
    "TimeScale": 300.0,
    "DbPath": "Data/curing.db"
  },
  "Api": {
    "Key": ""
  }
}
```

| 字段 | 默认 | 说明 |
|---|---|---|
| `Curing.UseFake` | `true` | `true`=演示模拟驱动，`false`=真实 S7 PLC |
| `Curing.IpAddress` | `192.168.0.2` | S7 PLC IP（需 Render 能连通 102 端口） |
| `Curing.ChamberCount` | `12` | 养护窑数量 |
| `Curing.TimeScale` | `300.0` | 模拟驱动时间加速倍数（1 真实秒 = 5 工艺分钟） |
| `Curing.DbPath` | `Data/curing.db` | 养护业务 SQLite 路径 |
| `DataProtection.KeyPath` | `Data/keys` | Cookie 加密密钥环目录，必须随数据卷持久化 |

环境变量可覆盖：`PORT` / `Curing__UseFake` / `Curing__IpAddress` / `Curing__ChamberCount` / `Curing__TimeScale` / `Database__Path` / `Curing__DbPath` / `DataProtection__KeyPath` / `Api__Key`

---

## 默认账号

| 用户名 | 密码 | 角色 |
|---|---|---|
| `admin` | `Admin@123` | 管理员 |

首次启动自动创建。生产环境请尽快修改或禁用。

---

## Docker

```bash
docker build -t segment-curing .
docker run -d -p 8090:8090 -v curing-data:/app/Data segment-curing
```

环境变量：
- `PORT` 覆盖监听端口（默认 8090）
- `DOTNET_gcServer=0` 降低内存占用（免费层推荐）
- `ASPNETCORE_ENVIRONMENT=Production`

`-v curing-data:/app/Data` 同时持久化 SQLite 数据库与 Data Protection 密钥环（`Data/keys`）；
两者都在同一卷内，容器重建后登录 Cookie 仍然有效。

---

## Render 部署

1. Render 控制台 → **New → Blueprint**
2. 选择本仓库（`lbl1988/segmentCuringSystem`）
3. 自动读取根目录 `render.yaml`：Docker 运行时，healthCheckPath `/health`，autoDeploy
4. 环境变量预配置（可调整）：
   - `Curing__UseFake=true`（演示模式）
   - `Database__Path=/app/Data/curing-system.db`
   - `Curing__DbPath=/app/Data/curing.db`

⚠️ Render 免费层为临时文件系统，重新部署后 SQLite 数据会重置。持久化请升级付费实例并挂载 Persistent Disk 到 `/app/Data`。

Data Protection 密钥环默认写入 `/app/Data/keys`，与数据库同卷。只要该卷持久化，重建容器或重新部署不会使已登录用户的 Cookie 失效；若卷被清空，则所有用户需要重新登录（密钥轮换的安全默认行为）。

针对免费实例（约 0.1 CPU）已做降载：实时页刷新 3 秒、报警页 5 秒、KPI 聚合缓存 30 秒、曲线最多渲染 240 点，报警列表直接读服务内存缓存、仅状态变化时查库。需要更高实时性时，升级实例后可再调小各页 `PeriodicTimer` 间隔。

---

## 上游仓库

本项目从 `HydraulicMonitor` 仓库拆分而来，共享底层 Domain / Contracts / Application / Infrastructure 四个项目。主仓库包含完整的液压监控系统 + 养护系统两套解决方案。

- [HydraulicMonitor 主仓库](https://github.com/lbl1988/HydraulicMonitor)
- [本仓库（segmentCuringSystem）](https://github.com/lbl1988/segmentCuringSystem)

---

## 规格书

| 文件 | 说明 |
|---|---|
| [管片养护车间数据看板_方案_v1.0.md](管片养护车间数据看板_方案_v1.0.md) | 方案设计：P1/P2/P3 分阶段实施 |
| [docs/README.md](docs/README.md) | 系统文档索引 |
| [docs/hardware-architecture.md](docs/hardware-architecture.md) | PLC 硬件架构：拓扑、I/O 映射、DB 布局、组态条件、调试清单 |
| [docs/software-architecture.md](docs/software-architecture.md) | 软件架构：分层、采集链路、报警状态机、页面与 API、部署 |
| [docs/data-structures.md](docs/data-structures.md) | 数据结构：PLC 字节布局、SQLite 表结构、模型与时间语义 |

