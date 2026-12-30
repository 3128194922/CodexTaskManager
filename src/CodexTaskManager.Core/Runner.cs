using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodexTaskManager.Core;

public sealed record RunRequest(string JobId, string Source = "manual", string? RequestId = null,
    string? FireKey = null, string? Revision = null, long? GateSlot = null, string? ParentRunId = null, bool Late = false);
public sealed record RunOutcome(string Status, string? Id = null, string? ThreadId = null);

public sealed class RunLog : IDisposable
{
    public static readonly string[] Files = ["log", "log.1", "jsonl", "jsonl.1", "md"];
    private readonly StatePaths paths;
    private readonly string id;
    private readonly StreamingFile human;
    private readonly StreamingFile events;

    public RunLog(StatePaths paths, string id)
    {
        this.paths = paths;
        this.id = id;
        human = new(paths, id, "log", 2_000_000);
        events = new(paths, id, "jsonl", 8_000_000);
    }

    public void Info(string text) => human.Append($"{DateTimeOffset.Now:HH:mm:ss} {text.TrimEnd()}\n");
    public void Delta(string text) => human.Append(text);
    public void Event(JsonElement value) => events.Append(value.GetRawText() + "\n");
    public void Final(string text)
    {
        var file = paths.Log(id, "md");
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(text);
    }
    public void Dispose() { human.Dispose(); events.Dispose(); }

    private sealed class StreamingFile(StatePaths paths, string id, string kind, long size) : IDisposable
    {
        private FileStream? stream;
        private int rotation;
        public void Append(string value)
        {
            if (value.Length == 0) return;
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > size) return;
            if (stream is not null && stream.Length + bytes.Length > size)
            {
                stream.Dispose();
                stream = null;
                var path = paths.Log(id, kind);
                System.IO.File.Move(path, paths.Log(id, kind + ".1"), true);
            }
            stream ??= new FileStream(paths.Log(id, kind), rotation++ == 0 ? FileMode.CreateNew : FileMode.Create,
                FileAccess.Write, FileShare.Read | FileShare.Delete);
            stream.Write(bytes);
            stream.Flush();
        }
        public void Dispose() => stream?.Dispose();
    }
}

public sealed class Runner(Store store, QuotaReader quota, Func<string>? locate = null, Action? wakeAgent = null)
{
    public static string ScheduleKey(string id, long slot) => $"{id}:scheduled:{slot}";
    public static string GateKey(long slot) => $"gate:{slot}";

    public async Task<RunOutcome> RunAsync(RunRequest request, CancellationToken shutdown)
    {
        var jobId = Wire.Id(request.JobId);
        if (request.Source is not ("manual" or "schedule" or "quota")) throw new ArgumentException("运行来源无效。");
        var replay = request.GateSlot is not null;
        if (replay && (request.Source != "schedule" || request.FireKey != GateKey(request.GateSlot!.Value)))
            throw new ArgumentException("额度前置槽位无效。");
        var fireKey = request.FireKey;
        if (fireKey is { Length: > 512 } || (fireKey is not null && request.Source == "manual")
            || (!replay && request.Source == "schedule" && fireKey is not null)
            || (request.Source == "quota" && string.IsNullOrEmpty(fireKey)))
            throw new ArgumentException("额度触发键无效。");
        var arrivedAt = Wire.Now;
        using var lease = replay || request.Source == "quota"
            ? await AcquireQuotaHandoffAsync(jobId, shutdown)
            : await AcquireDirectAsync(jobId, request.Source, shutdown);
        if (lease is null)
        {
            store.Audit("dedup", $"{jobId} {request.Source} busy");
            if (fireKey is not null) store.MarkFire(jobId, fireKey, "failed_prelaunch");
            return new("busy");
        }

        store.RecoverJob(jobId);
        var row = store.Job(jobId);
        if (row is null || (request.Source != "manual" && !row.Job.Enabled))
        {
            if (fireKey is not null) store.MarkFire(jobId, fireKey, "failed_prelaunch");
            return new("inactive");
        }
        var job = row.Job;
        var now = Wire.Now;
        long? slot = null;
        if (request.Source == "schedule")
        {
            if (!job.Scheduled || request.Revision != job.Revision || row.SchedulerState is "pending" or "error")
                return new("inactive");
            slot = request.GateSlot ?? job.Schedule.Latest(arrivedAt, TimeZoneInfo.Local);
            if (slot is null || slot > now) return new("inactive");
        }
        var key = request.Source switch
        {
            "schedule" => ScheduleKey(jobId, slot!.Value),
            "quota" => $"{jobId}:quota:{fireKey}",
            _ => $"{jobId}:manual:{(request.RequestId is null ? Wire.Id() : Wire.Id(request.RequestId))}"
        };
        var existing = store.FindRun(key);
        if (existing is not null || store.WasRetained(key))
        {
            store.Audit("dedup", key);
            return new("duplicate", existing?.Id);
        }
        if (fireKey is not null && store.FireState(jobId, fireKey) is not ("claimed" or "launched"))
            return new("inactive");
        if (request.Source == "quota" && job.TriggerMode != "quota")
        {
            store.MarkFire(jobId, fireKey!, "failed_prelaunch");
            return new("inactive");
        }

        var id = Wire.Id();
        var late = request.Late || (slot is not null && now > slot + 60);
        if (request.ParentRunId is not null)
        {
            var parent = store.Run(request.ParentRunId);
            if (request.Source != "manual" || parent?.JobId != jobId || parent.Status is not ("failed" or "interrupted"))
                throw new InvalidOperationException("仅可重试同一任务中确认失败或中断的运行。");
        }

        RunOutcome TerminalBeforeStart(string status, string reason)
        {
            if (!store.InsertRun(job, id, request.Source, slot, fireKey, key, status, late, request.ParentRunId, reason))
                return new("duplicate");
            if (fireKey is not null) store.MarkFire(jobId, fireKey, "completed", id);
            if (slot is long epoch) store.RemoveGate(jobId, epoch);
            return new(status, id);
        }

        if (store.HasUncertain(jobId)) return TerminalBeforeStart("blocked", "previous_run_uncertain");
        if (!replay && slot is long scheduled && now > scheduled + job.Schedule.CatchUpSec)
            return TerminalBeforeStart("skipped_missed", "schedule_catch_up_expired");
        if (slot is long gateSlot && job.TriggerMode == "schedule_with_quota_gate")
        {
            var gate = store.Gates().FirstOrDefault(item => item.JobId == jobId && item.SlotEpoch == gateSlot);
            var deadline = gate?.Deadline ?? gateSlot + job.Quota.MaxWaitSec;
            if (replay && (gate is null || gate.Revision != job.Revision))
            {
                store.MarkFire(jobId, fireKey!, "failed_prelaunch");
                return new("inactive");
            }
            if (now >= deadline) return TerminalBeforeStart("skipped_quota", "gate_wait_expired");
            var decision = QuotaEvaluator.Evaluate(await quota.ReadAsync(shutdown), job.Quota, Wire.Now);
            if (Wire.Now >= deadline) return TerminalBeforeStart("skipped_quota", "gate_wait_expired");
            if (!decision.Ready)
            {
                var wait = decision.Status is "unknown" or "stale" or "auth_required"
                    ? job.Quota.OnQuotaUnknown == "wait" : job.Quota.OnInsufficient == "wait";
                if (!wait) return TerminalBeforeStart("skipped_quota", decision.Status);
                var added = store.AddGate(new(jobId, gateSlot, deadline, job.Revision));
                store.Audit("gate", $"{key} waiting_quota {decision.Status}");
                if (fireKey is not null) store.MarkFire(jobId, fireKey, "failed_prelaunch");
                if (added && wakeAgent is not null) wakeAgent();
                else store.Paths.WakeAgent();
                return new("waiting_quota");
            }
        }
        if (request.Source == "quota")
        {
            var latest = await quota.ReadAsync(shutdown);
            var decision = QuotaEvaluator.Evaluate(latest, job.Quota, Wire.Now);
            var trigger = store.Trigger(jobId);
            if (!decision.Ready || QuotaEvaluator.FireKey(job.Quota, decision, trigger.DueEpoch, Wire.Now) != fireKey)
            {
                store.MarkFire(jobId, fireKey!, "failed_prelaunch");
                return new("waiting_quota");
            }
        }

        if (!store.InsertRun(job, id, request.Source, slot, fireKey, key, "starting", late, request.ParentRunId))
        {
            store.Audit("dedup", key);
            return new("duplicate");
        }
        if (slot is long completedSlot) store.RemoveGate(jobId, completedSlot);
        if (fireKey is not null) store.MarkFire(jobId, fireKey, "launched", id);
        return await ExecuteAsync(row, request, id, shutdown);
    }

    private async Task<FileStream?> AcquireQuotaHandoffAsync(string jobId, CancellationToken ct)
    {
        try { return await store.Paths.LockAsync("job-" + jobId, ct, 5); }
        catch (TimeoutException) { return null; }
    }

    private async Task<FileStream?> AcquireDirectAsync(string jobId, string source, CancellationToken ct)
    {
        var jobLock = "job-" + jobId;
        var lease = store.Paths.TryLock(jobLock);
        if (lease is not null) return lease;

        // One request from the other source may queue while the first worker is still starting.
        // Once a turn is running, subsequent direct requests are rejected without a ledger row.
        using var contender = store.Paths.TryLock($"queue-{jobId}-{source}");
        if (contender is null) return null;
        Run? owner = null;
        for (var probe = 0; probe < 5; probe++)
        {
            if (store.ActiveRun(jobId) is string active)
            {
                owner = store.Run(active);
                if (owner is not null) break;
            }
            lease = store.Paths.TryLock(jobLock);
            if (lease is not null) return lease;
            await Task.Delay(40, ct);
        }
        if (owner?.Status != "starting" || owner.Source == source || owner.Source == "quota") return null;
        var timeout = store.Job(jobId)?.Job.TimeoutSec ?? 15;
        try { return await store.Paths.LockAsync(jobLock, ct, timeout + 30); }
        catch (TimeoutException) { return null; }
    }

    private async Task<RunOutcome> ExecuteAsync(JobRow row, RunRequest request, string id, CancellationToken shutdown)
    {
        var job = row.Job;
        var watch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        using var done = new CancellationTokenSource();
        deadline.CancelAfter(TimeSpan.FromSeconds(job.TimeoutSec));
        var monitor = MonitorCancelAsync(id, done.Token, deadline);
        string? thread = null, turn = null, errorCode = null, attempt = null;
        var status = "failed";
        var ambiguous = false;
        var display = new StringBuilder();
        long? tokens = null;
        AppServer? server = null;
        RunLog? log = null;
        try
        {
            log = new(store.Paths, id);
            log.Info($"运行已登记 · {request.Source}");
            var ct = deadline.Token;
            _ = job.Validate(true);
            CheckWritable(job.Cwd);
            var exe = locate?.Invoke() ?? EngineLocator.Locate(store.Settings().EnginePath);
            var auth = await EngineLocator.InspectAsync(exe, ct, "login", "status");
            if (auth.Code != 0) throw new InvalidOperationException("Codex 登录状态不可用。请在 Codex 内确认登录。");
            await Contract.EnsureAsync(store, exe, ct);
            server = await AppServer.OpenAsync(exe, false, ct);
            log.Info("App Server 已连接");
            var resume = job.ThreadPolicy == "reuse" ? row.ThreadId : null;
            ambiguous = true;
            var created = resume is null ? await server.CallAsync("thread/start", new
            {
                cwd = job.Cwd, model = job.Model, approvalPolicy = job.ApprovalPolicy,
                sandbox = job.Sandbox, ephemeral = false
            }, ct) : await server.CallAsync("thread/resume", new
            {
                threadId = resume, cwd = job.Cwd, model = job.Model, approvalPolicy = job.ApprovalPolicy, sandbox = job.Sandbox
            }, ct);
            thread = ReadId(created.Node("thread"), "id");
            store.Progress(id, "starting", thread, null);
            ambiguous = false;
            if (resume is null)
            {
                try
                {
                    await server.CallAsync("thread/name/set", new { threadId = thread,
                        name = $"{job.Name} · {DateTimeOffset.Now:yyyy-MM-dd HH:mm}" }, ct, 10);
                }
                catch (RpcError error) { log.Info(error.Message); }
            }
            if (job.ThreadPolicy == "reuse") store.SetThread(job.Id, thread);

            var input = job.Prompt;
            var messageId = id;
            for (var count = 0; ; count++)
            {
                ct.ThrowIfCancellationRequested();
                turn = null;
                display.Clear();
                ambiguous = true;
                var started = await server.CallAsync("turn/start", new
                {
                    threadId = thread, clientUserMessageId = messageId, effort = job.Effort,
                    input = new[] { new { type = "text", text = input, text_elements = Array.Empty<object>() } }
                }, ct, 30);
                turn = ReadId(started.Node("turn"), "id");
                store.Progress(id, "running", thread, turn);
                if (attempt is not null) { store.AttemptState(attempt, "acknowledged"); attempt = null; }
                log.Info($"轮次 {turn} 已开始");
                var end = await ObserveAsync(server, thread, turn, log, display,
                    value => tokens = value, ct);
                if (end.Status == "approval")
                {
                    status = await InterruptAsync(server, thread, turn, log, display) switch
                    {
                        "cancelled" => "blocked", var confirmed => confirmed
                    };
                    errorCode = "server_request_requires_user";
                    ambiguous = status == "uncertain";
                    break;
                }
                ambiguous = false;
                status = end.Status;
                errorCode = end.Reason;
                if (end.Reason != "usageLimitExceeded" || job.QuotaPolicy != "wait_and_resume" || count >= job.MaxResumes) break;

                store.Progress(id, "waiting_quota", thread, turn);
                log.Info("额度已耗尽，等待下一次确认");
                if (!await WaitForQuotaAsync(job.Quota, ct)) break;
                messageId = Wire.Id();
                if (!store.RecordAttempt(id, turn, messageId, Wire.Hash(job.Prompt + "\n" + thread + "\n" + turn)))
                {
                    status = "uncertain";
                    errorCode = "duplicate_resume_attempt";
                    break;
                }
                attempt = messageId;
                ambiguous = true;
                await server.CallAsync("thread/resume", new { threadId = thread, cwd = job.Cwd, model = job.Model,
                    approvalPolicy = job.ApprovalPolicy, sandbox = job.Sandbox }, ct);
                input = "请继续完成当前会话中尚未完成的原任务。从已有进度继续，避免重复已经完成的操作。";
            }

            if (status is "completed" or "failed" or "cancelled" or "blocked")
            {
                var persisted = await server.CallAsync("thread/read", new { threadId = thread, includeTurns = false },
                    CancellationToken.None, 10);
                if (ReadId(persisted.Node("thread"), "id") != thread)
                    throw new InvalidDataException("会话持久化回读不一致。");
            }
            if (status == "completed") log.Final(display.ToString());
        }
        catch (OperationCanceledException)
        {
            errorCode = store.IsCancelled(id) ? "requested_cancel" : "timeout_or_shutdown";
            status = ambiguous
                ? (server is not null && thread is not null && turn is not null && attempt is null
                    ? await InterruptAsync(server, thread, turn, log!, display) : "uncertain")
                : "cancelled";
            if (status == "completed") log?.Final(display.ToString());
        }
        catch (RpcError rpc)
        {
            errorCode = $"rpc_{rpc.Code}";
            status = turn is not null && (ambiguous || status == "completed") ? "uncertain" : "failed";
            log?.Info(rpc.Message);
        }
        catch (Exception error)
        {
            errorCode = error is TimeoutException ? "engine_timeout" : error.GetType().Name;
            status = ambiguous || status == "completed" ? "uncertain" : "failed";
            try { log?.Info(error.Message); } catch (IOException) { }
        }
        finally
        {
            await done.CancelAsync();
            try { await monitor; } catch (OperationCanceledException) { }
            catch (Microsoft.Data.Sqlite.SqliteException) { }
            if (server is not null)
                try { await server.DisposeAsync(); } catch (IOException) { }
            if (attempt is not null) store.AttemptState(attempt, ambiguous ? "uncertain" : "acknowledged");
            store.Finish(id, status, errorCode, tokens, watch.ElapsedMilliseconds);
            if (request.FireKey is not null)
                store.MarkFire(job.Id, request.FireKey, status == "uncertain" ? "uncertain" : "completed", id);
            try { log?.Info($"\n终态 {status}{(errorCode is null ? "" : $" · {errorCode}")}"); }
            catch (IOException) { }
            finally { log?.Dispose(); }
        }
        if (status == "completed" && thread is not null && request.Source == "manual"
            && job.Visibility == "open_on_manual_completion")
        {
            try { using var link = Process.Start(new ProcessStartInfo("codex://threads/" + thread) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { store.Audit("desktop", $"open_link_failed {id}"); }
        }
        return new(status, id, thread);
    }

    private async Task MonitorCancelAsync(string id, CancellationToken done, CancellationTokenSource target)
    {
        while (!done.IsCancellationRequested)
        {
            if (store.IsCancelled(id)) { await target.CancelAsync(); return; }
            await Task.Delay(350, done);
        }
    }

    private static void CheckWritable(string directory)
    {
        var probe = Path.Combine(directory, ".ctm-write-" + Wire.Id());
        using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private async Task<bool> WaitForQuotaAsync(QuotaConfig config, CancellationToken ct)
    {
        var end = Wire.Now + config.MaxWaitSec;
        while (Wire.Now < end)
        {
            var decision = QuotaEvaluator.Evaluate(await quota.ReadAsync(ct), config, Wire.Now, threshold: false);
            if (decision.Ready) return true;
            if (decision.Status == "auth_required" || (decision.Status is "unknown" or "stale" && config.OnQuotaUnknown == "skip"))
                return false;
            var pause = Math.Min(end, decision.Next(Wire.Now)) - Wire.Now;
            if (pause > 0) await Task.Delay(TimeSpan.FromSeconds(pause), ct);
        }
        return false;
    }

    private sealed record TurnEnd(string Status, string? Reason = null);
    private static async Task<TurnEnd> ObserveAsync(AppServer server, string thread, string turn, RunLog log,
        StringBuilder display, Action<long> tokenUsage, CancellationToken ct, bool interrupting = false)
    {
        var fallback = new StringBuilder();
        while (await server.Events.WaitToReadAsync(ct))
        {
            while (server.Events.TryRead(out var envelope))
            {
                ct.ThrowIfCancellationRequested();
                var method = envelope.Text("method");
                var body = envelope.Node("params");
                if (envelope.Has("id", out _))
                {
                    log.Info($"收到需要交互的 App Server 请求 · {method}");
                    if (!interrupting) return new("approval");
                    continue;
                }
                if (body.Text("threadId") != thread) continue;
                log.Event(envelope);
                if (body.Text("turnId") == turn)
                {
                    if (method == "item/agentMessage/delta" && body.Text("delta") is string delta)
                    {
                        log.Delta(delta);
                        AppendBounded(fallback, delta);
                    }
                    var item = body.Node("item");
                    if (method == "item/completed" && item.Text("type") == "agentMessage" && item.Text("text") is string message)
                    {
                        if (display.Length > 0) AppendBounded(display, "\n\n");
                        AppendBounded(display, message);
                    }
                    if (method == "item/started" && item.Text("type") is string itemType && itemType != "agentMessage")
                        log.Info($"活动 · {itemType}");
                    var total = body.Node("tokenUsage").Node("total").Node("totalTokens");
                    if (method == "thread/tokenUsage/updated" && total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var used))
                        tokenUsage(used);
                }
                var completed = body.Node("turn");
                if (method != "turn/completed" || completed.Text("id") != turn) continue;
                if (display.Length == 0) AppendBounded(display, fallback.ToString());
                return completed.Text("status") switch
                {
                    "completed" => new("completed"),
                    "interrupted" => new("cancelled"),
                    "failed" => new("failed", ErrorReason(completed)),
                    _ => new("uncertain", "unknown_turn_status")
                };
            }
        }
        return new("uncertain", "notification_stream_ended");
    }

    private static void AppendBounded(StringBuilder buffer, string value)
    {
        var length = Math.Min(1_000_000 - buffer.Length, value.Length);
        if (length > 0) buffer.Append(value.AsSpan(0, length));
    }

    private static string ErrorReason(JsonElement turn)
    {
        var info = turn.Node("error").Node("codexErrorInfo");
        if ((info.ValueKind == JsonValueKind.String && info.GetString() == "usageLimitExceeded")
            || info.Has("usageLimitExceeded", out _)) return "usageLimitExceeded";
        return "turn_failed";
    }

    private static string ReadId(JsonElement element, string key) => element.Text(key) is string value
        && Guid.TryParseExact(value, "D", out var id) ? id.ToString("D")
            : throw new InvalidDataException($"App Server 标识无效：{key}");

    private static async Task<string> InterruptAsync(AppServer server, string thread, string turn, RunLog log, StringBuilder display)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await server.CallAsync("turn/interrupt", new { threadId = thread, turnId = turn }, deadline.Token, 8);
            var observed = await ObserveAsync(server, thread, turn, log, display, _ => { }, deadline.Token, true);
            return observed.Status;
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException
            or System.Threading.Channels.ChannelClosedException or JsonException or InvalidOperationException)
        {
            return "uncertain";
        }
    }
}
