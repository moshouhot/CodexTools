using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using FileDialog = Microsoft.Win32.FileDialog;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = CodexAccountManager.Views.StyledDialogWindow;

using CodexAccountManager.Models;
using CodexAccountManager.Services;
using CodexAccountManager.Views;

namespace CodexAccountManager.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AccountManager _manager;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _relativeTimeTimer;
    private readonly DispatcherTimer _automaticRefreshTimer;
    private readonly RateLimitQuotaAlertTracker _quotaAlertTracker = new();
    private readonly Dictionary<string, (StyledDialogWindow Dialog, int CascadeIndex)> _activeAccountAlerts = new(StringComparer.OrdinalIgnoreCase);
    private readonly IQuotaToastNotifier? _toastNotifier;
    private CancellationTokenSource? _operationCancellation;
    private CancellationTokenSource? _backgroundRefreshCancellation;
    private bool _isBusy;
    private bool _isBackgroundRefreshing;
    private string _busyText = string.Empty;
    private string _statusText = "正在初始化…";
    private string? _noticeText;
    private int _automaticFailureCount;
    private bool _disposed;

    private readonly Dictionary<string, QuotaEstimateViewModel> _estimates = new();
    private readonly CancellationTokenSource _estimateLifetime = new();
    private readonly QuotaEstimateService? _estimateService;
    private bool _estimating;
    private bool _estimatePending;
    private DateTimeOffset _nextPriceCheck;

    public MainViewModel(AccountManager manager, IQuotaToastNotifier? toastNotifier = null,
        System.Net.Http.HttpClient? pricingClient = null)
    {
        _manager = manager;
        if (pricingClient != null) _estimateService = new(manager.Paths, pricingClient);
        _toastNotifier = toastNotifier;
        _dispatcher = WpfApplication.Current.Dispatcher;
        _relativeTimeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _relativeTimeTimer.Tick += OnRelativeTimeTimerTick;
        _relativeTimeTimer.Start();
        _automaticRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _automaticRefreshTimer.Tick += OnAutomaticRefreshTimerTick;
        Accounts = [];
        RefreshCommand = new AsyncRelayCommand(RefreshRatesAsync, () => CanRefresh);
        AddLoginCommand = new AsyncRelayCommand(() => OpenLoginAsync(null), () => !IsBusy && !IsBackgroundRefreshing);
        SettingsCommand = new RelayCommand(OpenSettings, () => !IsBusy);
        ExportAccountsCommand = new AsyncRelayCommand(ExportAccountsAsync, () => !IsBusy);
        ImportAccountsCommand = new AsyncRelayCommand(ImportAccountsAsync, () => !IsBusy);
        RecheckRecoveryCommand = new AsyncRelayCommand(RecheckRecoveryAsync, () => !IsBusy && HasRecovery);
        RestoreRecoveryCommand = new AsyncRelayCommand(RestoreRecoveryAsync, () => !IsBusy && CanRestoreRecovery);
        AbandonRecoveryCommand = new AsyncRelayCommand(AbandonRecoveryAsync, () => !IsBusy && CanAbandonRecovery);
        OpenDataFolderCommand = new RelayCommand(() => OpenFolder(_manager.Paths.DataRoot));
        _manager.AccountsChanged += OnAccountsChanged;
    }

    public ObservableCollection<AccountCardViewModel> Accounts { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand AddLoginCommand { get; }
    public RelayCommand SettingsCommand { get; }
    public AsyncRelayCommand ExportAccountsCommand { get; }
    public AsyncRelayCommand ImportAccountsCommand { get; }
    public AsyncRelayCommand RecheckRecoveryCommand { get; }
    public AsyncRelayCommand RestoreRecoveryCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public Window? OwnerWindow { get; set; }

    public bool IsBusy => _isBusy;
    public bool IsBackgroundRefreshing => _isBackgroundRefreshing;
    public string BusyText => _busyText;
    public string StatusText => _statusText;
    public string? NoticeText => _noticeText;
    public bool HasNotice => !string.IsNullOrWhiteSpace(_noticeText);
    public bool HasRecovery => _manager.RecoveryNotice is not null;
    public bool CanRestoreRecovery => _manager.CanRestorePreviousRecovery;
    public string CurrentDefaultDisplay =>
        _manager.CurrentDefaultEmail is { Length: > 0 } email ? email : "尚未检测到支持的当前默认账号";
    public string CliDisplay => _manager.CliInfo.IsAvailable
        ? $"Codex CLI {(_manager.CliInfo.Version ?? "已检测")}" 
        : "未检测到 Codex CLI";
    public string EmptyStateText => _manager.CurrentAuthError is { Length: > 0 } error
        ? error
        : "账号库为空。点击“登录新账号”，或先在 Codex 中完成登录。";
    public bool HasAccounts => Accounts.Count > 0;
    public bool CanRefresh => !IsBusy && !IsBackgroundRefreshing && Accounts.Count > 0;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        SetBusy(true, "正在读取本地账号库…");
        var startBackgroundRefresh = false;
        try
        {
            await _manager.InitializeAsync(cancellationToken);
            SeedQuotaAlertBaselines();
            RefreshCards();
            _statusText = "已就绪 · 先显示缓存，过期数据将在后台更新";
            _noticeText = BuildNotice();
            startBackgroundRefresh = _manager.CliInfo.IsAvailable && Accounts.Count > 0;
        }
        catch (Exception ex)
        {
            _statusText = "初始化失败";
            _noticeText = SafeLogger.Redact(ex.Message);
        }
        finally
        {
            SetBusy(false, string.Empty);
        }

        if (startBackgroundRefresh)
        {
            if (_manager.HasExpiredRateLimitCache())
                StartBackgroundRefresh();
            else
                ScheduleAutomaticRefresh();
        }
        OnPropertyChanged(string.Empty);
        RaiseCommandStates();
    }

    private async Task RefreshRatesAsync()
    {
        if (IsBusy || IsBackgroundRefreshing) return;
        StopAutomaticRefreshTimer();
        SetBusy(true, "准备刷新额度…");
        _operationCancellation = new CancellationTokenSource();
        var progress = new Progress<RefreshProgress>(value =>
        {
            _busyText = value.Message;
            _statusText = value.IsComplete ? value.Message : $"{value.Completed}/{value.Total} · {value.Message}";
            OnPropertyChanged(nameof(BusyText));
            OnPropertyChanged(nameof(StatusText));
        });

        try
        {
            await _manager.RefreshAllRateLimitsAsync(
                progress,
                _operationCancellation.Token,
                forceRateLimits: true);
            RefreshCards();
            CheckQuotaAlerts();
            _automaticFailureCount = _manager.HasExpiredRateLimitQueryFailures()
                ? Math.Min(_automaticFailureCount + 1, 3)
                : 0;
        }
        catch (OperationCanceledException)
        {
            _statusText = "已取消额度刷新";
        }
        catch (CooldownException ex)
        {
            _statusText = ex.Message;
            ScheduleAutomaticRefresh(ex.Remaining + TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            _automaticFailureCount = Math.Min(_automaticFailureCount + 1, 3);
            _statusText = SafeLogger.Redact(ex.Message);
            ShowMessage(_statusText, "刷新额度失败", MessageBoxImage.Warning);
        }
        finally
        {
            _operationCancellation.Dispose();
            _operationCancellation = null;
            SetBusy(false, string.Empty);
            OnPropertyChanged(nameof(StatusText));
            if (!_disposed && OwnerWindow?.IsVisible == true && !_automaticRefreshTimer.IsEnabled)
                ScheduleAutomaticRefresh(GetFailureRetryDelay());
        }
    }

    private void ScheduleAutomaticRefresh(TimeSpan? overrideDelay = null)
    {
        StopAutomaticRefreshTimer();
        if (_disposed || OwnerWindow?.IsVisible != true || !_manager.CliInfo.IsAvailable || Accounts.Count == 0)
            return;

        var delay = overrideDelay;
        if (delay is null)
        {
            var due = _manager.GetNextRateLimitRefreshUtc();
            if (due is null) return;
            delay = due.Value - DateTimeOffset.UtcNow;
        }

        if (delay < TimeSpan.FromSeconds(1))
            delay = TimeSpan.FromSeconds(1);
        _automaticRefreshTimer.Interval = delay.Value;
        _automaticRefreshTimer.Start();
    }

    private void StopAutomaticRefreshTimer() => _automaticRefreshTimer.Stop();

    private void OnAutomaticRefreshTimerTick(object? sender, EventArgs e)
    {
        StopAutomaticRefreshTimer();
        if (_disposed || OwnerWindow?.IsVisible != true) return;
        if (IsBusy || IsBackgroundRefreshing)
        {
            ScheduleAutomaticRefresh(TimeSpan.FromSeconds(5));
            return;
        }

        if (_manager.HasExpiredRateLimitCache())
            StartBackgroundRefresh();
        else
            ScheduleAutomaticRefresh();
    }

    public void OnMainWindowHidden()
    {
        StopAutomaticRefreshTimer();
        CancelOperations();
    }

    public void OnMainWindowShown()
    {
        if (_disposed || OwnerWindow?.IsVisible != true) return;
        if (!IsBusy && !IsBackgroundRefreshing && Accounts.Count > 0 && _manager.HasExpiredRateLimitCache())
            StartBackgroundRefresh();
        else
            ScheduleAutomaticRefresh();
    }

    private TimeSpan? GetFailureRetryDelay()
    {
        if (_manager.RateLimitBlockedUntilUtc is { } blockedUntil && blockedUntil > DateTimeOffset.UtcNow)
            return blockedUntil - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
        if (!_manager.HasExpiredRateLimitQueryFailures()) return null;

        return _automaticFailureCount switch
        {
            <= 1 => TimeSpan.FromMinutes(1),
            2 => TimeSpan.FromMinutes(5),
            _ => TimeSpan.FromMinutes(15),
        };
    }

    private void StartBackgroundRefresh()
    {
        if (_disposed || _isBackgroundRefreshing || IsBusy || OwnerWindow?.IsVisible != true) return;

        StopAutomaticRefreshTimer();
        _isBackgroundRefreshing = true;
        var cancellationSource = new CancellationTokenSource();
        _backgroundRefreshCancellation = cancellationSource;
        _busyText = "正在后台检查过期缓存…";
        _statusText = "正在后台更新过期缓存…";
        OnPropertyChanged(nameof(IsBackgroundRefreshing));
        OnPropertyChanged(nameof(BusyText));
        OnPropertyChanged(nameof(StatusText));
        RaiseCommandStates();
        _ = RefreshExpiredCacheAsync(cancellationSource);
    }

    private async Task RefreshExpiredCacheAsync(CancellationTokenSource cancellationSource)
    {
        var cancellationToken = cancellationSource.Token;
        TimeSpan? retryDelay = null;
        var progress = new Progress<RefreshProgress>(value =>
        {
            if (_disposed) return;
            _busyText = value.Message;
            _statusText = value.IsComplete ? value.Message : $"后台 {value.Completed}/{value.Total} · {value.Message}";
            OnPropertyChanged(nameof(BusyText));
            OnPropertyChanged(nameof(StatusText));
        });

        try
        {
            await _manager.RefreshAllRateLimitsAsync(progress, cancellationToken);
            if (!_disposed)
            {
                RefreshCards();
                CheckQuotaAlerts();
                if (_manager.HasExpiredRateLimitQueryFailures())
                {
                    _automaticFailureCount = Math.Min(_automaticFailureCount + 1, 3);
                    retryDelay = GetFailureRetryDelay();
                    _statusText = "后台更新部分失败，稍后自动重试";
                }
                else
                {
                    _automaticFailureCount = 0;
                    _statusText = "已就绪 · 过期缓存已后台更新";
                }
                OnPropertyChanged(nameof(StatusText));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Closing the main window cancels the background refresh silently.
        }
        catch (CooldownException ex)
        {
            retryDelay = ex.Remaining + TimeSpan.FromSeconds(2);
            if (!_disposed)
            {
                _statusText = $"已使用本地缓存 · {ex.Message}";
                OnPropertyChanged(nameof(StatusText));
            }
        }
        catch (Exception ex)
        {
            _automaticFailureCount = Math.Min(_automaticFailureCount + 1, 3);
            retryDelay = GetFailureRetryDelay() ?? TimeSpan.FromMinutes(1);
            if (!_disposed)
            {
                _statusText = $"后台更新失败 · {SafeLogger.Redact(ex.Message)}";
                OnPropertyChanged(nameof(StatusText));
            }
        }
        finally
        {
            if (ReferenceEquals(_backgroundRefreshCancellation, cancellationSource))
            {
                _backgroundRefreshCancellation = null;
                _isBackgroundRefreshing = false;
                _busyText = string.Empty;
                if (!_disposed)
                {
                    OnPropertyChanged(nameof(IsBackgroundRefreshing));
                    OnPropertyChanged(nameof(BusyText));
                    RaiseCommandStates();
                }
                cancellationSource.Dispose();
                if (!_disposed && OwnerWindow?.IsVisible == true)
                    ScheduleAutomaticRefresh(retryDelay);
            }
        }
    }

    private Task OpenLoginAsync(string? expectedEmail)
    {
        if (IsBusy || IsBackgroundRefreshing || OwnerWindow is null) return Task.CompletedTask;
        var window = new LoginWindow(_manager, expectedEmail)
        {
            Owner = OwnerWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var result = window.ShowDialog();
        if (result == true)
        {
            RefreshCards();
            _statusText = string.IsNullOrWhiteSpace(expectedEmail)
                ? "新账号已加入账号库，当前默认账号未改变。"
                : "重新登录完成，账号库已更新。";
            OnPropertyChanged(nameof(StatusText));
        }
        return Task.CompletedTask;
    }

    private async Task HandleSwitchAsync(object? parameter)
    {
        if (parameter is not AccountCardViewModel card || IsBusy || IsBackgroundRefreshing) return;
        card.SetBusy(true);
        try
        {
            var outcome = await _manager.SwitchAccountAsync(card.Email);
            RefreshCards();
            ShowMessage(outcome.Message, outcome.Success ? "账号切换" : "切换失败", outcome.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (CriticalRecoveryException ex)
        {
            RefreshCards();
            ShowMessage(ex.Message, "严重恢复错误", MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            ShowMessage(SafeLogger.Redact(ex.Message), "切换失败", MessageBoxImage.Warning);
        }
        finally
        {
            card.SetBusy(false);
            RefreshCards();
        }
    }

    private async Task HandleReloginAsync(object? parameter)
    {
        if (parameter is not AccountCardViewModel card || IsBusy || IsBackgroundRefreshing) return;
        await OpenLoginAsync(card.Email);
    }

    private void OpenDetails(AccountCardViewModel card)
    {
        if (OwnerWindow is null) return;
        var window = new UsageWindow(_manager, card.Email, card.Estimate)
        {
            Owner = OwnerWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        window.ShowDialog();
        RefreshCards();
    }

    private void OpenResetCreditsWindow(AccountCardViewModel card)
    {
        if (_disposed || OwnerWindow is null || IsBusy || IsBackgroundRefreshing) return;
        StopAutomaticRefreshTimer();
        SetBusy(true, "正在查看重置券…");
        try
        {
            var window = new ResetCreditsWindow(_manager, card.Email)
            {
                Owner = OwnerWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            window.ShowDialog();
        }
        finally
        {
            if (!_disposed)
            {
                SetBusy(false, string.Empty);
                RefreshCards();
                ScheduleAutomaticRefresh(GetFailureRetryDelay());
            }
        }
    }

    private async Task RecheckRecoveryAsync()
    {
        if (IsBusy) return;
        SetBusy(true, "正在重新检查恢复事务…");
        try
        {
            await _manager.RecheckRecoveryAsync();
            _statusText = _manager.RecoveryBlocked
                ? "恢复事务仍未解决，后续切换继续锁定。"
                : "恢复事务已安全处理。";
            RefreshCards();
        }
        catch (Exception ex)
        {
            _statusText = SafeLogger.Redact(ex.Message);
            ShowMessage(_statusText, "恢复检查失败", MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false, string.Empty);
            OnPropertyChanged(nameof(StatusText));
        }
    }

    private async Task RestoreRecoveryAsync()
    {
        if (IsBusy || !CanRestoreRecovery || OwnerWindow is null) return;
        var confirm = WpfMessageBox.Show(
            OwnerWindow,
            "将使用已校验的切换前 auth.json 备份恢复真实默认账号。是否继续？",
            "恢复切换前账号",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        SetBusy(true, "正在安全恢复切换前账号…");
        try
        {
            _statusText = await _manager.RestorePreviousRecoveryAsync();
            RefreshCards();
        }
        catch (Exception ex)
        {
            _statusText = SafeLogger.Redact(ex.Message);
            ShowMessage(_statusText, "恢复失败", MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, string.Empty);
            OnPropertyChanged(nameof(StatusText));
        }
    }

    private void OpenSettings() => OpenSettingsCore(OwnerWindow);

    private async Task ExportAccountsAsync()
    {
        if (OwnerWindow is null) return;
        var dialog = new SaveFileDialog
        {
            Title = "导出账号",
            Filter = "Zip 压缩包 (*.zip)|*.zip",
            FileName = $"codex-accounts-{DateTime.Now:yyyyMMdd-HHmm}.zip",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;

        SetBusy(true, "正在导出账号…");
        try
        {
            var result = await _manager.Transfer.ExportAsync(dialog.FileName);
            ShowMessage(
                $"已导出 {result.AccountCount} 个账号（含 {result.CacheCount} 份额度缓存）到：\n{SafeLogger.Redact(result.ZipPath)}\n\n注意：压缩包含明文登录令牌，请妥善保管。",
                "导出成功",
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowMessage(SafeLogger.Redact(ex.Message), "导出失败", MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, string.Empty);
        }
    }

    private async Task ImportAccountsAsync()
    {
        if (OwnerWindow is null) return;
        var dialog = new OpenFileDialog
        {
            Title = "导入账号",
            Filter = "Zip 压缩包 (*.zip)|*.zip",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;

        var confirm = WpfMessageBox.Show(
            OwnerWindow,
            "导入将把压缩包内的账号加入本机账号库：\n\n· 新邮箱账号直接加入\n· 同邮箱账号将被压缩包内版本覆盖\n\n继续导入？",
            "导入账号",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        SetBusy(true, "正在导入账号…");
        try
        {
            var result = await _manager.Transfer.ImportAsync(dialog.FileName);
            await _manager.ReloadCachesAsync();
            var parts = new List<string> { $"新增 {result.Added}", $"更新 {result.Updated}" };
            if (result.Skipped > 0) parts.Add($"跳过无效 {result.Skipped}");
            parts.Add($"缓存 {result.CacheCount}");
            ShowMessage($"导入完成：{string.Join(" · ", parts)}。", "导入成功", MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowMessage(SafeLogger.Redact(ex.Message), "导入失败", MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, string.Empty);
        }
    }

    public void OpenSettingsFromTray() =>
        OpenSettingsCore(OwnerWindow?.IsVisible == true ? OwnerWindow : null);

    public void ShowMainWindow()
    {
        if (OwnerWindow is null) return;
        if (!OwnerWindow.IsVisible) OwnerWindow.Show();
        if (OwnerWindow.WindowState == WindowState.Minimized)
            OwnerWindow.WindowState = WindowState.Normal;
        OwnerWindow.Activate();
        OnMainWindowShown();
    }

    private void OpenSettingsCore(Window? owner)
    {
        if (OwnerWindow is null) return;
        var window = new SettingsWindow(_manager)
        {
            Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        window.ShowDialog();
        OnPropertyChanged(nameof(CliDisplay));
        OnPropertyChanged(nameof(NoticeText));
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(HasRecovery));
        OnPropertyChanged(nameof(CanRestoreRecovery));
        OnPropertyChanged(nameof(CanAbandonRecovery));
    }

    private void RefreshCards()
    {
        var current = _manager.CurrentDefaultEmail;
        // Fixed ordering (see AccountOrdering): switching must not reorder
        // the list; the current account is highlighted via IsCurrent only.
        var ordered = AccountOrdering.OrderFixed(_manager.Accounts).ToList();

        Accounts.Clear();
        foreach (var account in ordered)
        {
            if (!_estimates.TryGetValue(account.NormalizedEmail, out var estimate))
                _estimates[account.NormalizedEmail] = estimate = new();
            var card = new AccountCardViewModel(account, estimate);
            card.RefreshFrom(account, account.NormalizedEmail == current);
            card.SetRecoveryBlocked(_manager.RecoveryBlocked);
            card.DetailsRequested += (_, _) => OpenDetails(card);
            card.ResetCreditsRequested += (_, _) => OpenResetCreditsWindow(card);
            card.SwitchRequested += HandleSwitchAsync;
            card.ReloginRequested += HandleReloginAsync;
            card.SetCredentialState(_manager.GetCredentialState(account.NormalizedEmail),
                _manager.GetCredentialCandidates(account.NormalizedEmail));
            card.CredentialActionRequested += HandleCredentialActionAsync;
            Accounts.Add(card);
        }

        _noticeText = BuildNotice();
        OnPropertyChanged(nameof(CurrentDefaultDisplay));
        OnPropertyChanged(nameof(EmptyStateText));
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(NoticeText));
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(HasRecovery));
        OnPropertyChanged(nameof(CanRestoreRecovery));
        OnPropertyChanged(nameof(CanAbandonRecovery));
        OnPropertyChanged(nameof(CliDisplay));
        RaiseCommandStates();
        RefreshEstimates();
    }

    // Coalesce refresh notifications. The account/installation gate never waits for a price download.
    private async void RefreshEstimates()
    {
        if (_estimateService == null || _disposed) return;
        _nextPriceCheck = DateTimeOffset.UtcNow.AddMinutes(30);
        _estimatePending = true;
        if (_estimating) return;
        _estimating = true;
        var ct = _estimateLifetime.Token;
        try
        {
            while (_estimatePending && !ct.IsCancellationRequested)
            {
                _estimatePending = false;
                var accounts = Accounts.Select(card => card.Account).ToArray();
                var results = await Task.Run(() => _estimateService.RefreshAsync(accounts, DateTimeOffset.UtcNow, ct), ct);
                if (_estimatePending || ct.IsCancellationRequested) continue;
                foreach (var account in accounts)
                    _estimates[account.NormalizedEmail].Update(account, results.GetValueOrDefault(account));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _manager.Logger.Error("更新 API 等值预估失败", ex);
        }
        finally { _estimating = false; }
    }

    private string? BuildNotice()
    {
        if (_manager.RecoveryNotice is { } recovery)
        {
            var level = recovery.IsSevere ? "严重恢复状态：" : "恢复事务待处理：";
            return $"{level}{recovery.StatusMessage} 恢复目录：{_manager.Paths.RecoveryDirectory}";
        }
        if (_manager.CurrentAuthError is { Length: > 0 } currentError)
            return currentError;
        if (!_manager.CliInfo.IsAvailable)
            return "未检测到 Codex CLI：本地账号浏览与切换仍可用，额度/用量/登录功能已禁用。";
        return null;
    }

    private void OnAccountsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (_dispatcher.CheckAccess())
        {
            RefreshCards();
            if (!_isBackgroundRefreshing) ScheduleAutomaticRefresh();
        }
        else _ = _dispatcher.InvokeAsync(() =>
        {
            RefreshCards();
            if (!_isBackgroundRefreshing) ScheduleAutomaticRefresh();
        });
    }

    private void OnRelativeTimeTimerTick(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (_estimateService != null && DateTimeOffset.UtcNow >= _nextPriceCheck) RefreshEstimates();
        foreach (var card in Accounts)
            card.RefreshTimeDisplays();
    }

    public void CancelOperations()
    {
        try { _operationCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        try { _backgroundRefreshCancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void SetBusy(bool busy, string text)
    {
        _isBusy = busy;
        _busyText = text;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(BusyText));
        OnPropertyChanged(nameof(CanRefresh));
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        RefreshCommand.RaiseCanExecuteChanged();
        AddLoginCommand.RaiseCanExecuteChanged();
        SettingsCommand.RaiseCanExecuteChanged();
        RecheckRecoveryCommand.RaiseCanExecuteChanged();
        RestoreRecoveryCommand.RaiseCanExecuteChanged();
        AbandonRecoveryCommand.RaiseCanExecuteChanged();
        foreach (var card in Accounts)
        {
            card.SetResetCreditsBlocked(IsBusy || IsBackgroundRefreshing);
            card.SetCredentialOperationsBlocked(IsBusy || IsBackgroundRefreshing);
        }
    }

    private void SeedQuotaAlertBaselines()
    {
        foreach (var account in _manager.Accounts)
        {
            var rateLimits = account.Cache?.RateLimits;
            var window5h = rateLimits?.Find5HourWindow();
            var windowWeek = rateLimits?.FindWeeklyWindow();
            _quotaAlertTracker.SeedBaseline(account.Email, "5h", window5h?.RemainingPercent);
            _quotaAlertTracker.SeedBaseline(account.Email, "周", windowWeek?.RemainingPercent);
        }
    }

    internal void CheckQuotaAlerts()
    {
        var depleted5hByAccount = new Dictionary<AccountRecord, RateLimitWindow>();
        var increasedByAccount = new Dictionary<AccountRecord, List<QuotaWindowTransition>>();
        var affectedAccounts = new List<AccountRecord>();
        var seenAccounts = new HashSet<AccountRecord>();

        foreach (var account in _manager.Accounts)
        {
            var rateLimits = account.Cache?.RateLimits;
            if (rateLimits is null) continue;

            // 1. 5小时额度检查（耗尽与恢复）
            var window5h = rateLimits.Find5HourWindow();
            if (window5h is not null)
            {
                var change = _quotaAlertTracker.CheckAndRecord(account.Email, "5h", window5h.RemainingPercent);
                if (change?.IsDepleted == true)
                {
                    depleted5hByAccount[account] = window5h;
                    TrackAccount(account);
                }
                else if (change?.IsIncreased == true)
                {
                    AddIncrease(account, change);
                    TrackAccount(account);
                }
            }

            // 2. 周额度检查（恢复）
            var windowWeek = rateLimits.FindWeeklyWindow();
            if (windowWeek is not null)
            {
                var change = _quotaAlertTracker.CheckAndRecord(account.Email, "周", windowWeek.RemainingPercent);
                if (change?.IsIncreased == true)
                {
                    AddIncrease(account, change);
                    TrackAccount(account);
                }
            }
        }

        // 每个账号独立弹窗（同账号新弹窗替换旧弹窗）+ 系统 Toast 通知（含系统提示音）
        foreach (var account in affectedAccounts)
        {
            var isCurrent = string.Equals(account.NormalizedEmail, _manager.CurrentDefaultEmail, StringComparison.OrdinalIgnoreCase);
            var currentLabel = isCurrent ? "（当前默认账号）" : string.Empty;
            var hasDepleted = depleted5hByAccount.TryGetValue(account, out var depletedWindow);
            var hasIncreased = increasedByAccount.TryGetValue(account, out var increases);

            if (hasDepleted && hasIncreased && depletedWindow is not null && increases is not null)
            {
                var resetText = depletedWindow.ResetsAt.HasValue
                    ? $"预计重置：{AccountCardViewModel.FormatResetText(depletedWindow)}"
                    : AccountCardViewModel.FormatResetText(depletedWindow);
                var lines = new List<string>
                {
                    $"账号【{account.Email}】{currentLabel}的 5 小时额度已耗尽（剩余 0%）。",
                    string.Empty,
                    resetText,
                    string.Empty,
                    "同时检测到以下额度已恢复：",
                };
                AppendIncreaseLines(lines, increases);
                var message = string.Join("\n", lines);
                ShowAccountAlert(account.NormalizedEmail, message, "5小时额度已耗尽", MessageBoxImage.Warning);
                ShowQuotaToast("5小时额度已耗尽", message, isWarning: true);
            }
            else if (hasDepleted && depletedWindow is not null)
            {
                var resetText = depletedWindow.ResetsAt.HasValue
                    ? $"预计重置：{AccountCardViewModel.FormatResetText(depletedWindow)}"
                    : AccountCardViewModel.FormatResetText(depletedWindow);
                var message = $"账号【{account.Email}】{currentLabel}的 5 小时额度已耗尽（剩余 0%）。\n\n{resetText}";
                ShowAccountAlert(account.NormalizedEmail, message, "5小时额度已耗尽", MessageBoxImage.Warning);
                ShowQuotaToast("5小时额度已耗尽", message, isWarning: true);
            }
            else if (hasIncreased && increases is not null)
            {
                var lines = new List<string> { $"账号【{account.Email}】{currentLabel}的额度已恢复：" };
                AppendIncreaseLines(lines, increases);
                var message = string.Join("\n", lines);
                ShowAccountAlert(account.NormalizedEmail, message, "额度已恢复", MessageBoxImage.Information);
                ShowQuotaToast("额度已恢复", message, isWarning: false);
            }
        }

        void TrackAccount(AccountRecord account)
        {
            if (seenAccounts.Add(account))
                affectedAccounts.Add(account);
        }

        void AddIncrease(AccountRecord account, QuotaWindowTransition change)
        {
            if (!increasedByAccount.TryGetValue(account, out var list))
            {
                list = [];
                increasedByAccount[account] = list;
            }
            list.Add(change);
        }

        static void AppendIncreaseLines(List<string> lines, List<QuotaWindowTransition> changes)
        {
            foreach (var change in changes)
            {
                var label = change.WindowLabel == "5h" ? "5小时额度" : "周额度";
                var diff = change.CurrentRemaining - change.PreviousRemaining;
                lines.Add($"· {label}：{change.PreviousRemaining}% → {change.CurrentRemaining}%（+{diff}%）");
            }
        }
    }

    private void ShowQuotaToast(string title, string message, bool isWarning)
    {
        try
        {
            _toastNotifier?.ShowQuotaToast(title, message, isWarning);
        }
        catch
        {
            // Toast is best-effort; the styled dialog remains the primary alert.
        }
    }

    internal int ActiveAccountAlertCount => _activeAccountAlerts.Count;

    internal StyledDialogWindow? TryGetActiveAccountAlert(string accountKey)
    {
        if (string.IsNullOrWhiteSpace(accountKey)) return null;
        return _activeAccountAlerts.TryGetValue(accountKey.Trim().ToLowerInvariant(), out var entry)
            ? entry.Dialog
            : null;
    }

    internal void ShowAccountAlert(string accountKey, string message, string title, MessageBoxImage image)
    {
        if (_disposed) return;

        if (_dispatcher.CheckAccess())
        {
            ShowAccountAlertOnUiThread(accountKey, message, title, image);
        }
        else
        {
            _ = _dispatcher.InvokeAsync(() =>
                ShowAccountAlertOnUiThread(accountKey, message, title, image));
        }
    }

    private void ShowAccountAlertOnUiThread(string accountKey, string message, string title, MessageBoxImage image)
    {
        if (_disposed) return;

        var normalizedKey = accountKey.Trim().ToLowerInvariant();
        StyledDialogWindow? existingDialog = null;
        int cascadeIndex;
        if (!string.IsNullOrEmpty(normalizedKey) &&
            _activeAccountAlerts.TryGetValue(normalizedKey, out var existing))
        {
            existingDialog = existing.Dialog;
            cascadeIndex = existing.CascadeIndex;
        }
        else
        {
            cascadeIndex = AllocateAlertCascadeIndex();
        }

        var dialog = StyledDialogWindow.ShowAlert(
            OwnerWindow,
            message,
            title,
            image,
            cascadeIndex,
            existingDialog);

        if (string.IsNullOrEmpty(normalizedKey)) return;

        _activeAccountAlerts[normalizedKey] = (dialog, cascadeIndex);
        dialog.Closed += (_, _) =>
        {
            if (_activeAccountAlerts.TryGetValue(normalizedKey, out var current) &&
                ReferenceEquals(current.Dialog, dialog))
            {
                _activeAccountAlerts.Remove(normalizedKey);
            }
        };
    }

    private int AllocateAlertCascadeIndex()
    {
        var usedSlots = _activeAccountAlerts.Values
            .Select(entry => entry.CascadeIndex)
            .ToHashSet();
        var slot = 0;
        while (usedSlots.Contains(slot))
            slot++;
        return slot;
    }

    private void CloseActiveAccountAlerts()
    {
        var dialogs = _activeAccountAlerts.Values.Select(entry => entry.Dialog).ToArray();
        _activeAccountAlerts.Clear();
        foreach (var dialog in dialogs)
        {
            try
            {
                dialog.Close();
            }
            catch (InvalidOperationException)
            {
                // Window is already closing or closed.
            }
        }
    }

    private void ShowMessage(string message, string title, MessageBoxImage image)
    {
        if (_dispatcher.CheckAccess())
        {
            WpfMessageBox.Show(OwnerWindow, message, title, MessageBoxButton.OK, image);
        }
        else
        {
            _ = _dispatcher.InvokeAsync(() =>
                WpfMessageBox.Show(OwnerWindow, message, title, MessageBoxButton.OK, image));
        }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch
        {
            // The settings page reports the path even if Explorer cannot be opened.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _estimateLifetime.Cancel();
        _estimateLifetime.Dispose();
        _relativeTimeTimer.Stop();
        _relativeTimeTimer.Tick -= OnRelativeTimeTimerTick;
        StopAutomaticRefreshTimer();
        _automaticRefreshTimer.Tick -= OnAutomaticRefreshTimerTick;
        CancelOperations();
        _manager.AccountsChanged -= OnAccountsChanged;
        if (_dispatcher.CheckAccess())
        {
            CloseActiveAccountAlerts();
        }
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            _ = _dispatcher.BeginInvoke(new Action(CloseActiveAccountAlerts));
        }
    }
}
