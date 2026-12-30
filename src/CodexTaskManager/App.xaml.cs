using System.Windows;
using CodexTaskManager.Core;
using Microsoft.Web.WebView2.Core;

namespace CodexTaskManager;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--check-webview2"])
        {
            try { Shutdown(string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString()) ? 3 : 0); }
            catch (WebView2RuntimeNotFoundException) { Shutdown(3); }
            return;
        }
        if (e.Args.Length > 0 && e.Args[0] != "--ui")
        {
            var code = await Task.Run(() => CommandLine.ExecuteAsync(e.Args, CancellationToken.None));
            Shutdown(code);
            return;
        }

        try
        {
            var state = e.Args.Length == 3 && e.Args[1] == "--state-dir" ? e.Args[2] : null;
            if (e.Args.Length is not (0 or 1) && state is null)
                throw new ArgumentException("界面参数无效。");
            var runtime = await Task.Run(() => new Runtime(state));
            MainWindow = new MainWindow(runtime);
            MainWindow.Show();
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Codex 任务管理器", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
