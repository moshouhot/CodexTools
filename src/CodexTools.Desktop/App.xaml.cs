using System.Windows;
using CodexAccountManager.Services;
using CodexAccountManager.Views;
using CodexTools.Notifications;

namespace CodexTools.Desktop;

public partial class App : System.Windows.Application
{
    private HostSingleInstance? single;
    private SingleInstanceService? accountInstance;
    private AccountManager? manager;
    private SafeLogger? logger;
    private ShellWindow? window;
    private bool exiting;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == "--elevated-install")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await ElevatedMode.RunAsync(e.Args)); return;
        }
        if (e.Args.Contains("--smoke"))
        {
            var at = Array.IndexOf(e.Args, "--output");
            try { await ShellSmoke.RunAsync(at >= 0 && at + 1 < e.Args.Length ? e.Args[at + 1] : Path.Combine(AppContext.BaseDirectory, "smoke")); Shutdown(0); }
            catch (Exception ex)
            {
                var output = at >= 0 && at + 1 < e.Args.Length ? e.Args[at + 1] : Path.Combine(AppContext.BaseDirectory, "smoke");
                Directory.CreateDirectory(output); File.WriteAllText(Path.Combine(output, "failure.txt"), ex.ToString()); Shutdown(1);
            }
            return;
        }
        var background = e.Args.Contains("--tray") || e.Args.Contains("--background");
        DispatcherUnhandledException += (_, error) =>
        {
            logger?.Error("界面操作失败", error.Exception); error.Handled = true;
            StyledDialogWindow.Show(SafeLogger.Redact(error.Exception.Message), "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        single = new HostSingleInstance();
        if (!single.IsPrimary) { if (!background) single.Signal(); Shutdown(0); return; }
        accountInstance = new SingleInstanceService();
        if (!accountInstance.IsPrimaryInstance)
        {
            StyledDialogWindow.Show("原账号管理器仍在运行。请从原程序托盘退出，再打开工具箱。", "账户模块已占用", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(2); return;
        }
        try
        {
            var startup = new HostStartupRegistration(); var paths = new AppPaths(); paths.EnsureDirectories(); logger = new SafeLogger(paths);
            manager = new AccountManager(paths, logger, startupRegistration: startup);
            var settings = HostSettings.Load();
            window = new ShellWindow(manager, logger, startup, settings, NotificationPaths.DefaultHome, () => _ = ExitAsync());
            MainWindow = window; window.AttachTray(); single.Listen(Dispatcher, () => window.ShowPage());
            if (!background) window.Show();
            await window.InitializeModulesAsync(background);
        }
        catch (Exception ex) { logger?.Error("工具箱启动失败", ex); StyledDialogWindow.Show(SafeLogger.Redact(ex.Message), "启动失败", MessageBoxButton.OK, MessageBoxImage.Error); await ExitAsync(); }
    }
    private async Task ExitAsync()
    {
        if (exiting) return; exiting = true;
        try { if (window is not null) await window.StopAsync(); }
        catch (Exception ex) { logger?.Error("退出等待失败，未确认记录保留", ex); }
        window?.Close(); Shutdown();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        manager?.Dispose(); logger?.Dispose(); accountInstance?.Dispose(); single?.Dispose(); base.OnExit(e);
    }
}
