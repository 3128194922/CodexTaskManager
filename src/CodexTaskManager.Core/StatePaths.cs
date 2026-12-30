using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace CodexTaskManager.Core;

public sealed class StatePaths
{
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexTaskManager");
    public string Root { get; }
    public string Database => Path.Combine(Root, "state.db");
    public string Logs => Path.Combine(Root, "logs");
    public string Locks => Path.Combine(Root, "locks");
    public string Audit => Path.Combine(Root, "audit");
    public string Backups => Path.Combine(Root, "backup", "scheduler");
    public string WebView => Path.Combine(Root, "webview");
    public string Scope => Wire.Hash(Root.ToUpperInvariant())[..20];
    public string Folder => string.Equals(Root, DefaultRoot, StringComparison.OrdinalIgnoreCase)
        ? @"\CodexTaskManager" : $@"\CodexTaskManager_{Scope}";

    public StatePaths(string? root = null)
    {
        if (root is not null && !Path.IsPathFullyQualified(root))
            throw new ArgumentException("状态目录必须是绝对路径。");
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root ?? DefaultRoot));
        if (string.Equals(Root, Path.GetPathRoot(Root), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请使用独立的状态目录。");
        RejectLinks(Root);
        if (!Directory.Exists(Root) && OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(Root).Create(security);
        }
        foreach (var dir in new[] { Root, Logs, Locks, Audit, Backups, WebView, Path.Combine(Root, "backup", "db") })
        {
            RejectLinks(dir);
            Directory.CreateDirectory(dir);
        }
        foreach (var path in new[] { Database, Database + "-wal", Database + "-shm", Database + "-journal" }) RejectLinks(path);
    }

    public static void RejectLinks(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            var attributes = ReadAttributes(current, out var exists);
            if (exists && attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("状态目录不允许使用链接或重解析点。");
        }
    }

    private static FileAttributes ReadAttributes(string path, out bool exists)
    {
        try { exists = true; return System.IO.File.GetAttributes(path); }
        catch (FileNotFoundException) { exists = false; return default; }
        catch (DirectoryNotFoundException) { exists = false; return default; }
    }

    public string Log(string id, string kind)
    {
        var path = Path.Combine(Logs, $"{Wire.Id(id)}.{kind}");
        RejectLinks(path);
        return path;
    }

    public FileStream? TryLock(string name)
    {
        var path = Path.Combine(Locks, name + ".lock");
        RejectLinks(path);
        try
        {
            var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                using var process = Process.GetCurrentProcess();
                var identity = Encoding.UTF8.GetBytes(Wire.Encode(new { pid = process.Id, startedAt = process.StartTime.ToUniversalTime(),
                    exe = Environment.ProcessPath }));
                lease.SetLength(0);
                lease.Write(identity);
                lease.Flush();
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { return null; }
    }

    public async Task<FileStream> LockAsync(string name, CancellationToken ct, int? seconds = 15)
    {
        var end = seconds is int limit ? DateTime.UtcNow.AddSeconds(limit) : DateTime.MaxValue;
        do
        {
            ct.ThrowIfCancellationRequested();
            var lease = TryLock(name);
            if (lease is not null) return lease;
            await Task.Delay(100, ct);
        } while (DateTime.UtcNow < end);
        throw new TimeoutException($"资源正在使用：{name}");
    }

    public void WakeAgent()
    {
        if (OperatingSystem.IsWindows())
            try { EventWaitHandle.OpenExisting($@"Local\CTM.Quota.{Scope}").Use(handle => handle.Set()); }
            catch (WaitHandleCannotBeOpenedException) { }
    }
}

internal static class Disposal
{
    public static void Use<T>(this T value, Action<T> action) where T : IDisposable
    {
        using (value) action(value);
    }
}
