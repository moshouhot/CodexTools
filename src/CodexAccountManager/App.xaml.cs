using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using WpfMessageBox = CodexAccountManager.Views.StyledDialogWindow;

using CodexAccountManager.Services;
using CodexAccountManager.ViewModels;
using CodexAccountManager.Models;
using Microsoft.Win32;

namespace CodexAccountManager;

public partial class App : System.Windows.Application
{
    private SingleInstanceService? _singleInstance;
    private SafeLogger? _logger;
    private AccountManager? _manager;
    private MainViewModel? _viewModel;
    private TrayIconService? _trayIcon;
    private AutoResetCreditsScheduler? _autoResetScheduler;
    private Task? _initializationTask;
    private bool _exitRequested;
    private bool _handlingDispatcherException;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _singleInstance = new SingleInstanceService();
        if (!_singleInstance.IsPrimaryInstance)
        {
            WpfMessageBox.Show("Codex 账号管理器已经在运行。", "Codex Account Manager", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(2);
            return;
        }

        try
        {
            var paths = new AppPaths();
            paths.EnsureDirectories();
            _logger = new SafeLogger(paths);
            _manager = new AccountManager(paths, _logger);
            _trayIcon = CreateTrayIcon();
            if (_trayIcon is not null)
            {
                _trayIcon.SettingsRequested += OnTraySettingsRequested;
                _trayIcon.ShowRequested += OnTrayShowRequested;
                _trayIcon.RestartCodexRequested += OnTrayRestartCodexRequested;
                _trayIcon.ExitRequested += OnTrayExitRequested;
            }
            _viewModel = new MainViewModel(_manager, _trayIcon);
            var window = new MainWindow
            {
                DataContext = _viewModel,
            };
            _viewModel.OwnerWindow = window;
            MainWindow = window;
            window.Show();
            _initializationTask = InitializeServicesAsync();
        }
        catch (Exception ex)
        {
            var safeMessage = SafeLogger.Redact(ex.Message);
            _logger?.Error("应用启动失败", ex);
            WpfMessageBox.Show(safeMessage, "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task InitializeServicesAsync()
    {
        try
        {
            await _manager!.InitializeAsync();
            if (_exitRequested) return;
            _autoResetScheduler = new AutoResetCreditsScheduler(_manager);
            _autoResetScheduler.UseCompleted += OnAutomaticResetCompleted;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _autoResetScheduler.Start();
            await _viewModel!.InitializeAsync();
        }
        catch (OperationCanceledException) when (_exitRequested) { }
        catch (Exception ex)
        {
            _logger?.Error("初始化账号管理器失败", ex);
            if (!_exitRequested) WpfMessageBox.Show(SafeLogger.Redact(ex.Message), "初始化失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnAutomaticResetCompleted(string email, ResetCreditUseOutcome outcome) =>
        Dispatcher.BeginInvoke(new Action(() => _trayIcon?.ShowQuotaToast(
            outcome.IsSuccess ? "自动使用重置券" : "用券结果需要核对", $"账号【{email}】：{outcome.Message}", !outcome.IsSuccess)));

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && !Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(new Action(() => _ = CheckAutomaticResetAfterResumeAsync()));
    }

    private async Task CheckAutomaticResetAfterResumeAsync()
    {
        try { if (_autoResetScheduler is not null) await _autoResetScheduler.RunOnceAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger?.Error("恢复后自动用券检查失败", ex); }
    }

    private async Task RequestExitAsync()
    {
        if (_exitRequested) return;
        _exitRequested = true;
        _viewModel?.CancelOperations();
        try
        {
            if (_autoResetScheduler is not null) await _autoResetScheduler.StopAsync();
            if (_manager is not null) await _manager.WaitForResetCreditOperationAsync();
            if (_initializationTask is not null) await _initializationTask;
        }
        catch (Exception ex) { _logger?.Error("退出前等待操作结束失败，未确认结果保留在本地记录中", ex); }
        Shutdown();
    }

    private TrayIconService? CreateTrayIcon()
    {
        try
        {
            return new TrayIconService();
        }
        catch (Exception ex)
        {
            _logger?.Warn($"初始化托盘失败：{ex.Message}");
            return null;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _autoResetScheduler?.Dispose();
        _viewModel?.CancelOperations();
        _viewModel?.Dispose();
        _manager?.Dispose();
        if (_trayIcon is not null)
        {
            _trayIcon.SettingsRequested -= OnTraySettingsRequested;
            _trayIcon.ShowRequested -= OnTrayShowRequested;
            _trayIcon.RestartCodexRequested -= OnTrayRestartCodexRequested;
            _trayIcon.ExitRequested -= OnTrayExitRequested;
            _trayIcon.Dispose();
        }
        _logger?.Dispose();
        _singleInstance?.Dispose();
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        base.OnExit(e);
    }

    internal void HandleMainWindowClosing(MainWindow window, CancelEventArgs e)
    {
        if (!_exitRequested && !Dispatcher.HasShutdownStarted && _manager?.MinimizeToTray == true && _trayIcon is not null)
        {
            e.Cancel = true;
            _viewModel?.OnMainWindowHidden();
            window.Hide();
            return;
        }

        _viewModel?.CancelOperations();
        if (!Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            _ = RequestExitAsync();
        }
    }

    private void OnTraySettingsRequested(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => _viewModel?.OpenSettingsFromTray());

    private void OnTrayShowRequested(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => _viewModel?.ShowMainWindow());

    private void OnTrayRestartCodexRequested(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(RestartCodexWithConfirmation);

    internal void RestartCodexWithConfirmation()
    {
        var confirm = WpfMessageBox.Show(
                "确定要重启 Codex 吗？\n\n将关闭当前 Codex 桌面应用并重新启动，未保存的内容可能丢失。",
                "重启 Codex",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;

            _ = RestartCodexCoreAsync();
        }

    private async Task RestartCodexCoreAsync()
    {
        try
        {
            var result = await Task.Run(() => CodexDesktopRestarter.Restart(message => _logger?.Info(message)));
            if (result.Success)
            {
                _logger?.Info(result.Message);
            }
            else
            {
                WpfMessageBox.Show(result.Message, "重启 Codex", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("重启 Codex 失败", ex);
            WpfMessageBox.Show(SafeLogger.Redact(ex.Message), "重启 Codex 失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnTrayExitRequested(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() => _ = RequestExitAsync()));

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (_handlingDispatcherException) return;

        _handlingDispatcherException = true;
        try
        {
            _logger?.Error("未处理的 UI 异常", e.Exception);
            WpfMessageBox.Show(SafeLogger.Redact(e.Exception.Message), "发生错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            _exitRequested = true;
            Shutdown(1);
        }
        finally
        {
            _handlingDispatcherException = false;
        }
    }
}
