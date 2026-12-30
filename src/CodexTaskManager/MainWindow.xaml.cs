using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using CodexTaskManager.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace CodexTaskManager;

public partial class MainWindow : Window
{
    private const string Origin = "https://app.local/";
    private readonly Runtime runtime;
    private readonly HostBridge bridge;
    private readonly CancellationTokenSource closing = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Dictionary<string, LogSubscription> subscriptions = new();
    private string snapshotHash = "";
    private int tick;
    private bool polling;

    public MainWindow(Runtime runtime)
    {
        this.runtime = runtime;
        bridge = new(runtime);
        InitializeComponent();
        Loaded += Initialize;
        Closed += (_, _) =>
        {
            closing.Cancel();
            timer.Stop();
            SystemParameters.StaticPropertyChanged -= SystemThemeChanged;
            Browser.Dispose();
        };
    }

    private async void Initialize(object sender, RoutedEventArgs args)
    {
        Loaded -= Initialize;
        try
        {
            var assets = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            if (!File.Exists(Path.Combine(assets, "index.html")))
                throw new FileNotFoundException("缺少网页构建产物，请先构建 web 前端。");
            _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: runtime.Store.Paths.WebView);
            await Browser.EnsureCoreWebView2Async(environment);
            var core = Browser.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping("app.local", assets, CoreWebView2HostResourceAccessKind.Deny);
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (!Local(e.Request.Uri)) e.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
            };
            core.NavigationStarting += (_, e) => e.Cancel = !Local(e.Uri);
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.WebMessageReceived += Receive;
            core.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess) Browser.Visibility = Visibility.Visible;
                else StartupStatus.Text = $"界面加载失败 ({e.WebErrorStatus})";
            };
            core.ProcessFailed += (_, e) =>
            {
                subscriptions.Clear();
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited) core.Reload();
                else { Browser.Visibility = Visibility.Collapsed; StartupStatus.Text = "WebView2 进程已退出。请重新打开应用。"; }
            };
            timer.Tick += Poll;
            timer.Start();
            SystemParameters.StaticPropertyChanged += SystemThemeChanged;
            runtime.Launcher.Start("scheduler", runtime.Store.Settings().ReconcileOnStartup ? "reconcile" : "recover");
            core.Navigate(Origin + "index.html");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            StartupStatus.Text = "缺少 Microsoft Edge WebView2 Runtime。安装后重新启动。";
        }
        catch (Exception error) { StartupStatus.Text = error.Message; }
    }

    private static bool Local(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.Host == "app.local" && uri.IsDefaultPort && uri.UserInfo.Length == 0;
    private static object Theme() => new
    {
        dark = Equals(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1), 0),
        highContrast = SystemParameters.HighContrast
    };
    private void SystemThemeChanged(object? sender, PropertyChangedEventArgs e) =>
        Post(new { type = "event", topic = "theme.changed", payload = Theme() });

    private async void Poll(object? sender, EventArgs args)
    {
        if (polling || closing.IsCancellationRequested) return;
        polling = true;
        try
        {
            var active = subscriptions.Values.ToArray();
            var updateState = ++tick % 8 == 0;
            if (!updateState && active.Length == 0) return;
            var (changes, state) = await Task.Run(() => (
                active.Select(log => ReadLog(log, false)).Where(value => value is not null).ToArray(),
                updateState ? bridge.Snapshot() : null), closing.Token);
            foreach (var change in changes)
                Post(new { type = "event", topic = "run.log", payload = change });
            if (state is not null)
            {
                var hash = Wire.Hash(Wire.Encode(state));
                if (hash != snapshotHash)
                {
                    snapshotHash = hash;
                    Post(new { type = "event", topic = "app.state", payload = state });
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or Microsoft.Data.Sqlite.SqliteException) { }
        finally { polling = false; }
    }

    private void Post(object value)
    {
        if (!closing.IsCancellationRequested) Browser.CoreWebView2?.PostWebMessageAsJson(Wire.Encode(value));
    }

    private async void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!Local(args.Source) || args.WebMessageAsJson.Length > 700_000) return;
        string? id = null;
        try
        {
            using var doc = JsonDocument.Parse(args.WebMessageAsJson);
            var request = doc.RootElement;
            id = request.Text("id");
            if (request.Text("type") != "invoke" || id is not { Length: > 0 and <= 70 }
                || request.Node("v").ValueKind != JsonValueKind.Number || request.Node("v").GetInt32() != 1) return;
            var input = request.Node("params");
            object? data;
            switch (request.Text("method"))
            {
                case "app.bootstrap":
                    data = new { state = await Task.Run(bridge.Snapshot), theme = Theme() }; break;
                case "dialog.pickFolder":
                    var folder = new OpenFolderDialog { Title = "选择任务工作目录" };
                    data = folder.ShowDialog(this) == true ? folder.FolderName : null;
                    break;
                case "dialog.importPrompt":
                    var prompt = new OpenFileDialog { Filter = "文本文件|*.txt;*.md|所有文件|*.*", Title = "导入提示词" };
                    data = prompt.ShowDialog(this) == true ? await ReadPromptAsync(prompt.FileName) : null;
                    break;
                case "logs.subscribe":
                    var runId = HostBridge.RequiredId(input, "id");
                    if (runtime.Store.Run(runId) is null) throw new ArgumentException("运行记录不存在。");
                    if (!subscriptions.ContainsKey(runId) && subscriptions.Count >= 8) throw new InvalidOperationException("日志订阅过多。");
                    var log = new LogSubscription(runId);
                    subscriptions[runId] = log;
                    data = ReadLog(log, true);
                    break;
                case "logs.unsubscribe":
                    data = subscriptions.Remove(HostBridge.RequiredId(input, "id"));
                    break;
                default:
                    var method = request.Text("method");
                    data = await Task.Run(() => bridge.InvokeAsync(method, input, closing.Token), closing.Token);
                    break;
            }
            Post(new { type = "result", id, ok = true, data });
        }
        catch (Exception error)
        {
            if (id is { Length: > 0 and <= 70 })
                Post(new { type = "result", id, ok = false, error = error.Message });
        }
    }

    private static async Task<string> ReadPromptAsync(string file)
    {
        if (new FileInfo(file).Length > 400_000) throw new ArgumentException("提示词文件过大。");
        var content = await File.ReadAllTextAsync(file);
        if (content.Length > 100_000) throw new ArgumentException("提示词不能超过 100000 字符。");
        return content;
    }

    private sealed class LogSubscription(string id)
    {
        public string Id { get; } = id;
        public long Offset { get; set; }
        public DateTime Creation { get; set; }
        public Decoder Decoder { get; } = Encoding.UTF8.GetDecoder();
    }

    private object? ReadLog(LogSubscription log, bool initial)
    {
        var path = runtime.Store.Paths.Log(log.Id, "log");
        lock (log)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var creation = File.GetCreationTimeUtc(stream.SafeFileHandle);
                var reset = initial || creation != log.Creation || stream.Length < log.Offset;
                if (reset) { log.Offset = Math.Max(0, stream.Length - 160_000); log.Creation = creation; log.Decoder.Reset(); }
                stream.Seek(log.Offset, SeekOrigin.Begin);
                var bytes = new byte[Math.Min(160_000, stream.Length - log.Offset)];
                var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                if (count == 0 && !reset) return null;
                log.Offset += count;
                var chars = new char[count + 4];
                var used = log.Decoder.GetChars(bytes.AsSpan(0, count), chars, flush: false);
                return new { id = log.Id, text = new string(chars, 0, used), reset };
            }
            catch (FileNotFoundException) { return initial ? new { id = log.Id, text = "", reset = true } : null; }
        }
    }
}
