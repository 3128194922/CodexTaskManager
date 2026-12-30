namespace CodexTaskManager.Core;

public sealed class Agent(Store store, QuotaReader quota, Launcher launcher)
{
    public async Task RunAsync(bool once, CancellationToken ct)
    {
        using var lease = store.Paths.TryLock("quota-agent");
        if (lease is null) return;
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\CTM.Quota.{store.Paths.Scope}");
        while (!ct.IsCancellationRequested)
        {
            store.Recover();
            store.RecoverFires();
            long next;
            try { next = await EvaluateAsync(ct); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                store.Audit("agent", $"{error.GetType().Name} {error.Message}");
                if (once) throw;
                next = Wire.Now + 60;
            }
            if (once || next == long.MaxValue) return;
            var delay = TimeSpan.FromSeconds(Math.Clamp(next - Wire.Now, 1, 900));
            await Task.Run(() => WaitHandle.WaitAny([wake, ct.WaitHandle], delay), ct);
        }
    }

    private async Task<long> EvaluateAsync(CancellationToken ct)
    {
        var now = Wire.Now;
        var jobs = store.Jobs().Where(row => row.Job.UsesQuota).ToDictionary(row => row.Job.Id);
        var gates = store.Gates().Where(gate => jobs.ContainsKey(gate.JobId)).ToArray();
        var direct = jobs.Values.Where(row => row.Job.TriggerMode == "quota")
            .Select(row => (row.Job.Id, Trigger: store.Trigger(row.Job.Id))).ToArray();
        var directDue = direct.Where(item => item.Trigger.NextCheckAt <= now).ToArray();
        if (directDue.Length == 0 && gates.Length == 0)
            return direct.Select(item => item.Trigger.NextCheckAt).DefaultIfEmpty(long.MaxValue).Min();

        var snapshot = await quota.ReadAsync(ct);
        now = Wire.Now;
        var next = direct.Where(item => item.Trigger.NextCheckAt > now)
            .Select(item => item.Trigger.NextCheckAt).DefaultIfEmpty(long.MaxValue).Min();
        foreach (var entry in directDue)
        {
            using var jobLease = store.Paths.TryLock("job-" + entry.Id);
            if (jobLease is null) { next = Math.Min(next, now + 60); continue; }
            var job = store.Job(entry.Id)?.Job;
            if (job is null || !job.Enabled || job.TriggerMode != "quota") continue;
            var decision = QuotaEvaluator.Evaluate(snapshot, job.Quota, now);
            var (state, key) = QuotaEvaluator.Plan(job.Quota, store.Trigger(job.Id), decision, now);
            state = state with { WaitCount = state.WaitCount + 1, SnapshotHash = Wire.Hash(Wire.Encode(snapshot)) };
            if (key is not null && store.HasUncertain(job.Id))
                state = state with { Status = "blocked", Reason = "存在待核对的运行", NextCheckAt = long.MaxValue };
            else if (key is not null)
            {
                var fire = store.FireState(job.Id, key);
                if (fire == "completed")
                    state = state with { Status = "fired", LastFiredEpoch = state.LastFiredEpoch ?? now,
                        DueEpoch = job.Quota.Kind == "on_reset" ? decision.Resets!.Min() : state.DueEpoch,
                        NextCheckAt = job.Quota.Kind == "on_reset" || job.Quota.FireOncePerWindow
                            ? Math.Max(now + 60, decision.Resets!.Min() + Math.Max(15, job.Quota.DelayAfterResetSec))
                            : Math.Max(now + 60, (state.LastFiredEpoch ?? now) + job.Quota.CooldownSec) };
                else if (fire is "uncertain")
                    state = state with { Status = "blocked", Reason = "触发交接状态未确认", NextCheckAt = long.MaxValue };
                else if (fire is "claimed" or "launched")
                    state = state with { Status = "launching", NextCheckAt = now + 60 };
                else
                {
                    Fire(job.Id, key, ["run", "--job", job.Id, "--source", "quota", "--fire-key", key,
                        .. state.Late ? new[] { "--late" } : []]);
                    state = state with { Status = "launching", LastFiredEpoch = now, NextCheckAt = now + 60 };
                }
            }
            if (state.Status != entry.Trigger.Status)
                store.Audit("quota", $"{job.Id} {state.Status} {state.Reason}");
            store.SaveTrigger(state);
            next = Math.Min(next, state.NextCheckAt);
        }

        foreach (var gate in gates)
        {
            using var jobLease = store.Paths.TryLock("job-" + gate.JobId);
            if (jobLease is null) { next = Math.Min(next, now + 60); continue; }
            var job = store.Job(gate.JobId)?.Job;
            if (job is null || !job.Scheduled || job.Revision != gate.Revision)
            {
                store.RemoveGate(gate.JobId, gate.SlotEpoch);
                continue;
            }
            var decision = QuotaEvaluator.Evaluate(snapshot, job.Quota, now);
            var key = Runner.GateKey(gate.SlotEpoch);
            var fire = store.FireState(job.Id, key);
            if (fire is "completed" or "uncertain")
            {
                store.RemoveGate(job.Id, gate.SlotEpoch);
                if (fire == "uncertain") store.Audit("gate", $"{job.Id} {key} 触发交接待核对");
                continue;
            }
            if ((decision.Ready || now >= gate.Deadline || store.HasUncertain(job.Id))
                && fire is not ("claimed" or "launched"))
                Fire(job.Id, key, ["run", "--job", job.Id, "--source", "schedule", "--revision", gate.Revision,
                    "--gate-slot", gate.SlotEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture), "--fire-key", key]);
            var gateCheck = decision.Status == "auth_required" ? gate.Deadline : Math.Min(gate.Deadline, decision.Next(now));
            next = Math.Min(next, Math.Max(now + 60, gateCheck));
        }
        return next;
    }

    private void Fire(string id, string key, string[] args)
    {
        if (!store.Claim(id, key)) return;
        var spawned = false;
        try
        {
            var pid = launcher.Start(args);
            spawned = true;
            store.MarkFire(id, key, "launched");
            store.Audit("quota_fire", $"{id} {key} pid={pid}");
        }
        catch (System.ComponentModel.Win32Exception error) when (!spawned)
        {
            store.MarkFire(id, key, "failed_prelaunch");
            store.Audit("quota_fire", $"{id} {key} spawn_failed {error.NativeErrorCode}");
        }
        catch
        {
            store.MarkFire(id, key, "uncertain");
            throw;
        }
    }
}
