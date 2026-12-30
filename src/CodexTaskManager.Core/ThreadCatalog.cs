using System.Text.Json;

namespace CodexTaskManager.Core;

public sealed record ThreadChoice(string Id, string Title, string? Cwd, long? UpdatedAt, string? Status);
public sealed record ThreadPage(ThreadChoice[] Data, string? NextCursor);

public static class ThreadCatalog
{
    public static async Task<ThreadPage> ListAsync(AppServer server, string? cursor, string? search, CancellationToken ct)
    {
        if (cursor is { Length: > 16384 } || search is { Length: > 200 })
            throw new ArgumentException("会话检索参数过长。");
        return Parse(await server.CallAsync("thread/list", new
        {
            archived = false, currentAccountOnly = true, useStateDbOnly = true,
            modelProviders = Array.Empty<string>(), cursor, searchTerm = string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
            limit = 40, sortKey = "updated_at"
        }, ct));
    }

    public static async Task<ThreadChoice?> FindAsync(AppServer server, string id, CancellationToken ct)
    {
        var page = Parse(await server.CallAsync("thread/list", new
        {
            archived = false, currentAccountOnly = true, useStateDbOnly = true,
            modelProviders = Array.Empty<string>(), includedThreadIds = new[] { id }, limit = 1
        }, ct));
        return page.Data.SingleOrDefault(thread => thread.Id == id);
    }

    public static async Task<bool> IsIdleAsync(AppServer server, ThreadChoice thread, CancellationToken ct)
    {
        if (thread.Status is not ("idle" or "notLoaded" or "systemError")) return false;
        var latest = await server.CallAsync("thread/turns/list", new
        {
            threadId = thread.Id, limit = 1, sortDirection = "desc", itemsView = "notLoaded"
        }, ct);
        var turns = latest.Node("data");
        if (turns.ValueKind != JsonValueKind.Array) throw new InvalidDataException("会话轮次列表结构无效。");
        return turns.GetArrayLength() == 0 || turns[0].Text("status") is "completed" or "failed" or "interrupted";
    }

    private static ThreadPage Parse(JsonElement result)
    {
        var data = result.Node("data");
        if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("会话列表结构无效。");
        var threads = new List<ThreadChoice>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.Node("ephemeral").ValueKind == JsonValueKind.True
                || item.Node("archived").ValueKind == JsonValueKind.True
                || !Guid.TryParseExact(item.Text("id"), "D", out var id)) continue;
            var title = item.Text("name")?.Trim();
            if (string.IsNullOrEmpty(title)) title = item.Text("preview")?.Trim();
            if (string.IsNullOrEmpty(title)) title = "未命名会话";
            var updated = item.Node("updatedAt");
            threads.Add(new(id.ToString("D"), title[..Math.Min(title.Length, 160)], item.Text("cwd"),
                updated.ValueKind == JsonValueKind.Number && updated.TryGetInt64(out var seconds) ? seconds : null,
                item.Node("status").Text("type")));
        }
        return new(threads.DistinctBy(thread => thread.Id).ToArray(), result.Text("nextCursor"));
    }
}
