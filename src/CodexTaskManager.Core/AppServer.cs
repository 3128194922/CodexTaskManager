using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace CodexTaskManager.Core;

public sealed class RpcError(int code, string method) : IOException($"App Server 拒绝 {method} (RPC {code})。")
{
    public int Code { get; } = code;
}

public sealed class AppServer : IAsyncDisposable
{
    internal static readonly HashSet<string> ReadMethods = [
        "account/rateLimits/read", "thread/list", "thread/read", "thread/turns/list", "model/list"];
    internal static readonly HashSet<string> WriteMethods = [
        "thread/start", "thread/resume", "thread/name/set", "turn/start", "turn/interrupt", "thread/queue/add", "thread/queue/start"];
    private readonly Process process;
    private readonly ChildProcessJob? job;
    private readonly bool readOnly;
    private readonly CancellationTokenSource stopped = new();
    private readonly SemaphoreSlim writeLock = new(1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    private readonly Channel<JsonElement> events = Channel.CreateBounded<JsonElement>(512);
    private readonly Task reader;
    private readonly Task stderr;
    private int sequence;
    private const int MaxBytes = 16 * 1024 * 1024;
    public string UserAgent { get; private set; } = "";
    public ChannelReader<JsonElement> Events => events.Reader;

    private AppServer(string exe, bool readOnly)
    {
        this.readOnly = readOnly;
        var start = EngineLocator.Command(exe, "app-server", "--stdio");
        start.Environment["CODEX_INTERNAL_ORIGINATOR_OVERRIDE"] = "Codex Desktop";
        process = Process.Start(start) ?? throw new IOException("无法启动 App Server。");
        try { job = OperatingSystem.IsWindows() ? ChildProcessJob.Attach(process) : null; }
        catch { process.Dispose(); throw; }
        reader = ReadAsync();
        stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, stopped.Token);
    }

    public static async Task<AppServer> OpenAsync(string exe, bool readOnly, CancellationToken ct)
    {
        var server = new AppServer(exe, readOnly);
        try
        {
            var hello = await server.RequestAsync("initialize",
                new { clientInfo = new { name = "Codex Desktop", title = "Codex Desktop", version = "1.0.0" } }, ct);
            server.UserAgent = hello.Text("userAgent") ?? throw new InvalidDataException("握手缺少 userAgent。");
            if (string.IsNullOrWhiteSpace(hello.Text("codexHome"))) throw new InvalidDataException("握手缺少 codexHome。");
            await server.SendAsync(new { method = "initialized" }, ct);
            return server;
        }
        catch { await server.DisposeAsync(); throw; }
    }

    public Task<JsonElement> CallAsync(string method, object? parameters, CancellationToken ct, int timeoutSec = 20)
    {
        if (!ReadMethods.Contains(method) && (readOnly || !WriteMethods.Contains(method)))
            throw new InvalidOperationException("RPC 方法不在当前连接的白名单内。");
        return RequestAsync(method, parameters, ct, timeoutSec);
    }

    private async Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken ct, int timeoutSec = 20)
    {
        var id = Interlocked.Increment(ref sequence);
        var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, stopped.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        pending[id] = result;
        try
        {
            await SendAsync(new { id, method, @params = parameters }, limit.Token);
            var message = await result.Task.WaitAsync(limit.Token);
            if (message.Has("error", out var error))
                throw new RpcError(error.Node("code").ValueKind == JsonValueKind.Number && error.Node("code").TryGetInt32(out var number)
                    ? number : -1, method);
            var value = message.Node("result");
            if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{method} 返回结构无效。");
            return value;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (stopped.IsCancellationRequested) throw new IOException("App Server 连接已结束。");
            throw new TimeoutException($"App Server 请求超时：{method}");
        }
        finally { pending.TryRemove(id, out _); }
    }

    private async Task SendAsync(object message, CancellationToken ct)
    {
        var line = Encoding.UTF8.GetBytes(Wire.Encode(message) + "\n");
        if (line.Length > MaxBytes) throw new InvalidDataException("请求超过消息大小上限。");
        await writeLock.WaitAsync(ct);
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(line, ct);
            await process.StandardInput.BaseStream.FlushAsync(ct);
        }
        finally { writeLock.Release(); }
    }

    private async Task ReadAsync()
    {
        try
        {
            using var line = new MemoryStream();
            var buffer = new byte[16 * 1024];
            var output = process.StandardOutput.BaseStream;
            int bytes;
            while ((bytes = await output.ReadAsync(buffer, stopped.Token)) != 0)
            {
                var offset = 0;
                while (offset < bytes)
                {
                    var newline = Array.IndexOf(buffer, (byte)'\n', offset, bytes - offset);
                    var count = (newline < 0 ? bytes : newline) - offset;
                    if (line.Length + count > MaxBytes) throw new InvalidDataException("App Server 通知超过消息大小上限。");
                    line.Write(buffer, offset, count);
                    if (newline < 0) break;
                    if (line.Length > 0) Dispatch(line.GetBuffer().AsMemory(0, (int)line.Length));
                    line.SetLength(0);
                    offset = newline + 1;
                }
            }
            throw new IOException("App Server 标准输出已结束。");
        }
        catch (Exception error)
        {
            foreach (var waiting in pending.Values) waiting.TrySetException(error);
            events.Writer.TryComplete(error);
            await stopped.CancelAsync();
        }
    }

    private void Dispatch(ReadOnlyMemory<byte> utf8)
    {
        using var parsed = JsonDocument.Parse(utf8);
        var payload = parsed.RootElement;
        if (payload.Has("method", out var method))
        {
            if (method.ValueKind != JsonValueKind.String) throw new InvalidDataException("通知方法名无效。");
            if ((!readOnly || payload.Has("id", out _)) && !events.Writer.TryWrite(payload.Clone()))
                throw new IOException("App Server 通知队列溢出。");
            return;
        }
        if (payload.Has("id", out var identity) && identity.ValueKind == JsonValueKind.Number
            && identity.TryGetInt32(out var id) && pending.TryGetValue(id, out var result))
            result.TrySetResult(payload.Clone());
    }

    public async ValueTask DisposeAsync()
    {
        await stopped.CancelAsync();
        if (job is not null) job.Dispose();
        else if (!process.HasExited) process.Kill(entireProcessTree: true);
        try { await Task.WhenAll(reader, stderr).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { }
        finally
        {
            process.Dispose();
            writeLock.Dispose();
            stopped.Dispose();
        }
    }
}
