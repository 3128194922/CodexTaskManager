using System.Diagnostics;
using CodexTaskManager.Core;
using Microsoft.Data.Sqlite;

if (args is [("app-server" or "login" or "--version"), ..]) return await FakeServer.RunAsync(args);
var executable = Environment.ProcessPath!;
Runtime Fixture(string? state) => new(state, executable, () => executable);
if (args is [("run" or "quota-agent" or "scheduler"), ..])
    return await CommandLine.ExecuteAsync(args, CancellationToken.None, Fixture);
if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Run this suite on Windows.");

using var suite = new AcceptanceSuite(Fixture, executable);
return await suite.ExecuteAsync(args.Contains("--scheduler"));

internal sealed class AcceptanceSuite(Func<string?, Runtime> fixture, string executable) : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "CTM-tests-" + Wire.Id());
    private readonly List<Runtime> runtimes = [];
    private static readonly CancellationToken Ct = CancellationToken.None;

    public async Task<int> ExecuteAsync(bool scheduler)
    {
        var checks = new List<(string, Func<Task>)>
        {
            ("schedule slots and DST", ScheduleAsync),
            ("quota contract, reset, staleness, catch-up, and cooldown", QuotaAsync),
            ("App Server framing, allowlist, malformed handshake, exit and timeout", ProtocolAsync),
            ("terminal reply, tokens, slot deduplication, and reuse", RunnerAsync),
            ("cancellation, approval, unknown completion, and missing turn acknowledgement", CancelAsync),
            ("usage exhaustion, resume budget, and attempt ledger", ResumeAsync),
            ("job lease, explicit retry, crash recovery, and retention", LedgerAsync),
            ("direct quota agent fire and same-window deduplication", DirectAgentAsync),
            ("quota gate waits then fires same slot, or expires without a model", GateAsync)
        };
        if (scheduler && OperatingSystem.IsWindows())
            checks.Add(("Windows COM registration, drift, replacement, ownership, and uninstall", SchedulerAsync));
        var failures = 0;
        foreach (var (name, check) in checks)
        {
            try { await check(); Console.WriteLine($"PASS {name}"); }
            catch (Exception error) { failures++; Console.Error.WriteLine($"FAIL {name}\n{error}"); }
        }
        Console.WriteLine($"{checks.Count - failures}/{checks.Count} checks passed");
        return failures == 0 ? 0 : 1;
    }

    private Runtime New()
    {
        var instance = fixture(Path.Combine(root, Wire.Id()));
        runtimes.Add(instance);
        return instance;
    }

    private static Job Make(Runtime runtime, string prompt = "OK", string mode = "schedule") => new Job
    {
        Id = Wire.Id(), Name = "CTM test", Cwd = runtime.Store.Paths.Root, Prompt = prompt, TriggerMode = mode,
        ApprovalPolicy = "never", Sandbox = "read-only", TimeoutSec = 25,
        Schedule = new("once", DateTime.Now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm"))
    }.Validate(false);

    private static void Persist(Runtime runtime, Job job)
    {
        runtime.Store.SaveJob(job);
        runtime.Store.SchedulerState(job.Id, "registered");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, got {actual}");
    }

    private static async Task Throws<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task Until(Func<bool> done, int seconds = 15)
    {
        var until = Stopwatch.StartNew();
        while (!done())
        {
            if (until.Elapsed > TimeSpan.FromSeconds(seconds)) throw new TimeoutException("Condition not reached.");
            await Task.Delay(100);
        }
    }

    private static QuotaSnapshot Snapshot(int used, long? now = null, bool? ordinary = true, long? reset = null)
    {
        var time = now ?? Wire.Now;
        var primary = new QuotaWindow(used, reset ?? time + 3600, 300);
        var secondary = new QuotaWindow(used, time + 7200, 10080);
        return new(time, ordinary, new() { ["codex"] = new(primary, secondary, null, false, null, false, "0", false) });
    }

    private static Task ScheduleAsync()
    {
        var schedule = new Schedule("weekly", "2026-01-01T10:30", [1, 4]);
        var now = new DateTimeOffset(2026, 1, 9, 11, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Equal(new DateTimeOffset(2026, 1, 8, 10, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds(), schedule.Latest(now, TimeZoneInfo.Utc));
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var spring = new DateTimeOffset(2026, 3, 8, 16, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Equal(null, new Schedule("once", "2026-03-08T02:30").Latest(spring, zone));
        var fall = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
            new Schedule("once", "2026-11-01T01:30").Latest(fall, zone));
        return Task.CompletedTask;
    }

    private static Task QuotaAsync()
    {
        const long now = 100_000;
        var cfg = new QuotaConfig(RemainingPercent: 50);
        Equal("ready", QuotaEvaluator.Evaluate(Snapshot(50, now), cfg, now).Status);
        Equal("waiting", QuotaEvaluator.Evaluate(Snapshot(51, now), cfg, now).Status);
        Equal("blocked", QuotaEvaluator.Evaluate(Snapshot(0, now, false), cfg, now).Status);
        Equal("unknown", QuotaEvaluator.Evaluate(Snapshot(0, now, null), cfg, now).Status);
        var multiple = Snapshot(0, now);
        multiple.Buckets["other"] = multiple.Buckets["codex"];
        Equal("unknown", QuotaEvaluator.Evaluate(multiple, cfg, now).Status);
        Equal("ready", QuotaEvaluator.Evaluate(multiple, cfg with { LimitId = "other" }, now).Status);
        var broken = Wire.Decode<System.Text.Json.JsonElement>("""{"rateLimits":{"primary":{"usedPercent":3}}}""");
        Equal("unknown", QuotaEvaluator.Evaluate(QuotaEvaluator.Parse(broken, now), cfg, now).Status);
        var clock = QuotaEvaluator.Evaluate(Snapshot(0, now, true, now - 1), cfg, now);
        Equal("stale", clock.Status);
        Equal("clock_error", QuotaEvaluator.Plan(cfg, new Trigger(Wire.Id(), WaitStartedAt: now - 3600), clock, now).Trigger.Status);
        var resetCfg = cfg with { Kind = "on_reset", Window = "primary", DelayAfterResetSec = 15, CatchUpWindowSec = 120 };
        var ready = QuotaEvaluator.Evaluate(Snapshot(0, now, true, now + 60), resetCfg, now);
        var initial = QuotaEvaluator.Plan(resetCfg, new Trigger(Wire.Id()), ready, now);
        Equal(now + 60, initial.Trigger.DueEpoch);
        Equal(null, initial.FireKey);
        var newData = QuotaEvaluator.Evaluate(Snapshot(0, now + 75), resetCfg, now + 75);
        Equal(null, QuotaEvaluator.Plan(resetCfg, initial.Trigger, newData, now + 74).FireKey);
        Equal($"codex:primary:reset:{now + 60}", QuotaEvaluator.Plan(resetCfg, initial.Trigger, newData, now + 75).FireKey);
        Equal("expired", QuotaEvaluator.Plan(resetCfg, initial.Trigger, newData, now + 196).Trigger.Status);
        var cooldown = QuotaEvaluator.Plan(cfg with { FireOncePerWindow = false }, new Trigger(Wire.Id(), LastFiredEpoch: now - 25), ready, now);
        Equal("cooldown", cooldown.Trigger.Status);
        return Task.CompletedTask;
    }

    private async Task ProtocolAsync()
    {
        async Task Mode(string? name, Func<Task> action)
        {
            Environment.SetEnvironmentVariable("CTM_FIXTURE_RPC", name);
            try { await action(); }
            finally { Environment.SetEnvironmentVariable("CTM_FIXTURE_RPC", null); }
        }
        await using (var server = await AppServer.OpenAsync(executable, true, Ct))
        {
            Equal("desktop fixture", server.UserAgent);
            Require((await server.CallAsync("model/list", null, Ct)).Has("data", out _), "response missing");
            await Throws<InvalidOperationException>(() => server.CallAsync("turn/start", null, Ct));
            await Throws<InvalidOperationException>(() => server.CallAsync("account/login/start", null, Ct));
        }
        await Mode("bad-init", () => Throws<InvalidDataException>(() => AppServer.OpenAsync(executable, true, Ct)));
        await Mode("timeout", async () =>
        {
            await using var server = await AppServer.OpenAsync(executable, true, Ct);
            await Throws<TimeoutException>(() => server.CallAsync("model/list", null, Ct, 1));
        });
        await Mode("exit", async () =>
        {
            await using var server = await AppServer.OpenAsync(executable, true, Ct);
            await Throws<IOException>(() => server.CallAsync("model/list", null, Ct, 3));
        });
        await Mode("oversize", async () =>
        {
            await using var server = await AppServer.OpenAsync(executable, true, Ct);
            await Throws<InvalidDataException>(() => server.CallAsync("model/list", null, Ct, 5));
        });
    }

    private async Task RunnerAsync()
    {
        var r = New();
        var job = Make(r) with { ThreadPolicy = "reuse" };
        Persist(r, job);
        var scheduled = await r.Runner.RunAsync(new(job.Id, "schedule", Revision: job.Revision), Ct);
        Equal("completed", scheduled.Status);
        Equal("通过 ✓", File.ReadAllText(r.Store.Paths.Log(scheduled.Id!, "md")));
        Equal(42L, r.Store.Run(scheduled.Id!)?.Tokens);
        Require(File.ReadAllText(r.Store.Paths.Log(scheduled.Id!, "jsonl")).Contains("agentMessage/delta"), "missing raw delta");
        var duplicate = await r.Runner.RunAsync(new(job.Id, "schedule", Revision: job.Revision), Ct);
        Equal("duplicate", duplicate.Status);
        Equal(scheduled.Id, duplicate.Id);
        var manual = await r.Runner.RunAsync(new(job.Id), Ct);
        Equal("completed", manual.Status);
        Equal(scheduled.ThreadId, manual.ThreadId);
        Equal(2, r.Store.Runs().Length);
        var crossed = Make(r);
        Persist(r, crossed);
        Environment.SetEnvironmentVariable("CTM_FIXTURE_START_DELAY", "1");
        try
        {
            var first = r.Runner.RunAsync(new(crossed.Id, "manual"), Ct);
            await Until(() => r.Store.Runs(jobId: crossed.Id).FirstOrDefault()?.Status == "starting");
            var second = r.Runner.RunAsync(new(crossed.Id, "schedule", Revision: crossed.Revision), Ct);
            var both = await Task.WhenAll(first, second);
            Require(both.All(result => result.Status == "completed"), "unlike sources must each run once");
            Equal(2, r.Store.Runs(jobId: crossed.Id).Select(run => run.Source).Distinct().Count());
        }
        finally { Environment.SetEnvironmentVariable("CTM_FIXTURE_START_DELAY", null); }
    }

    private async Task CancelAsync()
    {
        var r = New();
        var hung = Make(r, "HANG");
        Persist(r, hung);
        var pending = r.Runner.RunAsync(new(hung.Id), Ct);
        await Until(() => r.Store.Runs(jobId: hung.Id).FirstOrDefault()?.Status == "running");
        Equal("busy", (await r.Runner.RunAsync(new(hung.Id, "schedule", Revision: hung.Revision), Ct)).Status);
        Require(r.Store.Cancel(r.Store.ActiveRun(hung.Id)!), "cancel request missing");
        Equal("cancelled", (await pending).Status);
        Equal(1, r.Store.Runs(jobId: hung.Id).Length);
        var timeout = Make(r, "HANG") with { TimeoutSec = 15 };
        Persist(r, timeout);
        var timedOut = await r.Runner.RunAsync(new(timeout.Id), Ct);
        Equal("cancelled", timedOut.Status);
        Equal("timeout_or_shutdown", r.Store.Run(timedOut.Id!)?.Error);
        var approval = Make(r, "APPROVAL");
        Persist(r, approval);
        var blocked = await r.Runner.RunAsync(new(approval.Id), Ct);
        Equal("blocked", blocked.Status);
        Equal("server_request_requires_user", r.Store.Run(blocked.Id!)?.Error);
        foreach (var prompt in new[] { "UNKNOWN", "DROP_ACK" })
        {
            var job = Make(r, prompt);
            Persist(r, job);
            Equal("uncertain", (await r.Runner.RunAsync(new(job.Id), Ct)).Status);
            Equal("blocked", (await r.Runner.RunAsync(new(job.Id, "schedule", Revision: job.Revision), Ct)).Status);
        }
    }

    private async Task ResumeAsync()
    {
        var r = New();
        var job = Make(r, "EXHAUST") with { QuotaPolicy = "wait_and_resume", MaxResumes = 1 };
        Persist(r, job);
        r.Store.SaveQuota(Snapshot(0));
        var result = await r.Runner.RunAsync(new(job.Id), Ct);
        Equal("completed", result.Status);
        using var db = Open(r);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM attempts WHERE state='acknowledged'";
        Equal(1L, cmd.ExecuteScalar());
        var zero = Make(r, "EXHAUST") with { QuotaPolicy = "wait_and_resume", MaxResumes = 0 };
        Persist(r, zero);
        Equal("failed", (await r.Runner.RunAsync(new(zero.Id), Ct)).Status);
    }

    private async Task LedgerAsync()
    {
        var r = New();
        var job = Make(r, "HANG");
        Persist(r, job);
        var start = EngineLocator.Command(executable, "run", "--job", job.Id, "--state-dir", r.Store.Paths.Root);
        using (var child = Process.Start(start)!)
        {
            try
            {
                await Until(() => r.Store.ActiveRun(job.Id) is string id && r.Store.Run(id)?.Status == "running");
                r.Store.Recover();
                Equal("running", r.Store.Runs().Single().Status);
                child.Kill();
                await child.WaitForExitAsync();
            }
            finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        }
        r.Store.Recover();
        Equal("uncertain", r.Store.Runs().Single().Status);
        Equal("blocked", (await r.Runner.RunAsync(new(job.Id, "schedule", Revision: job.Revision), Ct)).Status);
        var reusedPid = Make(r);
        Persist(r, reusedPid);
        var stranded = Wire.Id();
        Require(r.Store.InsertRun(reusedPid, stranded, "manual", null, null, Wire.Id(), "starting", false, null),
            "failed to set up stale worker record owned by the current PID");
        r.Store.Recover();
        Equal("uncertain", r.Store.Run(stranded)?.Status);

        var retryable = Make(r, "FAIL");
        Persist(r, retryable);
        var failed = await r.Runner.RunAsync(new(retryable.Id), Ct);
        Equal("failed", failed.Status);
        var retry = await r.Runner.RunAsync(new(retryable.Id, ParentRunId: failed.Id), Ct);
        Equal(failed.Id, r.Store.Run(retry.Id!)?.ParentRunId);
        Equal("duplicate", (await r.Runner.RunAsync(new(retryable.Id, ParentRunId: failed.Id), Ct)).Status);

        r.Store.SaveSettings(new(RetentionDays: 1, KeepRuns: 1));
        using (var db = Open(r))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "UPDATE runs SET finished_at=finished_at-172800 WHERE id=$id OR status='uncertain'";
            cmd.Parameters.AddWithValue("$id", failed.Id!);
            cmd.ExecuteNonQuery();
        }
        var key = r.Store.Run(failed.Id!)!.Key;
        r.Store.Retain();
        Require(r.Store.Run(failed.Id!) is null && r.Store.WasRetained(key), "retention did not preserve dedup key");
        Require(r.Store.HasUncertain(job.Id), "uncertain run was pruned");
    }

    private async Task DirectAgentAsync()
    {
        var r = New();
        var job = Make(r, mode: "quota") with { Quota = new(Window: "both", RemainingPercent: 50) };
        Persist(r, job);
        r.Store.SaveQuota(Snapshot(10));
        var agent = new Agent(r.Store, r.Quota, r.Launcher);
        await agent.RunAsync(true, Ct);
        await Until(() => r.Store.Runs().Any(run => run.Status == "completed"));
        var run = r.Store.Runs().Single();
        Equal("quota", run.Source);
        Equal("completed", r.Store.FireState(job.Id, run.FireKey!));
        r.Store.SaveTrigger(r.Store.Trigger(job.Id) with { NextCheckAt = 0 });
        await agent.RunAsync(true, Ct);
        Equal(1, r.Store.Runs().Length);
    }

    private async Task GateAsync()
    {
        var r = New();
        var job = Make(r, mode: "schedule_with_quota_gate") with { Quota = new(RemainingPercent: 90, MaxWaitSec: 300) };
        Persist(r, job);
        r.Store.SaveQuota(Snapshot(90));
        var scheduled = new RunRequest(job.Id, "schedule", Revision: job.Revision);
        var controlledRunner = new Runner(r.Store, r.Quota, () => executable);
        Equal("waiting_quota", (await controlledRunner.RunAsync(scheduled, Ct)).Status);
        Equal(0, r.Store.Runs().Length);
        var gate = r.Store.Gates().Single();
        r.Store.SaveQuota(Snapshot(0));
        var agent = new Agent(r.Store, r.Quota, r.Launcher);
        await agent.RunAsync(true, Ct);
        await Until(() => r.Store.Runs().Any(run => run.Status == "completed"));
        var run = r.Store.Runs().Single();
        Equal(gate.SlotEpoch, run.SlotEpoch);
        Equal("schedule", run.Source);
        Equal(0, r.Store.Gates().Length);
        Equal("duplicate", (await r.Runner.RunAsync(scheduled, Ct)).Status);
        var expired = Make(r, "DROP_ACK", "schedule_with_quota_gate");
        Persist(r, expired);
        r.Store.AddGate(new(expired.Id, Wire.Now - 120, Wire.Now - 1, expired.Revision));
        await agent.RunAsync(true, Ct);
        await Until(() => r.Store.Runs(jobId: expired.Id).Any());
        Equal("skipped_quota", r.Store.Runs(jobId: expired.Id).Single().Status);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task SchedulerAsync()
    {
        var r = New();
        var future = Make(r) with { Schedule = new("daily", DateTime.Now.AddHours(2).ToString("yyyy-MM-ddTHH:mm")) };
        var name = "CTM_" + future.Id;
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        service.Connect();
        try
        {
            var row = await r.SaveAsync(future, false, Ct);
            Equal("registered", row.SchedulerState);
            dynamic folder = service.GetFolder(r.Store.Paths.Folder);
            var missed = Make(r) with { Schedule = new("once", DateTime.Now.AddMinutes(-15).ToString("yyyy-MM-ddTHH:mm"), CatchUpSec: 60) };
            Equal("expired", (await r.SaveAsync(missed, false, Ct)).SchedulerState);
            await r.Scheduler.ReconcileAsync(true, Ct);
            Equal("skipped_missed", r.Store.Runs(jobId: missed.Id).Single().Status);
            dynamic task = folder.GetTask(name);
            task.Enabled = false;
            var drift = await r.Scheduler.ReconcileAsync(false, Ct);
            Equal("drift", drift.Items.Single(item => item.Name == name).Status);
            var changed = future with { Name = "renamed", Schedule = future.Schedule with { Kind = "weekly", Days = [1, 2] } };
            row = await r.SaveAsync(changed, false, Ct);
            Equal("registered", row.SchedulerState);
            task = folder.GetTask(name);
            Equal(true, (bool)task.Enabled);
            Equal(1, (int)task.Definition.Triggers.Count);
            Require(Directory.EnumerateFiles(r.Store.Paths.Backups, name + "*.xml").Any(), "no XML backup");
            dynamic definition = task.Definition;
            definition.RegistrationInfo.Author = "fixture externally owned";
            definition.RegistrationInfo.Description = "fixture externally owned";
            string userId = definition.Principal.UserId;
            folder.RegisterTaskDefinition(name, definition, 6, userId, null, 3, null);
            row = await r.SaveAsync(changed, false, Ct);
            Equal("error", row.SchedulerState);
            var uninstall = await r.Scheduler.ReconcileAsync(true, Ct, uninstall: true);
            Equal("unmanaged", uninstall.Items.Single(item => item.Name == name).Status);
            Equal("fixture externally owned", (string)folder.GetTask(name).Definition.RegistrationInfo.Author);
            folder.DeleteTask(name, 0); // This fixture created the external task in its test namespace.
        }
        finally
        {
            await r.Scheduler.ReconcileAsync(true, Ct, uninstall: true);
            try { service.GetFolder(@"\").DeleteFolder(r.Store.Paths.Folder.TrimStart('\\'), 0); } catch (Exception) { }
        }
    }

    private static SqliteConnection Open(Runtime runtime)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = runtime.Store.Paths.Database }.ToString());
        db.Open();
        return db;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
