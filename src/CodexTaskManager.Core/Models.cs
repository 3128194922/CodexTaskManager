using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexTaskManager.Core;

public static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 64 };
    public static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Decode<T>(string value) => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw new InvalidDataException("缺少数据。");
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Id() => Guid.NewGuid().ToString("D");
    public static string Id(string value) => Guid.ParseExact(value, "D").ToString("D");
    public static bool Has(this JsonElement value, string key, out JsonElement node)
    {
        node = default;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out node);
    }
    public static string? Text(this JsonElement value, string key) =>
        value.Has(key, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;
    public static JsonElement Node(this JsonElement value, string key) =>
        value.Has(key, out var node) ? node : default;
}

public sealed record Schedule(string Kind = "once", string LocalStart = "", int[]? Days = null, int CatchUpSec = 3600)
{
    [JsonIgnore]
    public DateTime Start => DateTime.ParseExact(LocalStart, "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
    public long? Latest(long epoch, TimeZoneInfo zone)
    {
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(epoch), zone).DateTime;
        var date = Kind == "once" ? Start : now.Date.Add(Start.TimeOfDay);
        for (var i = 0; i <= 7 && date >= Start; i++, date = date.AddDays(-1))
        {
            if (date > now || zone.IsInvalidTime(date) || (Kind == "weekly" && !Days!.Contains((int)date.DayOfWeek)))
                continue;
            var offset = zone.IsAmbiguousTime(date) ? zone.GetAmbiguousTimeOffsets(date).Max() : zone.GetUtcOffset(date);
            return new DateTimeOffset(date, offset).ToUnixTimeSeconds();
        }
        return null;
    }
}

public sealed record QuotaConfig(string? LimitId = null, string Window = "both",
    string Kind = "remaining_at_least", int RemainingPercent = 10, int DelayAfterResetSec = 15,
    bool RequireOrdinaryUsage = true, bool FireOncePerWindow = true, int CooldownSec = 3600,
    int CatchUpWindowSec = 3600, int MaxWaitSec = 86400, string OnQuotaUnknown = "wait",
    string OnInsufficient = "wait");

public sealed record Job
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public string TriggerMode { get; init; } = "schedule";
    public Schedule Schedule { get; init; } = new();
    public QuotaConfig Quota { get; init; } = new();
    public string Cwd { get; init; } = "";
    public string Prompt { get; init; } = "";
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string ApprovalPolicy { get; init; } = "on-request";
    public string Sandbox { get; init; } = "workspace-write";
    // Preserve the revision carried by previously registered tasks and quota gates.
    [JsonPropertyName("timeoutSec"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyTimeoutSec { get; init; }
    public string ThreadPolicy { get; init; } = "new";
    public string? TargetThreadId { get; init; }
    public string Visibility { get; init; } = "desktop";
    public bool Scheduled => Enabled && TriggerMode is "schedule" or "schedule_with_quota_gate";
    public bool UsesQuota => Enabled && TriggerMode is "quota" or "schedule_with_quota_gate";
    public string Revision => Wire.Hash(LegacyTimeoutSec is int oldTimeout
        ? Wire.Encode(new { Schedule, TriggerMode, TimeoutSec = oldTimeout })
        : Wire.Encode(new { Schedule, TriggerMode }))[..24];

    public Job Validate(bool acknowledgeDanger)
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new ArgumentException($"请检查{label}。");
        }
        Check(!string.IsNullOrWhiteSpace(Name) && Name.Length <= 100, "任务名称");
        Check(Cwd is not null && Path.IsPathFullyQualified(Cwd) && Directory.Exists(Cwd), "工作目录");
        Check(!string.IsNullOrWhiteSpace(Prompt) && Prompt.Length <= 100_000, "提示词");
        Check(TriggerMode is "schedule" or "quota" or "schedule_with_quota_gate", "触发方式");
        Check(ApprovalPolicy is "never" or "on-request" or "on-failure" or "untrusted", "审批策略");
        Check(Sandbox is "read-only" or "workspace-write" or "danger-full-access", "沙箱");
        Check(Sandbox != "danger-full-access" || ApprovalPolicy != "never" || acknowledgeDanger, "危险权限确认");
        Check(ThreadPolicy is "new" or "reuse" or "existing" && Visibility is "desktop" or "open_on_manual_completion", "会话设置");
        Check(ThreadPolicy != "existing" || Guid.TryParseExact(TargetThreadId, "D", out _), "目标会话");
        Check(Model is null or { Length: <= 128 }, "模型");
        Check(Effort is null or "" or "none" or "minimal" or "low" or "medium" or "high" or "xhigh", "推理强度");
        if (TriggerMode != "quota")
        {
            Check(Schedule is not null && Schedule.Kind is "once" or "daily" or "weekly", "计划周期");
            var schedule = Schedule!;
            _ = schedule.Start;
            Check(!TimeZoneInfo.Local.IsInvalidTime(schedule.Start), "夏令时跳过的计划时间");
            Check(schedule.CatchUpSec is >= 60 and <= 604800, "补跑宽限");
            Check(schedule.Kind != "weekly" || schedule.Days is { Length: > 0 and <= 7 }
                && schedule.Days.All(day => day is >= 0 and <= 6), "每周运行日");
        }
        Check(Quota is not null && Quota.Window is "primary" or "secondary" or "both", "额度窗口");
        var quota = Quota!;
        Check(quota.LimitId is null or { Length: <= 128 } && quota.Kind is "on_reset" or "remaining_at_least", "额度条件");
        Check(quota.RemainingPercent is >= 1 and <= 100 && quota.DelayAfterResetSec is >= 0 and <= 86400
            && quota.CooldownSec is >= 60 and <= 604800 && quota.CatchUpWindowSec is >= 60 and <= 604800
            && quota.MaxWaitSec is >= 60 and <= 604800, "额度阈值和等待间隔");
        Check(quota.OnQuotaUnknown is "wait" or "skip" && quota.OnInsufficient is "wait" or "skip", "额度等待策略");
        return this with { Id = string.IsNullOrEmpty(Id) ? Wire.Id() : Wire.Id(Id), Name = Name.Trim(),
            Cwd = Path.GetFullPath(Cwd!), Model = string.IsNullOrWhiteSpace(Model) ? null : Model.Trim(),
            TargetThreadId = ThreadPolicy == "existing" ? Wire.Id(TargetThreadId!) : null,
            Effort = string.IsNullOrEmpty(Effort) ? null : Effort };
    }
}

public sealed record JobRow(Job Job, string SchedulerState, string? SchedulerHash, string? SchedulerError,
    string? ThreadId, long UpdatedAt);
public sealed record ModelInfo(string Id, string Name, string Description, bool IsDefault);
public static class ModelCatalog
{
    public static ModelInfo[] Parse(JsonElement response)
    {
        var data = response.Node("data");
        if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("模型列表返回结构无效。");
        var models = new List<ModelInfo>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.Node("hidden").ValueKind == JsonValueKind.True) continue;
            var id = (item.Text("model") ?? item.Text("id"))?.Trim();
            if (string.IsNullOrEmpty(id) || id.Length > 128 || models.Any(model => model.Id == id)) continue;
            var name = item.Text("displayName")?.Trim();
            models.Add(new(id, string.IsNullOrEmpty(name) ? id : name,
                item.Text("description")?.Trim() ?? "", item.Node("isDefault").ValueKind == JsonValueKind.True));
        }
        return models.ToArray();
    }
}
public sealed record Run(string Id, string JobId, string JobName, string Source, long? SlotEpoch, string? FireKey,
    string Key, string Status, long StartedAt, long? FinishedAt, string? ThreadId, string? TurnId, string? Error,
    string? ParentRunId, bool Late, long? Tokens, long? DurationMs, string PromptSha256, bool CancelRequested)
{
    public bool CanRetry => Status is "failed" or "interrupted"
        || Status == "cancelled" && Error == "timeout_or_shutdown" && TurnId is not null;
}
public sealed record Trigger(string JobId, long? DueEpoch = null, long? LastFiredEpoch = null, long NextCheckAt = 0,
    string Status = "pending", string? Reason = null, long? WaitStartedAt = null, long? LastCheckedAt = null,
    long EnabledAt = 0, bool Late = false, int WaitCount = 0, string? SnapshotHash = null);
public sealed record Gate(string JobId, long SlotEpoch, long Deadline, string Revision);
public sealed record Settings(string Theme = "system", string? EnginePath = null, int RetentionDays = 90,
    int KeepRuns = 30, bool ReconcileOnStartup = true, string Language = "zh-CN");
