# Codex 任务管理器验收记录

验收于 2026 年 12 月 30 日在 Windows x64 完成。使用 Codex CLI `0.180.0-alpha.5.1`、Codex 桌面端 `26.1218.14179.0` 及本机 WebView2 Runtime。临时任务使用独立的状态目录和 Windows 任务文件夹。

| 验收项 | 结果 |
| --- | --- |
| Windows 计划冷启动 | 09:21 触发单次计划，耗时 6.7 秒。运行账本、JSONL、实时日志和最终回复均落盘，回复为 `CTM_ACCEPTANCE_OK`。手动复触发同一计划槽位后，返回原运行 ID，账本仍为一条。 |
| 真实额度触发 | 09:28 以主次窗口剩余均至少 1% 为条件触发。共享代理写入一条 `quota_fires` 和一条 `runs(source=quota)`，回复为 `CTM_QUOTA_OK`。同一窗口中后续评估未增加运行记录。 |
| 真实额度前置 | 发布版 WPF Runner 于 09:45 冷启动。额度不足时出现等待状态且账本为空，等待到期后原槽位只产生一条 `skipped_quota`，没有线程或轮次。 |
| 满足额度后接续原槽位 | 可控 App Server 测试先返回不足，再返回满足。代理使用原槽位冷交接一次，重复请求返回 `duplicate`。 |
| Codex 桌面端可见性 | 两条真实会话都出现在桌面端最近会话接口中，能通过桌面端接口读取标题和最终回复。仅对验收会话进行只读核对，持久化来源为 `vscode`、原生 originator 为 `Codex Desktop`。 |
| 任务账本与异常恢复 | 覆盖手动和计划交叉到达、运行中拒绝额外触发、取消、超时中断、缺少轮次回执、确认失败后的显式重试及强杀 Runner 后的 `uncertain`。 |
| Windows COM 治理 | 覆盖注册、改名和整份替换、XML 偏移修复、错过一次性计划、备份、同名外部任务冲突和清理。验收计划已清理，检测到的外部旧任务保持原状。 |
| 用户安装与原生界面 | 自包含发布版在临时安装路径通过 WebView2 检测，并在独立 Win32 桌面中打开。真实桥接写入 SQLite，深浅主题可切换，页面的控制台错误和外网请求均为 0。 |
| 前端验收 | Playwright 4/4。覆盖任务编辑、危险权限确认、2500 行日志虚拟化、日志过滤、Markdown 清理、键盘导航及 125% / 150% 等效缩放。原生 WebView2 还在系统实际 150% 缩放下通过冒烟测试。 |
| 后端验收 | C# 10/10 组通过，包含 Windows COM 实测。覆盖 JSONL 分帧、字段缺失、超长消息、进程退出、RPC 超时、额度重置、过期快照、续跑预算和日志保留。 |

额度跨真实账户窗口重置并恢复运行采用可控快照验证。125% 使用 WebView2 和浏览器的等效缩放验证，未切换系统显示器缩放。桌面使用原生会话接口与深链，旧 follower IPC 在本机未启用。方案中的可选 `codex exec` 会话元数据回写保底和 Web 面板未纳入发布。

## 工作区证据

下列记录生成于目录迁移前，路径相对于本机上层工作区。新构建、发布和验收输出存放在项目仓库的 `artifacts/` 中。

- `artifacts/acceptance/native-evidence.json` 记录两条真实会话、原生标记和额度触发账本。
- `artifacts/acceptance/release-gate/live-gate-evidence.json` 记录发布版等待额度与同槽跳过结果。
- `artifacts/acceptance/published-ui/webview-evidence.json` 记录实际与等效 DPI、页面错误和外网请求统计。
- `artifacts/acceptance/published-ui/webview-jobs.png` 和 `webview-dark.png` 记录发布版 WebView2 界面。
- `artifacts/acceptance/web-tests` 包含日志和额度页的浏览器回归截图。
- `artifacts/acceptance/night-mode-fix-release/webview-evidence.json` 记录 v1.0.1 的深色下拉菜单、并排编辑区和原生 WebView2 验收。该版本的 Playwright 回归测试为 5/5。

## 独立项目目录复验

- 从上层工作区构建 `CodexTaskManager/CodexTaskManager.sln`，并在项目目录完成 C# 10/10 和 Playwright 5/5 回归。
- Windows 进程退出后，独占文件锁可能尚未释放。崩溃恢复测试在有限时间内重查恢复结果，仍要求运行进入 `uncertain`。
- 通过项目发布脚本生成自包含程序，并在隔离 Win32 桌面验证原生 WebView2。证据位于项目的 `artifacts/acceptance/repository-layout/webview-evidence.json`。

协议字段以本机 App Server 导出的 JSON Schema 为准。官方文档说明了 [Codex App Server](https://learn.chatgpt.com/docs/app-server) 和 [WebView2 的本地虚拟主机映射](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2?view=webview2-winrt-1.0.4022.49)。
