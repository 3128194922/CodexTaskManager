using System.Text;
using System.Text.Json;
using CodexTaskManager.Core;

internal static class FakeServer
{
    public const string ExistingThread = "7182ca09-4233-4165-9191-92e6126e9021";
    public const string BusyThread = "7182ca09-4233-4165-9191-92e6126e9022";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args[0] == "login" || args[0] == "--version")
        {
            if (args[0] == "login" && Environment.GetEnvironmentVariable("CTM_FIXTURE_START_DELAY") == "1")
                await Task.Delay(800);
            Console.WriteLine("CTM protocol fixture");
            return 0;
        }
        if (args.Length > 1 && args[1] == "generate-json-schema")
        {
            var definitions = new Dictionary<string, string[]>
            {
                ["InitializeResponse"] = ["userAgent", "codexHome"],
                ["ThreadStartParams"] = ["cwd", "model", "approvalPolicy", "sandbox", "ephemeral"],
                ["ThreadResumeParams"] = ["threadId", "cwd", "approvalPolicy", "sandbox"],
                ["ThreadSetNameParams"] = ["threadId", "name"],
                ["ThreadReadParams"] = ["threadId", "includeTurns"],
                ["TurnStartParams"] = ["threadId", "clientUserMessageId", "input", "effort"],
                ["TurnInterruptParams"] = ["threadId", "turnId"],
                ["TurnCompletedNotification"] = ["threadId", "turn"],
                ["GetAccountRateLimitsResponse"] = ["rateLimits", "rateLimitsByLimitId", "ordinaryUsageAllowed"]
            };
            foreach (var (name, properties) in definitions)
                File.WriteAllText(Path.Combine(args[3], name + ".json"), Wire.Encode(new
                {
                    properties = properties.ToDictionary(field => field, _ => new { })
                }));
            return 0;
        }

        var mode = Environment.GetEnvironmentVariable("CTM_FIXTURE_RPC");
        var threadId = Wire.Id();
        var turnId = Wire.Id();
        var stdout = Console.OpenStandardOutput();
        async Task Send(object value)
        {
            var bytes = Encoding.UTF8.GetBytes(Wire.Encode(value) + "\n");
            // Deliberately split UTF-8 messages across pipe writes.
            await stdout.WriteAsync(bytes.AsMemory(0, bytes.Length / 2));
            await stdout.FlushAsync();
            await Task.Delay(1);
            await stdout.WriteAsync(bytes.AsMemory(bytes.Length / 2));
            await stdout.FlushAsync();
        }
        async Task Result(JsonElement id, object result) => await Send(new { id, result });
        Task End(string status, object? error = null) => Send(new { method = "turn/completed", @params = new
        {
            threadId, turn = new { id = turnId, status, error }
        } });

        string? line;
        while ((line = await Console.In.ReadLineAsync()) is not null)
        {
            using var doc = JsonDocument.Parse(line);
            var request = doc.RootElement;
            var id = request.Node("id");
            var body = request.Node("params");
            switch (request.Text("method"))
            {
                case "initialize":
                    if (mode == "bad-init") await Result(id, new { });
                    else await Result(id, new { userAgent = "desktop fixture", codexHome = Path.GetTempPath() });
                    break;
                case "initialized": break;
                case "model/list":
                    if (mode == "exit") return 0;
                    if (mode == "oversize")
                    {
                        var block = new byte[1024 * 1024];
                        for (var i = 0; i < 17; i++) await stdout.WriteAsync(block);
                        await stdout.FlushAsync();
                        break;
                    }
                    if (mode != "timeout") await Result(id, new { data = new[] {
                        new { id = "gpt-6.2-sol", model = "gpt-6.2-sol", displayName = "GPT-6.2-Sol", description = "fixture model", hidden = false, isDefault = true },
                        new { id = "gpt-hidden", model = "gpt-hidden", displayName = "Hidden", description = "fixture hidden", hidden = true, isDefault = false }
                    } });
                    break;
                case "account/rateLimits/read":
                    var window = new { resetsAt = Wire.Now + 3600, usedPercent = 10, windowDurationMins = 300 };
                    await Result(id, new { ordinaryUsageAllowed = true, rateLimits = new { primary = window, secondary = window } });
                    break;
                case "thread/list":
                    if (body.Node("archived").ValueKind != JsonValueKind.False) return 1;
                    var threads = new[] {
                        new { id = ExistingThread, name = "额度中断的会话", status = new { type = "systemError" } },
                        new { id = BusyThread, name = "运行中的会话", status = new { type = "active" } }
                    };
                    var included = body.Node("includedThreadIds");
                    await Result(id, new { data = included.ValueKind == JsonValueKind.Array
                        ? threads.Where(item => included[0].GetString() == item.id).ToArray() : threads, nextCursor = (string?)null });
                    break;
                case "thread/turns/list":
                    await Result(id, new { data = new[] { new { status = "failed" } } });
                    break;
                case "thread/resume":
                    threadId = body.Text("threadId")!;
                    await Result(id, new { thread = new { id = threadId } });
                    break;
                case "thread/start": case "thread/read":
                    await Result(id, new { thread = new { id = threadId } });
                    break;
                case "thread/name/set": await Result(id, new { }); break;
                case "turn/start":
                    turnId = Wire.Id();
                    var prompt = body.Node("input")[0].Text("text");
                    if (threadId == ExistingThread && prompt != "新提示词") return 1;
                    if (prompt == "DROP_ACK") return 0;
                    await Result(id, new { turn = new { id = turnId } });
                    if (prompt == "HANG") break;
                    if (prompt == "SLOW_COMPLETE") await Task.Delay(TimeSpan.FromSeconds(16));
                    if (prompt == "FAIL") { await End("failed"); break; }
                    if (prompt == "UNKNOWN") { await End("future_status"); break; }
                    if (prompt == "EXHAUST") { await End("failed", new { codexErrorInfo = "usageLimitExceeded" }); break; }
                    if (prompt == "APPROVAL")
                    {
                        await Send(new { id = 300, method = "item/commandExecution/requestApproval", @params = new { threadId, turnId } });
                        break;
                    }
                    await Send(new { method = "item/agentMessage/delta", @params = new { threadId, turnId, delta = "通过 ✓" } });
                    await Send(new { method = "item/completed", @params = new { threadId, turnId, item = new { type = "agentMessage", text = "通过 ✓" } } });
                    await Send(new { method = "thread/tokenUsage/updated", @params = new { threadId, turnId,
                        tokenUsage = new { total = new { totalTokens = 42 } } } });
                    await End("completed");
                    break;
                case "turn/interrupt":
                    await Result(id, new { }); await End("interrupted"); break;
                default: throw new InvalidOperationException("Fixture received an unexpected method.");
            }
        }
        return 0;
    }
}
