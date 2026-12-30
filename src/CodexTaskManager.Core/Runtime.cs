using System.Diagnostics;
using System.Text.Json;

namespace CodexTaskManager.Core;

public sealed record Diagnostic(string Name, string Status, string Detail);
public sealed record DoctorReport(long Time, Diagnostic[] Checks, SchedulerReport? Scheduler);

public sealed class Runtime
{
    public Store Store { get; }
    public Scheduler Scheduler { get; }
    public Launcher Launcher { get; }
    public QuotaReader Quota { get; }
    public Runner Runner { get; }
    private readonly Func<string>? locate;

    public Runtime(string? stateDir = null, string? executable = null, Func<string>? locate = null)
    {
        this.locate = locate;
        Store = new(new(stateDir));
        Launcher = new(Store.Paths, executable ?? InstalledHost());
        Scheduler = new(Store, Launcher);
        Quota = new(Store, locate);
        Runner = new(Store, Quota, locate, WakeQuota);
    }

    private static string InstalledHost()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("程序路径未知。");
        var directory = new FileInfo(exe).Directory!;
        if (!directory.Name.Equals("cli", StringComparison.OrdinalIgnoreCase) || directory.Parent is null
            || !Path.GetFileName(exe).Equals("CodexTaskManager.Cli.exe", StringComparison.OrdinalIgnoreCase))
            return exe;
        var desktop = Path.Combine(directory.Parent.FullName, "CodexTaskManager.exe");
        return System.IO.File.Exists(desktop) ? desktop : exe;
    }

    public async Task<JobRow> SaveAsync(Job value, bool confirmDanger, CancellationToken ct)
    {
        var job = value.Validate(confirmDanger);
        using var edit = await Store.Paths.LockAsync("edit-" + job.Id, ct, 30);
        if (job.TargetThreadId is string target && Store.Job(job.Id)?.Job.TargetThreadId != target)
        {
            var exe = locate?.Invoke() ?? EngineLocator.Locate(Store.Settings().EnginePath);
            await using var server = await AppServer.OpenAsync(exe, true, ct);
            if (await ThreadCatalog.FindAsync(server, target, ct) is null)
                throw new ArgumentException("目标会话已归档、已删除或当前账号无法访问。");
        }
        await WithEditableJobAsync(job.Id, ct, () =>
        {
            Store.SaveJob(job);
            if (job.Sandbox == "danger-full-access" && job.ApprovalPolicy == "never")
                Store.Audit("permissions", $"{job.Id} danger-full-access / never");
            return Task.CompletedTask;
        });
        var report = await Scheduler.ReconcileAsync(true, ct, job.Id);
        if (!report.Available)
            Store.SchedulerState(job.Id, "error", Store.Job(job.Id)?.SchedulerHash, report.Items.LastOrDefault()?.Detail);
        if (job.UsesQuota) WakeQuota();
        return Store.Job(job.Id)!;
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        id = Wire.Id(id);
        using var edit = await Store.Paths.LockAsync("edit-" + id, ct, 30);
        await WithEditableJobAsync(id, ct, async () =>
        {
            await Scheduler.DeleteAsync(id, ct);
            Store.DeleteJob(id);
        });
        await Scheduler.ReconcileAsync(true, ct);
    }

    private async Task WithEditableJobAsync(string id, CancellationToken ct, Func<Task> change)
    {
        if (Store.ActiveRun(id) is string active) Store.Cancel(active);
        using var lease = await Store.Paths.LockAsync("job-" + id, ct, 25);
        Store.RecoverJob(id);
        await change();
    }

    public void WakeQuota()
    {
        Store.Paths.WakeAgent();
        // IgnoreNew plus the state-directory lease handles races with the watchdog and other GUI actions.
        try { Launcher.Start("quota-agent"); }
        catch (System.ComponentModel.Win32Exception error) { Store.Audit("agent", $"spawn_failed {error.NativeErrorCode}"); }
    }

    public string StartManual(string id, string? parent = null)
    {
        var job = Store.Job(id)?.Job ?? throw new ArgumentException("任务不存在。");
        if (parent is not null)
        {
            var run = Store.Run(parent);
            if (run?.JobId != job.Id || !run.CanRetry || Store.HasUncertain(job.Id))
                throw new InvalidOperationException("当前状态无法重试。");
        }
        var requestId = Wire.Id();
        string[] args = ["run", "--job", job.Id, "--source", "manual", "--request-id", requestId,
            .. (parent is null ? [] : new[] { "--parent-run", parent })];
        Launcher.Start(args);
        return requestId;
    }

    public async Task<ModelInfo[]> ModelsAsync(CancellationToken ct)
    {
        var exe = locate?.Invoke() ?? EngineLocator.Locate(Store.Settings().EnginePath);
        await using var server = await AppServer.OpenAsync(exe, true, ct);
        return ModelCatalog.Parse(await server.CallAsync("model/list", new { }, ct));
    }

    public async Task<ThreadPage> ThreadsAsync(string? cursor, string? search, CancellationToken ct)
    {
        var exe = locate?.Invoke() ?? EngineLocator.Locate(Store.Settings().EnginePath);
        await using var server = await AppServer.OpenAsync(exe, true, ct);
        return await ThreadCatalog.ListAsync(server, cursor, search, ct);
    }

    public async Task<DoctorReport> DoctorAsync(bool schedulerOnly, CancellationToken ct)
    {
        var checks = new List<Diagnostic>();
        var scheduler = await Scheduler.ReconcileAsync(false, ct);
        checks.Add(new("scheduler", scheduler.Available && scheduler.Items.All(item => item.Status is "registered" or "unmanaged")
            ? "ok" : "review", $"{scheduler.Folder} · {scheduler.Items.Length} 项"));
        if (!schedulerOnly)
        {
            string? path = null;
            var stamp = new Diagnostic("stamp", "configured", "等待首次完成的任务核对桌面端标记");
            try
            {
                path = EngineLocator.Locate(Store.Settings().EnginePath);
                var version = await EngineLocator.InspectAsync(path, ct, "--version");
                if (version.Code != 0) throw new IOException("无法取得 CLI 版本。");
                checks.Add(new("engine", "ok", version.Output));
                var desktopVersion = EngineLocator.DesktopVersion();
                if (desktopVersion is not null) checks.Add(new("desktop", "ok", desktopVersion));
                var login = await EngineLocator.InspectAsync(path, ct, "login", "status");
                checks.Add(new("login", login.Code == 0 ? "ok" : "review", login.Code == 0 ? "CLI 登录状态可用" : "请在 Codex 内确认登录"));
                await Contract.EnsureAsync(Store, path, ct);
                checks.Add(new("contract", "ok", "本机 schema 字段通过校验"));
                await using var hello = await AppServer.OpenAsync(path, true, ct);
                checks.Add(new("handshake", "ok", "初始化完成"));
                var lastThread = Store.Runs().FirstOrDefault(run => run.Status == "completed" && run.ThreadId is not null)?.ThreadId;
                if (lastThread is not null)
                {
                    var returned = await hello.CallAsync("thread/read", new { threadId = lastThread, includeTurns = false }, ct);
                    var value = returned.Node("thread");
                    stamp = value.Text("id") == lastThread && value.Text("source") == "vscode"
                        ? new("stamp", "ok", "已回读本工具创建的桌面来源会话")
                        : new("stamp", "review", "本工具的最近会话来源需核对");
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                checks.Add(new(path is null ? "engine" : "protocol", "error", error.GetType().Name + " · " + error.Message));
            }
            var quota = await Quota.ReadAsync(ct);
            checks.Add(new("quota", quota.Status == "ok" ? "ok" : "review", $"{quota.Status} · {quota.Buckets.Count} 个额度桶"));
            checks.Add(stamp);
            checks.Add(DesktopPipe());
        }
        return new(Wire.Now, checks.ToArray(), scheduler);
    }

    private static Diagnostic DesktopPipe()
    {
        if (OperatingSystem.IsWindows())
            try
            {
                if (Directory.EnumerateFiles(@"\\.\pipe\", "codex-ipc").Any())
                    return new("desktop-ipc", "review", "发现 IPC 管道，当前未验证兼容的 follower 协议");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new("desktop-ipc", "unavailable", "当前使用原生 App Server 和会话深链");
    }
}

public static class CommandLine
{
    private static readonly HashSet<string> BooleanOptions = ["--json", "--once", "--scheduler", "--confirm-danger", "--late"];
    private static readonly Dictionary<string, string[]> Options = new()
    {
        ["run"] = ["--job", "--source", "--request-id", "--fire-key", "--revision", "--gate-slot", "--parent-run", "--late"],
        ["quota-agent"] = ["--once"], ["quota"] = [], ["doctor"] = ["--json", "--scheduler"],
        ["scheduler"] = [], ["jobs"] = ["--file", "--job", "--confirm-danger"],
        ["runs"] = ["--job", "--run"], ["settings"] = ["--file"]
    };

    public static async Task<int> ExecuteAsync(string[] args, CancellationToken ct, Func<string?, Runtime>? createRuntime = null)
    {
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("""
                    Codex Task Manager
                      run --job <uuid> [--source manual|schedule|quota]
                      jobs list|save --file <json>|delete --job <uuid>
                      runs list [--job <uuid>]|get --run <uuid>|cancel --run <uuid>
                      scheduler status|reconcile|uninstall
                      quota
                      quota-agent [--once]
                      doctor [--json] [--scheduler]
                      settings get|save --file <json>
                      所有命令均支持 --state-dir <绝对目录>
                    """);
                return 0;
            }
            var command = args[0];
            if (!Options.TryGetValue(command, out var allowed)) throw new ArgumentException("未知命令。");
            var hasVerb = command is "jobs" or "runs" or "scheduler" or "settings";
            var verb = hasVerb && args.Length > 1 ? args[1] : "";
            var values = new Dictionary<string, string>();
            for (var i = hasVerb ? 2 : 1; i < args.Length; i++)
            {
                var option = args[i];
                if (option != "--state-dir" && !allowed.Contains(option)) throw new ArgumentException($"未知参数 {option}");
                if (BooleanOptions.Contains(option)) values.Add(option, "true");
                else
                {
                    if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"缺少参数值 {option}");
                    values.Add(option, args[i]);
                }
            }
            string? Get(string key) => values.GetValueOrDefault(key);
            string Need(string key) => Get(key) ?? throw new ArgumentException($"缺少参数 {key}");
            var runtime = createRuntime is null ? new Runtime(Get("--state-dir")) : createRuntime(Get("--state-dir"));
            var store = runtime.Store;
            object? output;
            var code = 0;
            switch (command)
            {
                case "doctor":
                    output = await runtime.DoctorAsync(values.ContainsKey("--scheduler"), ct);
                    break;
                case "quota":
                    output = await runtime.Quota.ReadAsync(ct, true);
                    break;
                case "quota-agent":
                    await new Agent(store, runtime.Quota, runtime.Launcher).RunAsync(values.ContainsKey("--once"), ct);
                    return 0;
                case "run":
                    var run = await runtime.Runner.RunAsync(new(Need("--job"), Get("--source") ?? "manual",
                        Get("--request-id"), Get("--fire-key"), Get("--revision"),
                        Get("--gate-slot") is string slot ? long.Parse(slot, System.Globalization.CultureInfo.InvariantCulture) : null,
                        Get("--parent-run"), values.ContainsKey("--late")), ct);
                    output = run;
                    code = run.Status is "failed" or "uncertain" or "blocked" ? 2 : 0;
                    break;
                case "jobs" when verb == "list": output = store.Jobs(); break;
                case "jobs" when verb == "save":
                    output = await runtime.SaveAsync(Wire.Decode<Job>(await System.IO.File.ReadAllTextAsync(Need("--file"), ct)),
                        values.ContainsKey("--confirm-danger"), ct);
                    break;
                case "jobs" when verb == "delete":
                    await runtime.DeleteAsync(Need("--job"), ct);
                    output = new { deleted = true };
                    break;
                case "runs" when verb == "list": output = store.Runs(jobId: Get("--job")); break;
                case "runs" when verb == "get": output = store.Run(Need("--run")); break;
                case "runs" when verb == "cancel": output = new { cancelled = store.Cancel(Need("--run")) }; break;
                case "scheduler" when verb == "recover":
                    store.Recover(); output = new { recovered = true }; break;
                case "scheduler" when verb is "status" or "reconcile" or "uninstall":
                    if (verb == "reconcile") { store.Recover(); store.Retain(); }
                    var report = await runtime.Scheduler.ReconcileAsync(verb != "status", ct, uninstall: verb == "uninstall");
                    code = report.Available && report.Items.All(item => item.Status is not ("error" or "busy")) ? 0 : 2;
                    output = report;
                    break;
                case "settings" when verb == "get": output = store.Settings(); break;
                case "settings" when verb == "save":
                    store.SaveSettings(Wire.Decode<Settings>(await System.IO.File.ReadAllTextAsync(Need("--file"), ct)));
                    output = store.Settings();
                    break;
                default: throw new ArgumentException("未知子命令。");
            }
            Console.WriteLine(Wire.Encode(output));
            return code;
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception error)
        {
            Console.Error.WriteLine(Wire.Encode(new { error = error.Message, type = error.GetType().Name }));
            return 1;
        }
    }
}
