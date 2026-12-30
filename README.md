# Codex 任务管理器

用于 Windows 的本机桌面应用。可在 WPF 界面中配置工作目录、提示词、模型、权限及触发条件。Windows 任务计划程序在当前用户的登录会话中启动 Runner，关闭管理器窗口后仍可执行。任务和运行记录保存在 `%LOCALAPPDATA%\CodexTaskManager`。

## 使用

1. 下载并解压 [Windows 发布包](https://github.com/3128194922/CodexTaskManager/releases)，直接打开 `CodexTaskManager.exe`，或运行 `install.ps1` 安装到当前用户目录并创建快捷方式。需要 Microsoft Edge WebView2 Runtime。发布包已经包含 .NET 8 运行时。
2. 在「诊断」运行本机检查，确认 Codex CLI、登录和 App Server 协议可用。
3. 在「任务」新建任务，依次填写工作目录、提示词、触发条件和权限。保存前可查看对应的 Windows 任务变更。
4. 在「运行记录」查看实时日志、最终回复和会话链接。额度条件暂未满足的计划可在「额度」查看。

| 触发方式 | 行为 |
| --- | --- |
| 按时间 | 支持单次、每日、每周。补跑按计划槽位去重，受补跑宽限约束。 |
| 按额度 | 共享代理读取主次窗口，可在重置确认后触发，或按剩余额度阈值触发。支持限制桶、按窗口去重和冷却。 |
| 时间 + 额度 | 到点检查额度，可立即执行、进入等待或跳过。等待中的任务沿用原来的计划槽位。 |

要在额度恢复后向现有会话发送新提示词，可选择「按额度」和「窗口重置后」，在「权限与会话」选择「选择未归档会话」，再填写本次要发送的提示词。触发时会检查该会话仍可访问以及最近轮次已经结束。新轮次保留该会话已有上下文，并使用任务配置的权限和工作目录。

运行开始后持续到任务完成或 Codex 报告额度不足。完成时保存回复，额度不足时记录 `quota_exhausted` 并保留会话，下一次额度触发可以向所绑定会话发送任务提示词。触发前的额度等待和 RPC 握手仍各自有边界，用户可从运行记录取消正在执行的轮次。

任务以当前 Windows 用户身份运行，需要该用户保持已登录。App Server 沿用本机 Codex 的既有登录。需要交互的 App Server 请求会记录到运行日志并尝试中断。运行状态为 `uncertain` 时，该任务后续的提交会被阻止，记录会持续保留以便人工核对。

## 项目结构

本目录是独立的 Git 仓库，也是解决方案根目录。可以从 [CodexTaskManager 源码仓库](https://github.com/3128194922/CodexTaskManager) 克隆到任意工作区。

| 路径 | 职责 |
| --- | --- |
| `CodexTaskManager.sln` | WPF 宿主、控制台、核心库和测试的解决方案 |
| `src/CodexTaskManager/` | WPF 和 WebView2 宿主、消息桥及无窗口运行入口 |
| `src/CodexTaskManager.Core/` | App Server 客户端、Windows 调度、额度判定、运行账本和诊断 |
| `src/CodexTaskManager.Cli/` | 控制台命令入口 |
| `web/` | React、TypeScript、Fluent UI 和 Playwright 界面测试 |
| `tests/` | C# 回归、Windows 计划任务与原生 WebView2 验证 |
| `scripts/` | 自包含构建、安装和任务计划卸载 |
| `docs/` | [验收记录](docs/acceptance.md) |

前端通过 WebView2 消息桥调用宿主，宿主与控制台入口共用核心库。计划触发由 Windows 任务计划程序启动。额度触发和额度前置等待由共享代理处理，运行通过 Codex App Server 创建会话。

## 构建和测试

需要 Windows、支持 .NET 8 的 .NET SDK、Node.js 20.19+ 或 22.12+，以及 npm。浏览器回归测试使用本机 Google Chrome。原生测试额外需要 Python 和 pywin32。

以下命令在项目仓库根目录内运行。从上层工作区进入项目时，先执行 `Set-Location .\CodexTaskManager`。

```powershell
Push-Location web
npm ci
npm run build
npm test
Pop-Location

dotnet build CodexTaskManager.sln
dotnet run --project tests/CodexTaskManager.Tests --no-build -- --scheduler

python tests/native_webview.py --exe src/CodexTaskManager/bin/Debug/net8.0-windows/CodexTaskManager.exe --cli src/CodexTaskManager.Cli/bin/Debug/net8.0/CodexTaskManager.Cli.exe --output artifacts/acceptance/native-ui
```

```powershell
pwsh -File scripts/publish.ps1
```

发布输出默认为项目目录下的 `artifacts/release/CodexTaskManager-win-x64` 及同名 ZIP。从上层工作区运行发布脚本时，可用 `pwsh -File .\CodexTaskManager\scripts\publish.ps1`，输出目录相同。也可以传入 `-Architecture win-arm64`。WebView2 运行时由 Windows 上的 Microsoft Edge WebView2 安装器提供。包中含桌面应用、无窗口执行入口和 `cli\CodexTaskManager.Cli.exe` 控制台程序。

## CLI

从发布目录运行以下命令。开发时可用 `dotnet run --project src/CodexTaskManager.Cli -- <命令>`。

```powershell
.\cli\CodexTaskManager.Cli.exe doctor --json
.\cli\CodexTaskManager.Cli.exe doctor --scheduler
.\cli\CodexTaskManager.Cli.exe jobs list
.\cli\CodexTaskManager.Cli.exe jobs save --file C:\Jobs\example.json
.\cli\CodexTaskManager.Cli.exe run --job <uuid>
.\cli\CodexTaskManager.Cli.exe runs list
.\cli\CodexTaskManager.Cli.exe runs cancel --run <uuid>
.\cli\CodexTaskManager.Cli.exe quota-agent --once
.\cli\CodexTaskManager.Cli.exe scheduler reconcile
```

`--state-dir <绝对目录>` 可用于隔离测试，会同时使用独立的 SQLite、锁、日志及 Windows 任务文件夹。一次性或重复计划按 Windows 本地时间配置。额度快照按至少一分钟的间隔读取，诊断页可以看到适用性和认证状态。

## 实现边界

- Windows COM 使用 XML 预验证、旧 XML 备份和原位整份注册。回读校验失败会尝试恢复原 XML。任务名和标记共同决定归属。卸载脚本仅清理本应用自己的任务计划，历史记录仍可查阅。诊断会列出旧任务名称，迁移旧作业需要人工确认。
- 手动和计划请求在其中一个刚启动时相遇，可按来源各执行一次。轮次执行期间的新请求会被拒绝，不新增运行记录。
- App Server 使用显式方法白名单。会话由原生线程和轮次接口创建。协议不兼容时阻断对应功能，桌面会话通过原生标记和深链访问。诊断探测 IPC 管道并报告状态。
- 最终回复支持 Markdown。外链由 Windows 默认浏览器打开。WebView2 生产资源从 `https://app.local` 本地映射。配套样式允许 Fluent 的运行时样式与日志的定位样式。
- 自包含发布包采用便携解压方式。启动和看门狗任务使用解压位置的绝对路径，目录移动后请从新位置运行一次对账。

[验收记录](docs/acceptance.md)

本项目采用 [MIT 许可证](LICENSE)。
