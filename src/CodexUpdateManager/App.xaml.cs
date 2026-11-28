using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using CodexUpdateManager.Core.Models;
using CodexUpdateManager.Core.Services;
using CodexUpdateManager.Services;
using CodexUpdateManager.ViewModels;

namespace CodexUpdateManager;

public partial class App : System.Windows.Application
{
    private MainWindow? mainWindow;
    private TrayService? trayService;
    private SingleInstanceService? singleInstanceService;
    private bool isExiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length > 0 && string.Equals(e.Args[0], "--elevated-install", StringComparison.Ordinal))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var exitCode = await RunElevatedInstallModeAsync(e.Args);
            Shutdown(exitCode);
            return;
        }

        var backgroundStart = e.Args.Any(arg => string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase));
        singleInstanceService = SingleInstanceService.Create();
        if (!singleInstanceService.IsPrimary)
        {
            if (!backgroundStart)
                singleInstanceService.SignalShowMainWindow();
            singleInstanceService.Dispose();
            singleInstanceService = null;
            Shutdown(0);
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var viewModel = new MainViewModel(
            new UpdateCheckService(new CurrentPackageProvider(), new StagedPackageEventProvider()),
            new SelfElevatingInstallLauncher(),
            new InstallConfirmationService());

        mainWindow = new MainWindow(viewModel);
        MainWindow = mainWindow;

        trayService = new TrayService(
            viewModel,
            new StartupService(),
            new TrayStateService(),
            ShowMainWindow,
            ExitApplication);

        singleInstanceService.ListenForShowRequests(Dispatcher, ShowMainWindow);

        if (!backgroundStart)
            mainWindow.Show();

        await trayService.StartAsync(showNotificationOnInitialCheck: backgroundStart);
    }

    public void ShowMinimizedToTrayTip() => trayService?.ShowMinimizedTipOnce();

    private void ShowMainWindow() => mainWindow?.ShowAndActivate();

    private void ExitApplication()
    {
        if (isExiting)
            return;

        isExiting = true;
        trayService?.Dispose();
        trayService = null;
        singleInstanceService?.Dispose();
        singleInstanceService = null;

        if (mainWindow is not null)
        {
            mainWindow.AllowClose = true;
            mainWindow.Close();
        }

        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!isExiting)
        {
            trayService?.Dispose();
            singleInstanceService?.Dispose();
        }
        base.OnExit(e);
    }

    private static async Task<int> RunElevatedInstallModeAsync(string[] args)
    {
        string? target = null;
        string? callerSid = null;
        string? resultPath = null;
        var relaunch = true;

        if (args.Length >= 2)
            target = args[1];

        for (var i = 2; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--caller-sid": callerSid = args[i + 1]; break;
                case "--result": resultPath = args[i + 1]; break;
                case "--relaunch": relaunch = args[i + 1] != "0"; break;
            }
        }

        ElevatedInstallResult result;
        try
        {
            if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(callerSid) || string.IsNullOrWhiteSpace(resultPath))
                throw new InvalidOperationException("安装参数不完整。 ");

            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("管理员权限未获得。 ");
            if (!string.Equals(identity.User?.Value, callerSid, StringComparison.Ordinal))
                throw new InvalidOperationException("UAC 切换了 Windows 账号，已停止更新。 ");

            var expectedRoot = Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CodexUpdateManager",
                "ipc")) + Path.DirectorySeparatorChar;
            var fullResultPath = Path.GetFullPath(resultPath);
            if (!fullResultPath.StartsWith(expectedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("安装结果路径无效。 ");

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            result = await new PrivilegedInstallService()
                .InstallAsync(target, relaunch, timeout.Token);
        }
        catch (Exception ex)
        {
            result = new ElevatedInstallResult(false, ex.Message);
        }

        if (!string.IsNullOrWhiteSpace(resultPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(resultPath))!);
                await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(result));
            }
            catch
            {
                return 2;
            }
        }

        return result.Success ? 0 : 1;
    }
}
