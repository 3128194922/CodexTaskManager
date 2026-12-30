using System.Text.Json;

namespace CodexTaskManager.Core;

public sealed record QuotaWindow(double UsedPercent, long ResetsAt, long WindowDurationMins);
public sealed record QuotaBucket(QuotaWindow? Primary, QuotaWindow? Secondary, string? RateLimitReachedType,
    bool? SpendControlReached, int? IndividualRemaining, bool? HasCredits, string? CreditsBalance, bool Malformed);
public sealed record QuotaSnapshot(long FetchedAt, bool? OrdinaryUsageAllowed, Dictionary<string, QuotaBucket> Buckets,
    string Status = "ok");
public sealed record QuotaDecision(string Status, string Reason, string? LimitId = null, long[]? Resets = null)
{
    public bool Ready => Status == "ready";
    public long Next(long now) => Resets is { Length: > 0 }
        ? Math.Max(now + 60, Math.Min(now + 900, Resets.Where(reset => reset + 15 > now).DefaultIfEmpty(now + 45).Min() + 15))
        : now + 60;
}

public static class QuotaEvaluator
{
    private static bool? Boolean(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => null
    };
    private static long? Integer(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;
    private static bool Present(JsonElement value) => value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    private static QuotaWindow? Window(JsonElement node)
    {
        var used = node.Node("usedPercent");
        var reset = Integer(node.Node("resetsAt"));
        var minutes = Integer(node.Node("windowDurationMins"));
        return used.ValueKind == JsonValueKind.Number && used.TryGetDouble(out var percent) && percent is >= 0 and <= 100
            && reset is > 0 and < 253402300000 && minutes is > 0 and <= 525600
            ? new(percent, reset.Value, minutes.Value) : null;
    }
    private static QuotaBucket Bucket(JsonElement node)
    {
        var rate = node.Node("rateLimitReachedType");
        var spend = node.Node("spendControlReached");
        var individual = node.Node("individualLimit");
        var remaining = Integer(individual.Node("remainingPercent"));
        var credits = node.Node("credits");
        var invalid = node.ValueKind != JsonValueKind.Object || (Present(rate) && rate.ValueKind != JsonValueKind.String)
            || (Present(spend) && Boolean(spend) is null)
            || (Present(individual) && remaining is not (>= 0 and <= 100));
        return new(Window(node.Node("primary")), Window(node.Node("secondary")), node.Text("rateLimitReachedType"),
            Boolean(spend), remaining is >= 0 and <= 100 ? (int)remaining.Value : null,
            Boolean(credits.Node("hasCredits")), credits.Text("balance"), invalid);
    }

    public static QuotaSnapshot Parse(JsonElement response, long now)
    {
        var selected = new Dictionary<string, QuotaBucket>(StringComparer.Ordinal);
        var buckets = response.Node("rateLimitsByLimitId");
        var ordinary = response.Node("ordinaryUsageAllowed");
        if ((Present(ordinary) && Boolean(ordinary) is null)
            || (Present(buckets) && buckets.ValueKind != JsonValueKind.Object))
            return new(now, null, selected, "unknown");
        if (buckets.ValueKind == JsonValueKind.Object)
            foreach (var bucket in buckets.EnumerateObject())
                if (!selected.TryAdd(bucket.Name, Bucket(bucket.Value)))
                    return new(now, null, [], "unknown");
        var fallback = response.Node("rateLimits");
        if (selected.Count == 0 && fallback.ValueKind == JsonValueKind.Object)
            selected[fallback.Text("limitId") ?? "codex"] = Bucket(fallback);
        return new(now, Boolean(ordinary), selected, selected.Count == 0 ? "unknown" : "ok");
    }

    public static QuotaDecision Evaluate(QuotaSnapshot snapshot, QuotaConfig config, long now, bool threshold = true)
    {
        if (snapshot.Status != "ok") return new(snapshot.Status, "额度接口暂不可用");
        if (now - snapshot.FetchedAt > 120 || snapshot.FetchedAt > now + 15) return new("stale", "额度快照已过期");
        var id = string.IsNullOrWhiteSpace(config.LimitId) && snapshot.Buckets.Count == 1
            ? snapshot.Buckets.Keys.Single() : config.LimitId;
        if (string.IsNullOrWhiteSpace(id) || !snapshot.Buckets.TryGetValue(id, out var bucket))
            return new("unknown", "需要指定有效的额度桶");
        if (bucket.Malformed) return new("unknown", "额度桶字段无效", id);
        QuotaWindow?[] windows = config.Window switch
        {
            "primary" => [bucket.Primary], "secondary" => [bucket.Secondary], _ => [bucket.Primary, bucket.Secondary]
        };
        if (windows.Any(window => window is null)) return new("unknown", "所选额度窗口字段缺失", id);
        var resets = windows.Select(window => window!.ResetsAt).ToArray();
        if (resets.Any(reset => reset <= now)) return new("stale", "额度重置后仍未收到新窗口", id, resets);
        if (snapshot.OrdinaryUsageAllowed == false || bucket.SpendControlReached == true || bucket.IndividualRemaining == 0
            || !string.IsNullOrEmpty(bucket.RateLimitReachedType))
            return new("blocked", "普通用量或消耗策略限制", id, resets);
        if ((config.RequireOrdinaryUsage || config.Kind == "remaining_at_least") && snapshot.OrdinaryUsageAllowed is null)
            return new("unknown", "接口未返回普通用量许可", id, resets);
        if (windows.Any(window => window!.UsedPercent >= 100
            || (threshold && config.Kind == "remaining_at_least" && 100 - window.UsedPercent < config.RemainingPercent)))
            return new("waiting", "所选窗口余额低于阈值", id, resets);
        return new("ready", "额度条件满足", id, resets);
    }

    public static (Trigger Trigger, string? FireKey) Plan(QuotaConfig config, Trigger state, QuotaDecision decision, long now)
    {
        var reset = decision.Resets?.Min();
        var next = state with { LastCheckedAt = now, Status = decision.Status, Reason = decision.Reason,
            NextCheckAt = decision.Next(now), Late = false };
        if (decision.Status == "auth_required")
            return (next with { NextCheckAt = long.MaxValue }, null);
        if (decision.Status == "stale")
        {
            var since = state.WaitStartedAt ?? now;
            return now - since >= 3600
                ? (next with { Status = "clock_error", Reason = "额度窗口持续过期，请校准系统时间", NextCheckAt = long.MaxValue }, null)
                : (next with { WaitStartedAt = since }, null);
        }
        next = next with { WaitStartedAt = null };
        if (config.Kind == "on_reset")
        {
            var due = state.DueEpoch ?? reset;
            if (due is null) return (next, null);
            if (state.DueEpoch is null)
                return (next with { DueEpoch = due, NextCheckAt = Math.Max(now + 60, due.Value + Math.Max(15, config.DelayAfterResetSec)),
                    Status = "waiting_reset" }, null);
            var eligible = due.Value + Math.Max(15, config.DelayAfterResetSec);
            if (now < eligible) return (next with { DueEpoch = due, Status = "waiting_reset", NextCheckAt = eligible }, null);
            var maxDelay = Math.Min(config.CatchUpWindowSec, config.MaxWaitSec);
            var sameWindow = decision.Resets is { Length: > 0 } && decision.Resets.All(epoch => epoch > due.Value);
            if (now > eligible + maxDelay)
                return (next with { Status = "expired", Reason = "已超过重置补跑时限", DueEpoch = sameWindow ? reset : due }, null);
            if (!decision.Ready || !sameWindow) return (next, null);
            return (next with { Late = now > eligible + 60 }, FireKey(config, decision, due, now));
        }
        if (!decision.Ready) return (next, null);
        if (!config.FireOncePerWindow && state.LastFiredEpoch is long fired && now < fired + config.CooldownSec)
            return (next with { Status = "cooldown", NextCheckAt = fired + config.CooldownSec }, null);
        return (next, FireKey(config, decision, state.DueEpoch, now));
    }

    public static string? FireKey(QuotaConfig config, QuotaDecision decision, long? due, long now)
    {
        if (!decision.Ready || decision.Resets is not { Length: > 0 }) return null;
        if (config.Kind == "on_reset")
        {
            if (due is null || decision.Resets.Any(reset => reset <= due)) return null;
            var eligible = due.Value + Math.Max(15, config.DelayAfterResetSec);
            return now >= eligible && now <= eligible + Math.Min(config.CatchUpWindowSec, config.MaxWaitSec)
                ? $"{decision.LimitId}:{config.Window}:reset:{due}" : null;
        }
        var epoch = config.FireOncePerWindow ? string.Join("-", decision.Resets) : (now / config.CooldownSec).ToString();
        return $"{decision.LimitId}:{config.Window}:{epoch}";
    }
}

public sealed class QuotaReader(Store store, Func<string>? locate = null)
{
    private string Locate() => locate?.Invoke() ?? EngineLocator.Locate(store.Settings().EnginePath);
    public async Task<QuotaSnapshot> ReadAsync(CancellationToken ct, bool refresh = false)
    {
        var latest = store.LatestQuota();
        if (latest is not null && latest.FetchedAt <= Wire.Now && Wire.Now - latest.FetchedAt < 60) return latest;
        using var lease = await store.Paths.LockAsync("quota-read", ct, 45);
        latest = store.LatestQuota();
        if (latest is not null && latest.FetchedAt <= Wire.Now
            && (Wire.Now - latest.FetchedAt < 60 || (!refresh && latest.Status == "auth_required"))) return latest;
        QuotaSnapshot snapshot;
        try
        {
            var exe = Locate();
            await using var server = await AppServer.OpenAsync(exe, true, ct);
            var result = await server.CallAsync("account/rateLimits/read", null, ct);
            snapshot = QuotaEvaluator.Parse(result, Wire.Now);
        }
        catch (RpcError error)
        {
            var status = error.Code is 401 or -32001 ? "auth_required" : await LoginStateAsync(ct);
            snapshot = new(Wire.Now, null, [], status);
        }
        catch (Exception error) when (error is IOException or TimeoutException or JsonException or UnauthorizedAccessException)
        {
            snapshot = new(Wire.Now, null, [], "unknown");
        }
        store.SaveQuota(snapshot);
        if (refresh && snapshot.Status == "ok")
        {
            foreach (var state in store.Triggers().Where(item => item.Status is "auth_required" or "clock_error"))
                store.SaveTrigger(state with { Status = "pending", NextCheckAt = 0, WaitStartedAt = null });
            store.Paths.WakeAgent();
        }
        return snapshot;
    }

    private async Task<string> LoginStateAsync(CancellationToken ct)
    {
        try
        {
            var exe = Locate();
            var status = await EngineLocator.InspectAsync(exe, ct, "login", "status");
            return status.Code == 1 ? "auth_required" : "unknown";
        }
        catch (Exception error) when (error is IOException or TimeoutException) { return "unknown"; }
    }
}
