using System.Diagnostics;
using System.IO;
using System.Text.Json;
using CodexTaskManager.Core;

namespace CodexTaskManager;

internal sealed class HostBridge(Runtime runtime)
{
    public object Snapshot() => new
    {
        jobs = runtime.Store.Jobs(), runs = runtime.Store.Runs(), quota = runtime.Store.LatestQuota(),
        triggers = runtime.Store.Triggers(), gates = runtime.Store.Gates(), settings = runtime.Store.Settings()
    };

    public static string RequiredId(JsonElement value, string name) =>
        Wire.Id(value.Text(name) ?? throw new ArgumentException("缺少记录标识。"));

    public async Task<object?> InvokeAsync(string? method, JsonElement input, CancellationToken ct)
    {
        var store = runtime.Store;
        switch (method)
        {
            case "jobs.list": return store.Jobs();
            case "jobs.get": return store.Job(RequiredId(input, "id"));
            case "jobs.save": return await runtime.SaveAsync(Wire.Decode<Job>(input.Node("job").GetRawText()),
                input.Node("confirmDanger").ValueKind == JsonValueKind.True, ct);
            case "jobs.delete": await runtime.DeleteAsync(RequiredId(input, "id"), ct); return true;
            case "jobs.setEnabled":
                var current = store.Job(RequiredId(input, "id"))?.Job ?? throw new ArgumentException("任务不存在。");
                var enabled = input.Node("enabled").GetBoolean();
                return await runtime.SaveAsync(current with { Enabled = enabled }, true, ct);
            case "jobs.runNow": return runtime.StartManual(RequiredId(input, "id"));
            case "runs.list": return store.Runs();
            case "runs.get":
                var id = RequiredId(input, "id");
                var run = store.Run(id);
                var path = store.Paths.Log(id, "md");
                return new { run, final = run is not null && File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : "" };
            case "runs.cancel": case "jobs.cancelRun": return store.Cancel(RequiredId(input, "id"));
            case "runs.retryOnce":
                var parent = store.Run(RequiredId(input, "id")) ?? throw new ArgumentException("运行记录不存在。");
                return runtime.StartManual(parent.JobId, parent.Id);
            case "runs.openLogFolder":
                if (store.Run(RequiredId(input, "id")) is null) throw new ArgumentException("运行记录不存在。");
                OpenShell(store.Paths.Logs); return true;
            case "shell.openThread":
                var thread = store.Run(RequiredId(input, "id"))?.ThreadId ?? throw new ArgumentException("运行尚无会话。");
                OpenShell("codex://threads/" + Wire.Id(thread)); return true;
            case "shell.openExternal":
                if (!Uri.TryCreate(input.Text("url"), UriKind.Absolute, out var uri)
                    || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0)
                    throw new ArgumentException("链接协议不受支持。");
                OpenShell(uri.AbsoluteUri); return true;
            case "scheduler.status": return await runtime.Scheduler.ReconcileAsync(false, ct);
            case "scheduler.reconcile": case "scheduler.repair":
                return await runtime.Scheduler.ReconcileAsync(true, ct);
            case "models.list": return await runtime.ModelsAsync(ct);
            case "threads.list": return await runtime.ThreadsAsync(input.Text("cursor"), input.Text("search"), ct);
            case "quota.latest": return new { snapshot = store.LatestQuota(), history = store.QuotaHistory() };
            case "quota.read":
                var quota = await runtime.Quota.ReadAsync(ct, true);
                if (store.Jobs().Any(row => row.Job.UsesQuota)) runtime.WakeQuota();
                return new { snapshot = quota, history = store.QuotaHistory() };
            case "doctor.run": case "doctor.summary": return await runtime.DoctorAsync(false, ct);
            case "settings.save":
                store.SaveSettings(Wire.Decode<Settings>(input.Node("settings").GetRawText()));
                if (store.Jobs().Any(row => row.Job.UsesQuota)) runtime.WakeQuota();
                return store.Settings();
            case "app.info": return new { version = "1.0.0", runner = "App Server", stateDirectory = store.Paths.Root };
            default: throw new ArgumentException("未知桥接方法。");
        }
    }

    private static void OpenShell(string target)
    {
        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }
}
