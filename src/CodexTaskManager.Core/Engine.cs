using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace CodexTaskManager.Core;

public static class EngineLocator
{
    public static string? DesktopVersion()
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var process in Process.GetProcessesByName("Codex"))
        {
            using (process)
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    var package = path?.Split(Path.DirectorySeparatorChar)
                        .FirstOrDefault(part => part.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase));
                    if (package is not null) return package.Split('_')[1];
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        return null;
    }

    public static string Locate(string? configured = null)
    {
        var bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
        var candidates = new List<string> { Path.Combine(bin, "codex.exe") };
        if (Directory.Exists(bin))
            candidates.AddRange(Directory.EnumerateDirectories(bin).Select(dir => Path.Combine(dir, "codex.exe"))
                .Where(System.IO.File.Exists).OrderByDescending(System.IO.File.GetLastWriteTimeUtc));
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
        candidates.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(path => path.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(path => Path.Combine(path, "codex.exe")));
        foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            try { return CheckExecutable(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        throw new FileNotFoundException("找不到 Codex CLI。请设置 codex.exe 的绝对路径。");
    }

    public static string CheckExecutable(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("引擎路径必须是 .exe 的绝对路径。");
        path = Path.GetFullPath(path);
        StatePaths.RejectLinks(path);
        if (!System.IO.File.Exists(path)) throw new FileNotFoundException("引擎不存在。");
        return path;
    }

    public static ProcessStartInfo Command(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    public static async Task<(int Code, string Output)> InspectAsync(string exe, CancellationToken ct, params string[] args)
    {
        using var process = Process.Start(Command(exe, args)) ?? throw new IOException("无法启动 Codex CLI。");
        using var job = OperatingSystem.IsWindows() ? ChildProcessJob.Attach(process) : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            return (process.ExitCode, (await stdout).Trim());
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            try { await Task.WhenAll(stdout, stderr); } catch (OperationCanceledException) { }
        }
    }
}

internal sealed class ChildProcessJob : SafeHandleZeroOrMinusOneIsInvalid
{
    private ChildProcessJob() : base(true) { }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits BasicLimitInformation;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ChildProcessJob CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(ChildProcessJob job, int infoClass, ref ExtendedLimits limits, uint length);
    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(ChildProcessJob job, SafeProcessHandle process);
    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    protected override bool ReleaseHandle() => CloseHandle(handle);

    public static ChildProcessJob Attach(Process process)
    {
        var job = CreateJobObject(0, null);
        var limits = new ExtendedLimits { BasicLimitInformation = new BasicLimits { LimitFlags = 0x2000 } };
        if (!job.IsInvalid && SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>())
            && AssignProcessToJobObject(job, process.SafeHandle)) return job;
        var error = Marshal.GetLastWin32Error();
        job.Dispose();
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        throw new IOException($"无法为 Codex 子进程建立退出清理 (Win32 {error})。");
    }
}

public static class Contract
{
    private static readonly Dictionary<string, string[]> Expected = new()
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

    public static async Task EnsureAsync(Store store, string exe, CancellationToken ct)
    {
        var binary = new FileInfo(exe);
        var fingerprint = Wire.Hash($"{exe}|{binary.Length}|{binary.LastWriteTimeUtc.Ticks}|{string.Join(',', Expected.Keys)}");
        var receipt = Path.Combine(store.Paths.Root, "schema-" + fingerprint[..20] + ".ok");
        StatePaths.RejectLinks(receipt);
        if (System.IO.File.Exists(receipt) && await System.IO.File.ReadAllTextAsync(receipt, ct) == fingerprint) return;
        using var lease = await store.Paths.LockAsync("schema", ct, 25);
        if (System.IO.File.Exists(receipt) && await System.IO.File.ReadAllTextAsync(receipt, ct) == fingerprint) return;
        var scratch = Path.Combine(store.Paths.Root, "schema-" + Wire.Id());
        Directory.CreateDirectory(scratch);
        try
        {
            var result = await EngineLocator.InspectAsync(exe, ct, "app-server", "generate-json-schema", "--out", scratch);
            if (result.Code != 0) throw new InvalidDataException("Codex 无法导出 App Server schema。");
            var files = Directory.EnumerateFiles(scratch, "*.json", SearchOption.AllDirectories).ToLookup(Path.GetFileNameWithoutExtension);
            foreach (var (name, fields) in Expected)
            {
                var candidates = files[name].ToArray();
                if (candidates.Length != 1) throw new InvalidDataException($"协议缺少唯一 schema：{name}");
                using var doc = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(candidates[0], ct));
                if (fields.Any(field => !doc.RootElement.Node("properties").Has(field, out _)))
                    throw new InvalidDataException($"协议字段不兼容：{name}");
            }
            await System.IO.File.WriteAllTextAsync(receipt, fingerprint, ct);
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }
}
