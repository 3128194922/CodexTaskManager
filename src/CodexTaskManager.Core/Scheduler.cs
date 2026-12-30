using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CodexTaskManager.Core;

public sealed record SchedulerItem(string Name, string Status, string? Detail = null);
public sealed record SchedulerReport(string Folder, SchedulerItem[] Items, string[] Legacy, bool Available = true);

public sealed class Launcher(StatePaths paths, string executable)
{
    public string Executable { get; } = Path.GetFullPath(executable);
    public string[] Arguments(params string[] args) => [.. args, "--state-dir", paths.Root];
    public int Start(params string[] args)
    {
        if (OperatingSystem.IsWindows()) return StartDetached(args);
        var info = new ProcessStartInfo(Executable) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Executable)! };
        foreach (var arg in Arguments(args)) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("启动任务进程失败。");
        return process.Id;
    }

    private int StartDetached(string[] args)
    {
        const uint noWindow = 0x08000000;
        var commandLine = new StringBuilder(Quote(Executable) + " " + ArgumentLine(args));
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcess(Executable, commandLine, 0, 0, false, noWindow, 0,
            Path.GetDirectoryName(Executable)!, ref startup, out var child))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        CloseHandle(child.Thread);
        CloseHandle(child.Process);
        return child.ProcessId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short ShowWindow, ReservedSize;
        public nint Reserved2, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string executable, StringBuilder commandLine, nint processAttributes,
        nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment,
        string workingDirectory, ref StartupInfo startup, out ProcessInfo processInfo);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    public string ArgumentLine(params string[] args) => string.Join(" ", Arguments(args).Select(Quote));
    private static string Quote(string arg) => arg.Any(char.IsWhiteSpace) || arg.Contains('"') || arg.Length == 0
        ? "\"" + Regex.Replace(arg, "(\\\\*)(\"|$)", match =>
            match.Groups[1].Value + match.Groups[1].Value + (match.Groups[2].Length != 0 ? "\\\"" : "")) + "\""
        : arg;
}

public sealed class Scheduler(Store store, Launcher launcher)
{
    private const string AgentName = "CTM_SYSTEM_QuotaAgent";
    private const string DailyName = "CTM_SYSTEM_Reconcile";
    private const string AgentMarker = "CTM:v1 system=quota-agent schema=1";
    private const string DailyMarker = "CTM:v1 system=reconcile schema=1";
    private const int ValidateOnly = 1, CreateOrUpdate = 6, IgnoreRegistrationTriggers = 32, InteractiveToken = 3;
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static string Marker(string id) => $"CTM:v1 job={id} schema=1";
    private static string TaskName(string id) => "CTM_" + id;

    private static dynamic Connect()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows 任务计划程序不可用。");
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("无法加载任务计划程序 COM。");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }

    private dynamic? Folder(dynamic service, bool create)
    {
        try { return service.GetFolder(store.Paths.Folder); }
        catch (Exception error) when (Missing(error))
        {
            if (!create) return null;
            dynamic root = service.GetFolder(@"\");
            return root.CreateFolder(store.Paths.Folder.TrimStart('\\'), Type.Missing);
        }
    }

    private static bool Missing(Exception error) => unchecked((uint)error.HResult) is 0x80070002 or 0x80070003;
    private static dynamic? GetTask(dynamic folder, string name)
    {
        try { return folder.GetTask(name); }
        catch (Exception error) when (Missing(error)) { return null; }
    }
    private static string? OwnedMarker(string name, string xml)
    {
        var expected = name switch
        {
            AgentName => AgentMarker, DailyName => DailyMarker,
            _ when name.StartsWith("CTM_", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParseExact(name[4..], "D", out var id) => Marker(id.ToString("D")),
            _ => null
        };
        var registration = XDocument.Parse(xml).Root?.Element(Ns + "RegistrationInfo");
        return expected is not null && (string?)registration?.Element(Ns + "Author") == expected
            && (string?)registration?.Element(Ns + "Description") == expected ? expected : null;
    }
    private static string Sid()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!.Value;
    }
    private static string Duration(int seconds) => System.Xml.XmlConvert.ToString(TimeSpan.FromSeconds(seconds));
    private static string Boundary(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    private static XElement E(string key, object value) => new(Ns + key, value);

    public string JobXml(Job job, string sid)
    {
        var schedule = job.Schedule;
        var start = schedule.Start;
        var trigger = E(schedule.Kind == "once" ? "TimeTrigger" : "CalendarTrigger", E("StartBoundary", Boundary(start)));
        if (schedule.Kind == "once")
            trigger.Add(E("EndBoundary", Boundary(start.AddSeconds(schedule.CatchUpSec))));
        trigger.Add(E("Enabled", true));
        if (schedule.Kind == "daily")
            trigger.Add(E("ScheduleByDay", E("DaysInterval", 1)));
        if (schedule.Kind == "weekly")
            trigger.Add(E("ScheduleByWeek", new object[] { E("WeeksInterval", 1),
                E("DaysOfWeek", schedule.Days!.Distinct().Order().Select(day => E(((DayOfWeek)day).ToString(), ""))) }));
        return Xml(Marker(job.Id), sid, [trigger], 2 * job.TimeoutSec + 120, schedule.Kind == "once",
            ["run", "--job", job.Id, "--source", "schedule", "--revision", job.Revision]);
    }

    private string AgentXml(string sid) => Xml(AgentMarker, sid,
        [E("LogonTrigger", new object[] { E("Enabled", true), E("UserId", sid) }),
         E("TimeTrigger", new object[] { E("Repetition", E("Interval", "PT15M")),
             E("StartBoundary", "2024-01-01T00:00:00"), E("Enabled", true) })],
        0, false, ["quota-agent"]);
    private string DailyXml(string sid) => Xml(DailyMarker, sid,
        [E("CalendarTrigger", new object[] { E("StartBoundary", "2024-01-01T03:21:00"),
            E("Enabled", true), E("ScheduleByDay", E("DaysInterval", 1)) })],
        120, false, ["scheduler", "reconcile"]);

    private string Xml(string marker, string sid, XElement[] triggers, int limit, bool expires, string[] args)
    {
        var settings = E("Settings", new object[] { E("MultipleInstancesPolicy", "IgnoreNew"),
            E("DisallowStartIfOnBatteries", false), E("StopIfGoingOnBatteries", false), E("StartWhenAvailable", true),
            E("Enabled", true), E("ExecutionTimeLimit", Duration(limit)) });
        if (expires) settings.Add(E("DeleteExpiredTaskAfter", "PT0S"));
        var actions = E("Actions", E("Exec", new object[] { E("Command", launcher.Executable),
            E("Arguments", launcher.ArgumentLine(args)), E("WorkingDirectory", Path.GetDirectoryName(launcher.Executable)!) }));
        actions.SetAttributeValue("Context", "Author");
        var principal = E("Principal", new object[] { E("UserId", sid), E("LogonType", "InteractiveToken"),
            E("RunLevel", "LeastPrivilege") });
        principal.SetAttributeValue("id", "Author");
        var xml = E("Task", new object[] { E("RegistrationInfo", new object[] { E("Author", marker), E("Description", marker) }),
            E("Triggers", triggers), E("Principals", principal), settings, actions });
        xml.SetAttributeValue("version", "1.2");
        return xml.ToString(SaveOptions.DisableFormatting);
    }

    private static string Fingerprint(string desired, string installed) => Wire.Hash(desired + "\n"
        + XDocument.Parse(installed).ToString(SaveOptions.DisableFormatting));

    private void Backup(string name, string xml)
    {
        var path = Path.Combine(store.Paths.Backups, $"{name}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Wire.Id()}.xml");
        StatePaths.RejectLinks(path);
        System.IO.File.WriteAllText(path, xml);
    }

    private static void CheckOwner(string name, string xml)
    {
        if (OwnedMarker(name, xml) is null) throw new InvalidOperationException("任务名冲突，缺少匹配的所有权标记。");
    }

    private string Register(dynamic folder, string name, string desired, dynamic? installed, string sid)
    {
        string? old = installed is null ? null : (string)installed.Xml;
        if (old is not null)
        {
            CheckOwner(name, old);
            if ((int)installed!.State == 4) throw new InvalidOperationException("计划任务正在运行，请等待退出后重试同步。");
            Backup(name, old);
        }
        folder.RegisterTask(name, desired, ValidateOnly, sid, null, InteractiveToken, null);
        try
        {
            dynamic task = folder.RegisterTask(name, desired, CreateOrUpdate | IgnoreRegistrationTriggers, sid, null, InteractiveToken, null);
            string actual = task.Xml;
            CheckOwner(name, actual);
            if (!ActionMatches(desired, actual)) throw new InvalidDataException("计划任务回读的执行命令与预期不符。");
            return Fingerprint(desired, actual);
        }
        catch
        {
            dynamic? current = GetTask(folder, name);
            if (current is not null)
            {
                CheckOwner(name, (string)current.Xml);
                if (old is null) folder.DeleteTask(name, 0);
                else if ((string)current.Xml != old)
                    folder.RegisterTask(name, old, CreateOrUpdate | IgnoreRegistrationTriggers, sid, null, InteractiveToken, null);
            }
            throw;
        }
    }

    private static bool ActionMatches(string desired, string actual)
    {
        var expected = XDocument.Parse(desired).Root!;
        var installed = XDocument.Parse(actual).Root!;
        var action = installed.Element(Ns + "Actions");
        var exec = action?.Elements().ToArray() ?? [];
        return exec.Length == 1 && exec[0].Name == Ns + "Exec"
            && new[] { "Command", "Arguments", "WorkingDirectory" }.All(key => (string?)exec[0].Element(Ns + key)
                == (string?)expected.Element(Ns + "Actions")?.Element(Ns + "Exec")?.Element(Ns + key));
    }

    public async Task<SchedulerReport> ReconcileAsync(bool repair, CancellationToken ct, string? jobId = null, bool uninstall = false)
    {
        using var lease = repair ? await store.Paths.LockAsync("scheduler", ct) : null;
        var result = new List<SchedulerItem>();
        var legacy = new List<string>();
        try
        {
            dynamic service = Connect();
            string sid = Sid();
            var jobs = store.Jobs();
            var hasAgent = jobs.Any(j => j.Job.UsesQuota);
            var hasDaily = jobs.Length > 0;
            dynamic? folder = Folder(service, repair && !uninstall && (hasDaily || hasAgent));
            if (folder is not null)
            {
                var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!uninstall)
                {
                    foreach (var row in jobs.Where(row => jobId is null || row.Job.Id == jobId))
                    {
                        ct.ThrowIfCancellationRequested();
                        var job = row.Job;
                        var name = TaskName(job.Id);
                        try
                        {
                            var expired = job.Scheduled && job.Schedule.Kind == "once"
                                && job.Schedule.Latest(Wire.Now, TimeZoneInfo.Local) is long slot
                                && slot + job.Schedule.CatchUpSec < Wire.Now;
                            dynamic? task = GetTask(folder, name);
                            if (!job.Scheduled || expired)
                            {
                                if (repair && expired) RecordExpired(job);
                                Remove(folder, name, task, repair, result);
                                if (repair) store.SchedulerState(job.Id, expired ? "expired" : "inactive");
                                continue;
                            }
                            expected.Add(name);
                            string desired = JobXml(job, sid);
                            string? actual = task is null ? null : (string)task.Xml;
                            if (actual is not null) CheckOwner(name, actual);
                            bool matches = actual is not null && row.SchedulerHash == Fingerprint(desired, actual);
                            if (matches) result.Add(new(name, "registered"));
                            else if (!repair) result.Add(new(name, actual is null ? "missing" : "drift"));
                            else
                            {
                                string hash = Register(folder, name, desired, task, sid);
                                store.SchedulerState(job.Id, "registered", hash);
                                result.Add(new(name, "registered", actual is null ? "created" : "replaced"));
                            }
                            if (matches && repair && row.SchedulerState != "registered")
                                store.SchedulerState(job.Id, "registered", row.SchedulerHash);
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            if (repair) store.SchedulerState(job.Id, "error", row.SchedulerHash, error.Message);
                            result.Add(new(name, "error", error.Message));
                        }
                    }
                    ApplySystem(folder, AgentName, hasAgent, AgentXml(sid), repair, sid, result, expected);
                    ApplySystem(folder, DailyName, hasDaily, DailyXml(sid), repair, sid, result, expected);
                }
                if (jobId is null)
                {
                    var registered = new List<(string Name, object Task, string Xml)>();
                    foreach (dynamic task in folder.GetTasks(1))
                        registered.Add(((string)task.Name, (object)task, (string)task.Xml));
                    foreach (var entry in registered.Where(entry => !expected.Contains(entry.Name)
                        && !result.Any(item => item.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase))))
                    {
                        if (OwnedMarker(entry.Name, entry.Xml) is null)
                            result.Add(new(entry.Name, "unmanaged"));
                        else Remove(folder, entry.Name, entry.Task, repair, result);
                    }
                    if (uninstall && repair && (int)folder.GetTasks(1).Count == 0 && (int)folder.GetFolders(0).Count == 0)
                        service.GetFolder(@"\").DeleteFolder(store.Paths.Folder.TrimStart('\\'), 0);
                }
            }
            else if (!uninstall)
                result.AddRange(jobs.Where(row => row.Job.Scheduled).Select(row => new SchedulerItem(TaskName(row.Job.Id), "missing")));
            foreach (dynamic task in service.GetFolder(@"\").GetTasks(1))
            {
                string name = task.Name;
                if (name.StartsWith("Codex_", StringComparison.OrdinalIgnoreCase)) legacy.Add(name);
            }
            if (repair)
            {
                foreach (var item in result) store.SyncLog(item.Status, $"{item.Name} {item.Detail}".Trim());
                if (hasAgent && !uninstall) store.Paths.WakeAgent();
            }
            return new(store.Paths.Folder, result.ToArray(), legacy.ToArray());
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (repair) store.SyncLog("error", error.Message);
            return new(store.Paths.Folder, [.. result, new("Task Scheduler", "error", error.Message)], legacy.ToArray(), false);
        }
    }

    private void RecordExpired(Job job)
    {
        using var lease = store.Paths.TryLock("job-" + job.Id);
        if (lease is null) return;
        var slot = job.Schedule.Latest(Wire.Now, TimeZoneInfo.Local);
        if (slot is null || store.Gates().Any(gate => gate.JobId == job.Id && gate.SlotEpoch == slot)) return;
        var key = Runner.ScheduleKey(job.Id, slot.Value);
        if (!store.WasRetained(key))
            store.InsertRun(job, Wire.Id(), "schedule", slot, null, key, "skipped_missed", true, null,
                "schedule_catch_up_expired");
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        using var lease = await store.Paths.LockAsync("scheduler", ct);
        dynamic service = Connect();
        dynamic? folder = Folder(service, false);
        if (folder is null) return;
        var name = TaskName(id);
        dynamic? task = GetTask(folder, name);
        if (task is null) return;
        string xml = task.Xml;
        if ((int)task.State == 4 && OwnedMarker(name, xml) is not null)
            throw new InvalidOperationException("计划任务正在退出，请稍后删除。");
        if (OwnedMarker(name, xml) is not null) Remove(folder, name, task, true, new List<SchedulerItem>());
        else store.SyncLog("unmanaged", $"{name} 缺少所有权标记，保留原任务。");
    }

    private void ApplySystem(dynamic folder, string name, bool needed, string desired, bool repair, string sid,
        List<SchedulerItem> result, HashSet<string> expected)
    {
        try
        {
            dynamic? task = GetTask(folder, name);
            if (!needed) { Remove(folder, name, task, repair, result); return; }
            expected.Add(name);
            string? actual = task is null ? null : (string)task.Xml;
            if (actual is not null) CheckOwner(name, actual);
            var path = Path.Combine(store.Paths.Backups, name + ".sha256");
            StatePaths.RejectLinks(path);
            if (actual is not null && System.IO.File.Exists(path) && System.IO.File.ReadAllText(path) == Fingerprint(desired, actual))
                result.Add(new(name, "registered"));
            else if (!repair) result.Add(new(name, actual is null ? "missing" : "drift"));
            else
            {
                string hash = Register(folder, name, desired, task, sid);
                System.IO.File.WriteAllText(path, hash);
                result.Add(new(name, "registered", actual is null ? "created" : "replaced"));
                if (name == AgentName) launcher.Start("quota-agent");
            }
        }
        catch (Exception error) { result.Add(new(name, "error", error.Message)); }
    }

    private void Remove(dynamic folder, string name, dynamic? task, bool repair, List<SchedulerItem> result)
    {
        if (task is null) return;
        string xml = task.Xml;
        CheckOwner(name, xml);
        if (!repair) { result.Add(new(name, "orphan")); return; }
        if ((int)task.State == 4) { result.Add(new(name, "busy")); return; }
        Backup(name, xml);
        folder.DeleteTask(name, 0);
        result.Add(new(name, "removed"));
    }
}
