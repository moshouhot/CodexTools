using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using CodexAccountManager.Models;
using CodexAccountManager.Services;
using CodexTools.Notifications;
using AccountViewModel = CodexAccountManager.ViewModels.MainViewModel;
using UpdateViewModel = CodexUpdateManager.ViewModels.MainViewModel;
using TelegramViewModel = CodexTelegramNotifier.MainViewModel;
using Dialog = CodexAccountManager.Views.StyledDialogWindow;

namespace CodexTools.Desktop;

public partial class ShellWindow : Window
{
    private readonly AccountManager manager;
    private readonly SafeLogger logger;
    private readonly HostStartupRegistration startup;
    private readonly HostSettings settings;
    private readonly bool smoke;
    private readonly HttpClientHolder http;
    private readonly Dictionary<string, FrameworkElement> pages = new();
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromMinutes(30) };
    private readonly CancellationTokenSource closing = new();
    private readonly CodexUpdateManager.Services.TrayStateService updateState = new();
    private readonly CodexAccountManager.ModulePage accountPage;
    private CodexTelegramNotifier.ModulePage telegramPage;
    private readonly string home;
    private readonly Action exit;
    private AutoResetCreditsScheduler? scheduler;
    private HostTray? tray;
    private bool hostMutation;
    private bool started;
    private bool exiting;
    private Task? initialization;
    public bool AllowClose { get; private set; }
    public AccountViewModel Accounts { get; }
    public UpdateViewModel Updates { get; }
    internal CodexUpdateManager.Services.InstallConfirmationService UpdateConfirmation { get; }
    public TelegramViewModel Telegram { get; private set; }
    public string CurrentPage { get; private set; } = "accounts";
    public bool IsHostMutation => hostMutation;

    public ShellWindow(AccountManager manager, SafeLogger logger, HostStartupRegistration startup, HostSettings settings,
        string home, Action exit, bool smoke = false, System.Net.Http.HttpMessageHandler? httpHandler = null)
    {
        InitializeComponent(); this.manager = manager; this.logger = logger; this.startup = startup; this.settings = settings;
        this.home = home; this.exit = exit; this.smoke = smoke;
        http = new HttpClientHolder(httpHandler);
        Accounts = new AccountViewModel(manager, new ForwardToast(this)) { OwnerWindow = this };
        accountPage = new CodexAccountManager.ModulePage { DataContext = Accounts, RestartRequested = () => _ = RestartAsync() };
        UpdateConfirmation = new CodexUpdateManager.Services.InstallConfirmationService
        {
            ConfirmOverride = (message, title) => Dialog.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
        };
        var updateLog = new CodexUpdateManager.Core.Services.UpdateDiagnosticLog(smoke ? Path.Combine(home, "update-logs") : null);
        Updates = new UpdateViewModel(new CodexUpdateManager.Core.Services.UpdateCheckService(new(), new()),
            new CodexUpdateManager.Services.SelfElevatingInstallLauncher(updateLog) { AcquireHostOperation = AcquireHostOperationAsync },
            UpdateConfirmation, updateLog);
        Updates.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Updates.HasUpdate)) UpdateBadge.Visibility = Updates.HasUpdate ? Visibility.Visible : Visibility.Collapsed; };
        Telegram = CreateTelegram(settings.TelegramStateDirectory); telegramPage = new(Telegram);
        AddPage("accounts", accountPage); AddPage("updates", new CodexUpdateManager.ModulePage { DataContext = Updates });
        AddPage("telegram", telegramPage); AddPage("settings", CreateSettingsPage());
        updateTimer.Tick += async (_, _) => await CheckUpdatesAsync(true);
        Closing += OnClosing;
        IsVisibleChanged += async (_, _) =>
        {
            if (exiting || !started) return;
            if (IsVisible) Accounts.OnMainWindowShown(); else Accounts.OnMainWindowHidden();
            await telegramPage.SetActiveAsync(IsVisible && CurrentPage == "telegram");
        };
        SelectPage(settings.LastPage, persist: false);
    }
    private TelegramViewModel CreateTelegram(string stateDirectory)
    {
        var store = new StateStore(stateDirectory);
        var transport = new TelegramTransport(http.Client);
        var verifier = new HookTrust(home, NotificationPaths.CliPath, stateDirectory, AppContext.BaseDirectory);
        return new TelegramViewModel(new CodexTelegramNotifier.CoreBridge(new GuiService(store, new ThreadIndex(home), verifier.VerifyAsync,
            (text, token) => transport.SendAsync(text, store, token))));
    }
    private void AddPage(string key, FrameworkElement page) { pages[key] = page; page.Visibility = Visibility.Collapsed; PagesHost.Children.Add(page); }
    public void AttachTray()
    {
        tray = new HostTray(page => Dispatcher.Invoke(() => ShowPage(page)), () => Dispatcher.Invoke(() => _ = CheckUpdatesAsync(true)),
            () => Dispatcher.Invoke(() => _ = RestartAsync()), () => Dispatcher.Invoke(exit), startup,
            value => manager.SetStartWithWindowsAsync(value, closing.Token));
    }
    public Task InitializeModulesAsync(bool background = false) => initialization ??= InitializeCoreAsync(background);
    private async Task InitializeCoreAsync(bool background)
    {
        try
        {
            await manager.InitializeForHostAsync(startup.IsEnabled, closing.Token);
            if (exiting) return;
            scheduler = new AutoResetCreditsScheduler(manager);
            scheduler.UseCompleted += OnAutomaticResetCompleted;
            SystemEvents.PowerModeChanged += PowerModeChanged;
            scheduler.Start();
            await Accounts.InitializeAsync(closing.Token);
            if (exiting) return;
            started = true;
            if (CurrentPage == "telegram" && IsVisible) await telegramPage.SetActiveAsync(true);
            await CheckUpdatesAsync(background); if (!exiting) updateTimer.Start();
            HostStatus.Text = manager.MinimizeToTray ? "已就绪 · 关闭窗口后驻留托盘" : "已就绪 · 关闭窗口退出工具箱";
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception ex) { logger.Error("工具箱初始化失败", ex); if (!exiting) HostStatus.Text = SafeLogger.Redact(ex.Message); }
    }
    private void OnAutomaticResetCompleted(string email, ResetCreditUseOutcome outcome) => Dispatcher.BeginInvoke(new Action(() =>
        tray?.ShowQuotaToast(outcome.IsSuccess ? "自动使用重置券" : "用券结果需要核对", $"账号【{email}】：{outcome.Message}", !outcome.IsSuccess)));
    private void PowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && !exiting) Dispatcher.BeginInvoke(new Action(() => _ = ResumeAsync()));
    }
    private async Task ResumeAsync()
    {
        try { if (scheduler is not null) await scheduler.RunOnceAsync(closing.Token); } catch (OperationCanceledException) { } catch (Exception ex) { logger.Error("恢复后检查失败", ex); }
    }
    private void NavigationChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton button && button.Tag is string page && pages.Count > 0) SelectPage(page);
    }
    public void SelectPage(string page, bool persist = true)
    {
        if (!pages.ContainsKey(page)) page = "accounts";
        CurrentPage = page;
        foreach (var item in pages) item.Value.Visibility = item.Key == page ? Visibility.Visible : Visibility.Collapsed;
        var selected = page switch { "updates" => UpdatesNavigation, "telegram" => TelegramNavigation, "settings" => SettingsNavigation, _ => AccountsNavigation };
        if (selected.IsChecked != true) selected.IsChecked = true;
        if (started || smoke) _ = telegramPage.SetActiveAsync(IsVisible && page == "telegram");
        if (!smoke && persist) { settings.LastPage = page; try { settings.Save(); } catch (Exception ex) { logger.Error("保存导航状态失败", ex); } }
    }
    public void ShowPage(string page = "")
    {
        if (exiting) return;
        // Tray / second-instance activation must return to the pending dialog,
        // not bring its disabled owner forward or navigate behind it.
        var dialog = ComponentDispatcher.IsThreadModal
            ? OwnedWindows.OfType<Window>().LastOrDefault(item => item.IsVisible && item.IsEnabled) : null;
        if (dialog is not null)
        {
            Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (dialog.WindowState == WindowState.Minimized) dialog.WindowState = WindowState.Normal;
            dialog.Activate(); return;
        }
        if (page != "") SelectPage(page);
        Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate();
    }
    public async Task CheckUpdatesAsync(bool notify)
    {
        if (exiting || smoke || !Updates.CanRefresh) return;
        await Updates.RefreshCommand.ExecuteAsync(null);
        if (!exiting && notify && Updates.IsUpdateReady && updateState.GetLastNotifiedTargetVersion() != Updates.TargetVersion)
        {
            tray?.ShowQuotaToast("Codex 更新已准备好", $"{Updates.CurrentVersion} → {Updates.TargetVersion}", false);
            updateState.SetLastNotifiedTargetVersion(Updates.TargetVersion);
        }
    }
    public async Task<IDisposable> AcquireHostOperationAsync(CancellationToken token = default)
    {
        if (hostMutation || exiting || manager.RecoveryBlocked) throw new InvalidOperationException("当前无法执行 Codex 更新或重启，请等待操作结束或先处理恢复状态。");
        hostMutation = true; accountPage.IsEnabled = false; HostStatus.Text = "正在等待账号操作结束…";
        try
        {
            var lease = await manager.AcquireHostOperationAsync(token);
            if (manager.RecoveryBlocked) { lease.Dispose(); throw new InvalidOperationException("账号进入恢复状态，暂不能更新或重启。"); }
            HostStatus.Text = "正在执行 Codex 操作，账号写操作暂停";
            return new HostLease(lease, () => Dispatcher.Invoke(() => { hostMutation = false; accountPage.IsEnabled = true; HostStatus.Text = "已就绪"; }));
        }
        catch { hostMutation = false; accountPage.IsEnabled = true; throw; }
    }
    private async Task RestartAsync()
    {
        if (smoke || exiting || hostMutation) return;
        try
        {
            using var lease = await AcquireHostOperationAsync(closing.Token);
            var result = await Task.Run(() => CodexDesktopRestarter.Restart(
                () => Dispatcher.Invoke(ConfirmRestart),
                message => logger.Info(message), closing.Token));
            if (!exiting && !result.Success && (!result.Cancelled || result.OutcomeUnknown))
                Dialog.Show(this, result.Message, result.OutcomeUnknown ? "Codex 启动状态待确认" : "启动 / 重启 Codex", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) { logger.Error("重启失败", ex); if (!exiting) Dialog.Show(this, SafeLogger.Redact(ex.Message), "重启失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    internal bool ConfirmRestart()
    {
        if (exiting) return false;
        // A tray-originated confirmation also needs a visible owner.
        ShowPage();
        HostStatus.Text = "等待重启确认，请在弹窗中选择“是”或“否”";
        logger.Info("重启确认框已显示，等待用户选择；再次打开工具箱将激活确认框。");
        var confirmed = Dialog.Show(this, "Codex 正在运行。确定关闭并重新打开吗？正在执行的任务会中断。", "重启 Codex",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        logger.Info($"重启确认框已关闭；confirmed={confirmed}; exiting={exiting}");
        if (!exiting) HostStatus.Text = "正在执行 Codex 操作，账号写操作暂停";
        return !exiting && confirmed;
    }
    private FrameworkElement CreateSettingsPage()
    {
        var stack = new StackPanel { Margin = new Thickness(28), MaxWidth = 800, HorizontalAlignment = HorizontalAlignment.Left };
        stack.Children.Add(new TextBlock { Text = "设置", FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 22) });
        var start = new CheckBox { Content = "登录 Windows 后静默驻留托盘", IsChecked = !smoke && startup.IsEnabled, Margin = new Thickness(0, 0, 0, 20) };
        start.Click += async (_, _) => { if (smoke) return; try { await manager.SetStartWithWindowsAsync(start.IsChecked == true, closing.Token); start.IsChecked = startup.IsEnabled; } catch (Exception ex) { start.IsChecked = startup.IsEnabled; Dialog.Show(ex.Message, "开机自启", MessageBoxButton.OK, MessageBoxImage.Warning); } };
        start.IsVisibleChanged += (_, _) => { if (start.IsVisible && !smoke) start.IsChecked = startup.IsEnabled; };
        stack.Children.Add(start);
        var accountSettings = new Button { Content = "账号与临期重置券设置", Style = (Style)FindResource("CommonButton"), HorizontalAlignment = HorizontalAlignment.Left };
        accountSettings.Click += (_, _) => Accounts.SettingsCommand.Execute(null); stack.Children.Add(accountSettings);
        stack.Children.Add(new TextBlock { Text = "Telegram 数据目录", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 28, 0, 8) });
        var state = new TextBox { Text = settings.TelegramStateDirectory, MinWidth = 450, Padding = new Thickness(10, 8, 10, 8) }; stack.Children.Add(state);
        stack.Children.Add(new TextBlock { Text = "可选择原通知工具的数据目录继续使用既有绑定与加密凭据。更改目录不会移动数据，也不会安装 Hook。", TextWrapping = TextWrapping.Wrap,
            Foreground = System.Windows.Media.Brushes.DimGray, Margin = new Thickness(0, 8, 0, 14) });
        var save = new Button { Content = "使用此目录", Style = (Style)FindResource("CommonButton"), HorizontalAlignment = HorizontalAlignment.Left };
        save.Click += (_, _) =>
        {
            if (smoke || !Telegram.CanEdit) return;
            try
            {
                var directory = Path.GetFullPath(state.Text.Trim()); var candidate = new StateStore(directory); candidate.Read();
                var nextModel = CreateTelegram(directory); var nextPage = new CodexTelegramNotifier.ModulePage(nextModel);
                var previousDirectory = settings.TelegramStateDirectory;
                try { settings.TelegramStateDirectory = directory; settings.Save(); }
                catch { settings.TelegramStateDirectory = previousDirectory; nextPage.Dispose(); throw; }
                telegramPage.Dispose(); PagesHost.Children.Remove(telegramPage);
                Telegram = nextModel; telegramPage = nextPage; AddPage("telegram", telegramPage); SelectPage("settings");
                HostStatus.Text = "Telegram 数据目录已更新";
            }
            catch { HostStatus.Text = "目录未切换，请检查路径和配置。"; }
        };
        stack.Children.Add(save);
        stack.Children.Add(new TextBlock { Text = "Telegram 推送开关独立于管理界面。退出工具箱停止账户与更新调度；已接入的完成通知继续由独立入口处理。", TextWrapping = TextWrapping.Wrap,
            Foreground = System.Windows.Media.Brushes.DimGray, Margin = new Thickness(0, 28, 0, 0) });
        return new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        e.Cancel = true;
        if (manager.MinimizeToTray) Hide(); else exit();
    }
    public async Task StopAsync()
    {
        if (exiting) return; exiting = true; closing.Cancel(); updateTimer.Stop();
        // Closing a pending confirmation is a refusal. Do this before waiting
        // for the transaction gate held by the operation displaying it.
        foreach (var dialog in OwnedWindows.OfType<Dialog>().ToArray()) dialog.Close();
        IsEnabled = false; tray?.Dispose(); tray = null;
        if (scheduler is not null) scheduler.UseCompleted -= OnAutomaticResetCompleted;
        Accounts.CancelOperations(); telegramPage.Dispose(); SystemEvents.PowerModeChanged -= PowerModeChanged;
        if (scheduler is not null) await scheduler.StopAsync();
        await manager.WaitForResetCreditOperationAsync();
        if (initialization is not null) await initialization;
        if (Updates.InstallCommand.ExecutionTask is { } install) await install;
        using (await manager.AcquireHostOperationAsync()) { }
        scheduler?.Dispose(); Accounts.Dispose(); http.Dispose(); AllowClose = true;
    }
    private sealed class HostLease(IDisposable lease, Action release) : IDisposable
    {
        private IDisposable? current = lease;
        public void Dispose() { var owned = Interlocked.Exchange(ref current, null); if (owned is null) return; owned.Dispose(); release(); }
    }
    private sealed class ForwardToast(ShellWindow window) : IQuotaToastNotifier
    {
        public void ShowQuotaToast(string title, string message, bool isWarning) => window.tray?.ShowQuotaToast(title, message, isWarning);
    }
    private sealed class HttpClientHolder(System.Net.Http.HttpMessageHandler? handler) : IDisposable
    {
        public System.Net.Http.HttpClient Client { get; } = handler is null ? new() : new(handler); public void Dispose() => Client.Dispose();
    }
}
