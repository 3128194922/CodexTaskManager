# Codex 定时任务管理器 · 完整方案

## 1. 项目概述

**定位**：Windows 本地桌面工具（WPF + WebView2），用可视化界面管理 Codex 定时任务：按时间或额度触发，在当前用户目录/提示词/模型下自动开启 Codex CLI 会话，并让该会话在 Codex 桌面端可见，可查看、可审计。

**核心目标**
- 界面配置：工作目录、提示词、模型、审批/沙箱、触发方式（时间 / 额度 / 时间+额度前置）。
- 触发可靠：Windows 任务计划程序冷触发，不依赖 GUI 常驻；支持错过补跑、锁与去重。
- 会话可见：由 Codex App Server 原生创建，自动标记桌面端可见，不改数据库/rollout。
- 额度驱动：只读 `account/rateLimits/read`，支持“重置后触发”“剩余额度≥X%触发”“到点后额度前置等待”。
- 防记录污染：任务计划程序、运行账本、日志、锁四层治理，无重复运行与孤儿记录。
- 现代 UI：WebView2 + React/TS/Fluent UI，暗/亮主题、实时日志、诊断页。

**非目标**
- 不绕过额度、不换号、不消费重置券、不代答审批。
- 不管理非本工具创建的 Windows 任务、不清理系统事件日志、不扫描/续跑用户任意未完成任务。
- 不保存/导出任何账号 token。

---

## 2. 技术栈与总体架构

### 2.1 技术选型
| 层 | 选型 |
|---|---|
| 宿主 | C# WPF (.NET 8)，自包含发布 |
| 界面 | WebView2 加载本地前端（`SetVirtualHostNameToFolderMapping("app.local", wwwroot)`，无本地端口） |
| 前端 | React 18 + TypeScript + Vite + Fluent UI v9，本地打包图标字体，无 CDN |
| 数据 | SQLite（`%LOCALAPPDATA%\CodexTaskManager\state.db`） |
| 调度 | Windows Task Scheduler COM API（`ITaskService`） |
| Codex 控制 | `codex app-server --stdio` JSON-RPC（JSONL），只读额度/列表 + 运行 turn |
| 可选增强 | 桌面 IPC（`\\.\pipe\codex-ipc`）仅在运行时探测兼容时启用 |

### 2.2 架构图
```
WebView2 前端 (wwwroot)
   │  JSON 消息桥 (invoke/result/event)
   ▼
WPF AppHost（服务层/白名单校验）
   ├─ JobStore / RunLedger / Audit（SQLite）
   ├─ SchedulerService（Task Scheduler 对账/原子更新/命名空间治理）
   ├─ RunOrchestrator（状态机/锁/幂等/重试/预算）
   │     ├─ AppServerClient（线程/轮次/事件/中断）
   │     ├─ QuotaReader（只读额度）
   │     └─ DesktopBridge（可选，探测后启用）
   ├─ QuotaAgent（额度触发代理，由看门狗任务拉起）
   └─ Doctor（引擎/协议/计划任务/额度 诊断）
宿主 CLI：
   CodexTaskManager.exe run --job <uuid> [--source schedule|quota|manual] [--fire-key ...]
   CodexTaskManager.exe quota-agent [--once]
   CodexTaskManager.exe doctor [--json]
```

### 2.3 已验证的前提（本机实测）
- `codex app-server --stdio` + `initialize(clientInfo.name="Codex Desktop")` + 环境变量 `CODEX_INTERNAL_ORIGINATOR_OVERRIDE="Codex Desktop"` + `thread/start`/`turn/start`，会话在 `state_5.sqlite` 与 rollout 自动为 `source='vscode'`、`originator='Codex Desktop'`，桌面端原生可见，无需改库。
- `account/rateLimits/read` 实测成功（约 1.7s），返回 `primary`(5h)/`secondary`(7d) 的 `usedPercent`、`resetsAt`、`windowDurationMins`、`ordinaryUsageAllowed`、`rateLimitsByLimitId`。
- `codex app-server generate-json-schema --out <dir>` 可导出当前协议 schema 用于契约校验。
- 当前桌面端 `26.1218.14179.0` 已不含 codex-auto-resume 使用的旧 IPC 方法（`thread-owner-discovery`/`thread-follower-start-turn` 等），故桌面 IPC 仅作探测增强。
- 当前 Codex CLI 没有独立 usage/quota 子命令；app-server 是唯一 CLI 通道。

---

## 3. 核心模块设计

### 3.1 EngineLocator（引擎定位）
- 优先 `%LOCALAPPDATA%\OpenAI\Codex\bin\` 下 `codex.exe`（校验符号链接/联接与进程树归属），其次用户配置路径，最后 PATH 中的 `codex`。
- 记录 App CLI 版本、MSIX 包版本；版本仅用于诊断，不按白名单阻断；协议契约由运行时校验决定可用性。

### 3.2 AppServerClient（控制面）
- 启动：`codex.exe app-server --stdio`，继承 `CODEX_HOME`，注入 `CODEX_INTERNAL_ORIGINATOR_OVERRIDE="Codex Desktop"`；不读取/复制 `auth.json`。
- 传输：JSONL，每行 JSON；独立读线程（Windows `read1` 分块）；请求自增 id、响应路由、通知队列、单消息大小上限、分阶段超时；退出清理子进程。
- 握手：`initialize {clientInfo:{name:"Codex Desktop", version}}` → `initialized`；失败即 fail-closed。
- **方法白名单**：
  - 只读：`account/rateLimits/read`、`thread/list`、`thread/read`、`thread/turns/list`、`model/list`（若存在）
  - 写：`thread/start`、`turn/start`、`turn/interrupt`、`thread/name/set`、`thread/resume`、`thread/queue/add`、`thread/queue/start`
  - 禁止：账号变更、登录、重置券、审批响应、任意 shell/RPC 透传
- 关键参数（由 schema 确认）：
  - `thread/start {cwd, model, approvalPolicy, sandbox, ephemeral:false}`
  - `turn/start {threadId, clientUserMessageId, input:[{type:"text",text}], model?, effort?, approvalPolicy?, sandboxPolicy?, cwd?, outputSchema?}`
  - `turn/interrupt {threadId, turnId}`；`thread/name/set {threadId, name}`；`thread/resume {threadId, ...}`
- 事件订阅：`AgentMessageDeltaNotification`、`TurnCompletedNotification`、`ThreadStatusChangedNotification`、`ThreadTokenUsageUpdatedNotification`、`ThreadNameUpdatedNotification`、items/工具事件；写 JSONL 原始事件 + 人类可读日志。
- 可选保底：若协议契约失败，回退 `codex exec` + 会话元数据同步（改 state_5.sqlite 的 source/originator 与 rollout 首行，先备份、事务、流式重写），并在 UI 标注当前 Runner 模式。

### 3.3 RunOrchestrator（运行状态机）
流程：
1. **预检**：引擎、登录、目录可写、同 job 文件锁、`uncertain` 记录检查、可选额度预检。
2. **落盘意图**：写 `runs(status=starting)`（含 `run_key`、`prompt_sha256`、fingerprint、`worker_pid`）。
3. **建会话**：`thread/start` → `thread/name/set`（`"<任务名> · yyyy-MM-dd HH:mm"`）。
4. **发消息**：`turn/start`（`clientUserMessageId=runId`），流式写日志。
5. **终态映射**（只看结构化字段）：`completed` → `completed` 并保存最终回复；`failed` 且 `codexErrorInfo=="usageLimitExceeded"` → 额度策略处理；`failed` 其他 → `failed`；`interrupted` → `cancelled`；超时 → `turn/interrupt`，无法确认则 `uncertain`。
6. **收尾**：`thread/read` 校验持久化；记录 thread/turn/token/耗时；释放锁；可选深链打开桌面会话。
7. **崩溃恢复**：进程不存在的 `starting/running/waiting_quota` 在下次启动标 `uncertain`/`interrupted`；校验 PID+启动时间+exe 路径防误杀，不自动重发。

状态：`queued → preflight → starting → running → waiting_quota → completed | failed | interrupted | cancelled | uncertain | blocked | skipped_quota | skipped_missed`。

### 3.4 会话可见性
- 主路径：3.2 的环境变量+clientInfo 使会话自动带桌面端可见标记；不修改数据库。
- 打开：运行完成可选调用 `codex://threads/<uuid>` 深链。
- 刷新：桌面端列表缓存由桌面端自行刷新；可选“刷新桌面端”按钮（必要时重启桌面端，需显式确认）。
- 可选 DesktopBridge：运行时探测 `\\.\pipe\codex-ipc` 与旧 follower 协议字符串，存在才启用只读快照/续跑等能力；严格帧限长 32MB、协议版本 v1/v2/v11 校验、绝不响应审批请求、不确定即停；探测失败自动禁用并显示原因。

### 3.5 QuotaReader 与额度判定
- 独立只读连接：`app-server --stdio` → `initialize` → `account/rateLimits/read`；全局最多 1 个并发额度连接。
- 规范化快照：
```
QuotaSnapshot { fetchedAt, ordinaryUsageAllowed: bool|null,
  buckets: { [limitId]: { primary/secondary:{usedPercent, resetsAt, windowDurationMins},
    rateLimitReachedType, spendControlReached, individualLimit, credits } } }
```
- 判定（fail-closed）：多桶未指定 `limit_id` → 不猜；字段缺失/非法 → `unknown`；`ordinaryUsageAllowed` 存在时必须为 `true`；`rateLimitReachedType`/`spendControlReached`/`individualLimit` 异常 → `blocked`；所有目标窗口 `usedPercent<100` 且有余额才可用；`resetsAt` 到期后加 15s 再确认；连续“数据已过期”（约 1 小时）停止并提示校时。
- 调用频率：只在预检/等待时读；等待间隔 ≥60s，定点在 `resetsAt+grace` 重查；缓存最近快照与时间戳。
- 失败处理：超时/退出/401/结构变化 → `unknown`，不当作有额度；认证失效标 `auth_required` 并停止轮询。

### 3.6 额度触发机制
三种触发模式：`schedule`、`quota`、`schedule_with_quota_gate`。

`quota_config`：
```
limit_id, window: primary|secondary|both,
condition: {kind:"on_reset", delay_after_reset_sec} |
           {kind:"remaining_at_least", remaining_percent},
require_ordinary_usage, fire_once_per_window, cooldown_sec,
catch_up_window_sec, max_wait_sec, on_quota_unknown: wait|skip
```

**唯一额度代理**（不按任务建轮询任务）：
- 自有系统任务 `\CodexTaskManager\CTM_SYSTEM_QuotaAgent`：登录启动 + 每 15 分钟重复看门狗（`IgnoreNew`），仅当存在额度相关任务时注册，否则对账删除。
- Agent 单实例互斥；按 `trigger_state.next_check_at` 在 `resetsAt+grace` 精确唤醒，有任务变更时由 GUI 命名事件唤醒；无等待任务时退出。
- `fire` 判定：事务内 `INSERT quota_fires(job_id, fire_key UNIQUE, state=claimed)` 成功才启动 `run --source quota --fire-key`；冲突跳过；启动后标 `launched`，真正 spawn 前失败可 release，spawn 结果不确定标 `uncertain` 禁止重发。
- 规则：
  - `on_reset`：启用时记录 `due_epoch=当前窗口 resetsAt`（可选启用即评估）；`now>=due+delay` 且确认可用才 fire，`fire_key="<limit>:<window>:<due_epoch>"`；触发后推进 `due_epoch` 到下一窗口；超过 `max_wait`/下一窗口 → `expired/blocked`。
  - `remaining_at_least`：目标窗口 `usedPercent <= 100-X` 且 `ordinaryUsageAllowed=true`；once/window 时 `fire_key` 含窗口 `resetsAt`，否则含冷却周期。
  - 关机错过：在 `catch_up_window_sec` 内且当前确认满足可补触发一次（标 `late=true`）；超过则记 `expired/skipped_missed`，不补多个历史窗口。
  - 任务运行中条件满足→不领 key，延后重查；手动运行不消耗 key。
- `schedule_with_quota_gate`：计划触发时预检；满足→正常运行；不满足且 wait → 写 `trigger_state(waiting_quota)` 退出，由 Agent 在额度满足时按同槽位 fire；不满足且 skip → `runs(status=skipped_quota)`；`unknown` 按配置等待/跳过，绝不触发模型。
- 轮询本身不写 `runs`，仅更新 `trigger_state` 与独立审计/环形日志。

### 3.7 SchedulerService（Windows 任务计划程序治理）
- 命名空间：`\CodexTaskManager\`；任务名 `CTM_<jobGuid>`；显示名与任务名解耦。
- 所有权标记：任务 XML 描述/作者含 `CTM:v1 job=<uuid> schema=<n>`；只修改/删除带匹配标记的任务；同名无标记任务视为冲突报告。
- 期望态来自 `jobs`；通过 COM 读写；更新为**整份替换**（不追加触发器）。
- 任务设置：`MultipleInstancesPolicy=IgnoreNew`、`StartWhenAvailable=true`、`ExecutionTimeLimit`=任务超时+宽限、一次性任务 `EndBoundary`+`DeleteExpiredTaskAfter=PT0S`、当前用户交互会话、不存密码、不注册 SYSTEM。
- 原子更新：备份 XML → 注册 staging 任务并校验 → 删除旧任务 → 重命名 staging → 更新 `scheduler_state/scheduler_hash`；失败回滚或标 `error`，不留半状态；“同步中”先禁用未来触发，运行中任务先取消再替换。
- 对账 Reconcile：启动时、变更后、每日、doctor；修复缺失、重写被改动 XML、清理带标记孤儿；结果写 `scheduler_sync_log`（不进 `runs`）。
- 遗留任务（如根目录 `Codex_DailyReview_20261230_0030`）：doctor 发现并提示迁移/接管，需用户确认；不按前缀自动删除。
- 卸载：仅清理本文件夹内带标记任务。

### 3.8 防污染与幂等（四层）
1. **任务树**：命名空间+标记+对账+原子替换，避免重复/叠加/孤儿。
2. **运行账本**：
   - `runs` 唯一键 `run_key`：计划触发 `"<jobGuid>:scheduled:<slot_epoch>"`、额度 `"<jobGuid>:quota:<fire_key>"`、手动 `"<jobGuid>:manual:<requestId>"`；
   - `runs` 建 `UNIQUE(job_id, source, slot_epoch)` 与 `UNIQUE(job_id, fire_key)`（非空）；
   - 重复触发只写 `audit_dedup.log`，不建 run/不调模型；
   - 显式重试新 `requestId` 并关联 `parent_run_id`，仅允许 `failed/interrupted` 且非 `uncertain`；`uncertain` 存在时同 job 自动触发转 `blocked`。
   - 每 job 文件锁 + `IgnoreNew` 防并发；补跑按槽位去重（不按进程启动时刻建记录）。
3. **日志/存储**：按 run 分文件、大小轮转；`runs` 默认保留 90 天或最近 N 条终态；`uncertain` 及其 attempts 永不自动删；审计/去重/同步日志分文件。
4. **锁与崩溃**：锁文件记录 pid+启动时间；启动清理死进程记录（确定 PID 复用不误杀）；孤儿锁安全回收。

### 3.9 安全模型
- 只读/写入 RPC 白名单；未知状态/未知错误 fail-closed。
- 只管理显式选择/创建的任务；不扫用户对话；不代答审批；不读账号 token；不消费重置券。
- `approvalPolicy`/`sandbox` 显式配置；默认 `workspace-write`，`danger-full-access`+`approvalPolicy:"never"` 需用户明确选择并有红色警示。
- 状态目录用户私有、拒绝符号链接；WebView2 侧 CSP、无外网、外链交系统浏览器、日志/Markdown sanitize、桥接消息白名单校验。
- 若将来提供本地 Web 面板：仅 127.0.0.1、每启动随机凭据、无 CORS、只能查看/停止/重试。

---

## 4. 数据模型（SQLite）

- **jobs**：`id(uuid), name, enabled, trigger_mode, schedule(JSON), quota_config(JSON), cwd, model, effort, approval_policy, sandbox, prompt/prompt_path, prompt_sha256, timeout_sec, thread_policy(new|reuse), thread_id, visibility, retry_policy, quota_policy, max_resumes, limit_id, scheduler_state(pending|registered|error), scheduler_hash, last_sync_at, created_at, updated_at`
- **runs**：`run_id, job_id, source, slot_epoch, fire_key, run_key UNIQUE, planned_at, started_at, finished_at, status, thread_id, turn_id, error_code, tokens, duration_ms, prompt_sha256, fingerprint, worker_pid, worker_started_at, log_path, final_path, parent_run_id`
- **attempts**：`(failed_turn_id, client_message_id) PK, run_id, fingerprint, state(attempted|acknowledged|uncertain), created_at`
- **trigger_state**：`job_id PK, due_epoch, last_fired_epoch, next_check_at, last_status, last_reason, last_check_at, wait_started_at, wait_count, last_snapshot_hash, enabled_at`
- **quota_fires**：`(job_id, fire_key) PK, state(claimed|launched|completed|failed_prelaunch|uncertain), run_id, created_at`
- **scheduler_sync_log**、**audit**、**settings**、**system_meta**（schema 版本、引擎信息、协议探测结果）

目录：`%LOCALAPPDATA%\CodexTaskManager\{state.db, logs\, backup\scheduler\, backup\db\, locks\, audit\}`。

---

## 5. 前端（WebView2）设计

### 5.1 桥接协议
- `invoke {v:1,id,method,params}` → `result {id,ok,data|error}`；宿主推送 `event {topic,payload}`。
- 方法（白名单）：`jobs.*`（list/get/save/delete/setEnabled/runNow/cancelRun）、`scheduler.status/reconcile/repair`、`runs.list/get/cancel/retryOnce/openLogFolder`、`logs.subscribe/unsubscribe`（宿主 80–120ms 批处理流式）、`quota.read/latest`、`doctor.run/summary`、`shell.openThread/openExternal`、`desktop.refresh`（二次确认）、`dialog.pickFolder/pickExportPath`、`app.bootstrap/info`。
- 事件：`job.updated`、`run.status`、`run.log`、`quota.updated`、`scheduler.sync`、`toast`、`theme.changed`。
- 启动 `app.bootstrap` 拉全量状态；刷新/崩溃重载后幂等恢复；所有入参宿主校验；前端无文件/进程/注册表权限。

### 5.2 页面与视觉
- 布局：左侧导航（任务 / 运行记录 / 额度 / 诊断 / 设置）+ 顶部状态（计划任务同步、桌面端/引擎/登录状态、主题切换）；Fluent 2 风格、圆角层次阴影、150–200ms 动效、暗/亮主题（`prefers-color-scheme` + 宿主 Mica/标题栏）。
- **任务页**：卡片/表格 + 启用开关 + 状态徽标；编辑抽屉分步（基本信息 → 提示词等宽编辑器+导入 → 触发方式：可视化时间规则 / 额度条件表单含当前快照与预计触发 → 安全选项警示 → 可见性与高级）；保存前展示 Windows 任务变更摘要。
- **运行记录**：状态颜色列表 + 详情时间线 + 虚拟化实时日志（过滤/复制/自动滚动开关）+ 最终回复（sanitize Markdown）+ thread 深链 + token/耗时；`uncertain` 醒目禁重试提示；来源标签计划/额度/手动。
- **额度页**：主/次窗口进度环与重置倒计时、多桶切换、`ordinaryUsageAllowed`/credits、历史趋势、等待中的额度任务与预计触发时间、只读刷新。
- **诊断页**：doctor 卡片（引擎、握手、协议契约、stamp 验证、计划任务对账、额度、桌面端协议可用性）+ 一键对账 + 复制脱敏报告。
- **设置**：主题、语言（默认 zh-CN）、引擎路径、保留策略、桌面端刷新策略、启动行为。
- 资源全本地打包；最小窗口约 960×640；PerMonitorV2 DPI；高对比度与键盘导航；CSP `default-src 'self'`；生产禁 DevTools；外链走系统浏览器；权限请求全拒。

---

## 6. 关键流程

1. **创建/修改任务**：校验表单 → 写 `jobs(scheduler_state=pending)` → SchedulerService 原子注册/更新 → 成功置 `registered`，失败 `error` 且在 UI 展示，不影响旧任务或明确禁用。
2. **计划触发**：Task Scheduler 启动 `run --job --source schedule` → 计算 `slot_epoch`，`run_key` 去重 → 锁 → 预检（含额度 gate）→ AppServer 建会话+turns → 流式日志 → 终态 → 记录/深链。
3. **额度触发**：看门狗/Agent → QuotaReader 快照 → 判定器 → 条件满足且未发过 → `quota_fires` 落盘 → 启动 run（`--source quota --fire-key`）→ 正常执行；不满足则更新 `next_check_at`，到点再评估。
4. **额度耗尽续跑**：turn failed 且 `codexErrorInfo=usageLimitExceeded`，若任务配置 `wait_and_resume` → 依据额度窗口等待、重查、attempts 去重与预算上限（默认 3）→ `thread/resume`+`turn/start` 固定续跑提示；不确定立即停。
5. **取消/超时**：发 `turn/interrupt`，等待确认；失败标 `uncertain`，不自动重试。
6. **崩溃恢复**：清理死进程记录/孤儿锁，保留不确定标记阻止发送。
7. **DOCTOR**：只读探测引擎/握手/额度/契约/计划任务/桌面 IPC，输出可复制报告；`quota_degraded` 或协议不兼容时切换 Runner 或阻断对应功能。

---

## 7. 项目结构（建议）

```
CodexTaskManager/
├─ src/CodexTaskManager/                 # WPF + WebView2 宿主
│  ├─ App.xaml, MainWindow.xaml
│  ├─ Bridge/ (WebMessage handlers/校验)
│  └─ wwwroot/ (构建产物)
├─ src/CodexTaskManager.Core/            # 无 UI 依赖
│  ├─ Codex/ (EngineLocator, AppServerClient, Protocol, FallbackExecRunner)
│  ├─ Quota/ (QuotaReader, QuotaEvaluator, QuotaAgent)
│  ├─ Scheduling/ (SchedulerService, TaskXmlBuilder, Reconciler)
│  ├─ Execution/ (RunOrchestrator, LockManager, Retention)
│  ├─ Storage/ (JobStore, Migrations, Repositories)
│  └─ Diagnostics/ (Doctor)
├─ src/CodexTaskManager.Cli/             # run / quota-agent / doctor 入口
├─ web/                                  # React+TS+Vite+Fluent UI
│  ├─ src/pages/{Jobs,Runs,Quota,Doctor,Settings}
│  ├─ src/bridge/ (typed client + mock)
│  └─ tests/ (Vitest + RTL, Playwright)
├─ tests/                                # C# 单测/集成测试
└─ installer/                            # 安装器(WebView2 检测/自包含 exe)
```

---

## 8. 交付里程碑

| 阶段 | 内容 |
|---|---|
| **M1 核心骨架** | EngineLocator、AppServerClient（JSONL/事件/超时）、RunOrchestrator（thread/start、turn/start、name、interrupt、read）、SQLite 账本+锁、CLI `run`、quota 只读读取、原生 stamping 验证 |
| **M2 调度与防污染** | SchedulerService（命名空间/标记/原子更新/对账/备份/遗留迁移）、run_key 去重、崩溃恢复、保留策略、`doctor --scheduler` |
| **M3 前端** | WPF+WebView2 壳、桥接协议、任务/运行/诊断/设置页、实时日志虚拟化、主题与打包、WebView2 运行时检测 |
| **M4 额度触发** | QuotaEvaluator、QuotaAgent/看门狗任务、quota_config UI、schedule_with_quota_gate、quota 账本与通知、额度页 |
| **M5 增强** | `thread/resume` 复用会话、额度耗尽续跑（attempts/预算/限流桶）、DesktopBridge 探测、深链/刷新桌面端、Web 面板可选 |

---

## 9. 测试与验收

**单元/集成（C#）**
- AppServerClient：分帧、通知路由、超时、进程退出、协议缺字段拒绝。
- 状态机：每终态映射、超时 interrupt、崩溃恢复 `uncertain`、去重槽位/`fire_key`、重试边界。
- 额度判定：耗尽→重置→确认触发一次；多桶未指定拒绝；`ordinaryUsageAllowed` false/null；字段缺失；时钟过期；关机补触发宽限；`unknown` 不触发。
- 调度治理：创建/改名/删除不残留；XML 漂移修复；非自有任务不碰；原子更新失败回滚；卸载清理。
- 保留与锁：过期清理、PID 复用保护、孤儿锁回收。

**验收场景**
1. 单次任务 1 分钟后触发 → Task Scheduler 启动 → 日志流式 → `runs` 完整 → 最终回复落盘；重复触发同槽位仅 1 条 run。
2. 新会话自动 `source='vscode'`、`originator='Codex Desktop'`；桌面端刷新后可见并可打开完整内容。
3. 额度任务（如剩余≥90%）当前满足 → 首次评估触发 1 次，`quota_fires` 与 `runs(source=quota)` 各一条；窗口内不再重复；下次重置后再触发。
4. `schedule_with_quota_gate` 额度不足 → 不调模型，进入 `waiting_quota`，重置确认后按同槽位执行一次；超时记 `skipped_quota`。
5. 手动与计划同时到达→两条不同来源记录；运行中再触发被锁拒绝不写 run。
6. 手动改动/删除计划任务、塞入无标记载荷 → 对账报告；只修复/清理带标记任务。
7. 强杀 Runner → 重启后标 `uncertain` 并阻止该 job 自动触发。
8. 界面：暗/亮主题、125%/150% DPI、千行日志不卡顿、危险选项确认流程、无外网请求、CSP 无告警。

---

## 10. 风险与应对

| 风险 | 应对 |
|---|---|
| `app-server` 协议属 experimental，升级可能改字段 | 运行时握手/契约校验（schema 关键字段）、`doctor` 报告、失败回退 `codex exec`+元数据同步并 UI 明示 |
| 桌面端拒绝/延迟刷新新会话 | 深链打开 + 可选“刷新桌面端”显式操作；不写数据库 |
| 旧桌面 IPC 已变更 | 仅运行时探测通过才启用，不可用自动禁用；主链路不依赖 |
| 额度接口结构变化/限流/认证失效 | 防御式解析、`unknown` 降级、退避与 `blocked`、`auth_required` 提示；频率限制 |
| 用户误选危险权限 | 默认 `workspace-write`，`danger-full-access`+`never` 二次警示并写入审计 |
| 记账/任务树污染 | 命名空间+所有权标记+对账+唯一键+锁+保留策略（见 3.8） |
| 登录未保持/关机 | 文档明示“需登录且任务计划程序可运行”；`StartWhenAvailable`+补触发宽限；不承诺关机期间执行 |

---

本方案整合了此前所有决策：App Server 原生会话与可见性、Windows 计划任务治理与防污染、额度读取与额度触发、WebView2 前端。若确认，可先按 **M1→M2→M3→M4** 顺序开始实现，先交付可验证的 CLI 核心与调度，再接入 WebView 界面。
