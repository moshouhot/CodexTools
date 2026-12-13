using CodexAccountManager.Models;
using CodexAccountManager.Services;
using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;

namespace CodexAccountManager.ViewModels;

public sealed class AccountCardViewModel : ObservableObject {
    private AccountRecord _account;
    private bool _isCurrent;
    private bool _isBusy;
    private bool _recoveryBlocked;
    private bool _resetCreditsBlocked;
    private bool _credentialOperationsBlocked;
    private CredentialCandidate? _selectedCandidate;

    public QuotaEstimateViewModel Estimate { get; }

    public AccountCardViewModel(AccountRecord account, QuotaEstimateViewModel? estimate = null) {
        Estimate = estimate ?? new();
        _account = account;
        RateLimitWindows = [];
        DetailsCommand = new RelayCommand(() => DetailsRequested?.Invoke(this, EventArgs.Empty));
        ResetCreditsCommand = new RelayCommand(() => ResetCreditsRequested?.Invoke(this, EventArgs.Empty), () => CanOpenResetCredits);
        SwitchCommand = new AsyncRelayCommand(() => SwitchRequested?.Invoke(this) ?? Task.CompletedTask, () => CanSwitch);
        ReloginCommand = new AsyncRelayCommand(() => ReloginRequested?.Invoke(this) ?? Task.CompletedTask, () => CanRelogin);
        ApplyStoredCredentialCommand = new AsyncRelayCommand(() => RequestCredentialAction("apply"), () => CanApplyStoredCredential);
        AcceptRealCredentialCommand = new AsyncRelayCommand(() => RequestCredentialAction("accept"), () => CanAcceptRealCredential);
        DismissPendingCommand = new AsyncRelayCommand(() => RequestCredentialAction("defer"), () => HasPendingCredential && !_isBusy && !_credentialOperationsBlocked);
        SaveCandidateCommand = new AsyncRelayCommand(() => RequestCredentialAction("candidate"), () => CanSaveCandidate);
        RefreshFrom(account, false);
    }

    public event EventHandler? DetailsRequested;
    public event EventHandler? ResetCreditsRequested;
    public event Func<object?, Task>? SwitchRequested;
    public event Func<object?, Task>? ReloginRequested;
    public event Func<AccountCardViewModel, string, Task>? CredentialActionRequested;
    private Task RequestCredentialAction(string action) => CredentialActionRequested?.Invoke(this, action) ?? Task.CompletedTask;
    public CredentialPendingState? Pending { get; private set; }
    public IReadOnlyList<CredentialCandidate> CredentialCandidates { get; private set; } = [];
    public bool HasCandidates => CredentialCandidates.Count > 0;
    public bool HasPendingCredential => Pending is not null || HasCandidates;
    public string PendingSummary => Pending is null ? "有未处理的凭据候选，请先选择并保存到账号库。"
        : (Pending.IsDeferred ? "已暂缓处理 · " : "凭据待处理 · ") +
          (Pending.Decision == CredentialDecision.Invalid ? "凭据无法识别，请检查或重新登录。" : "当前凭据与账号库不同，请选择保留哪一份。") +
          $" 检测于 {Pending.DetectedUtc.ToLocalTime():MM-dd HH:mm}";
    public bool CanApplyStoredCredential => IsCurrent && Pending is { Decision: not CredentialDecision.Invalid } &&
        !_recoveryBlocked && !_isBusy && !_credentialOperationsBlocked;
    public bool CanAcceptRealCredential => CanApplyStoredCredential && Pending?.RealFingerprint is not null;
    public bool CanSaveCandidate => SelectedCandidate is not null && !_recoveryBlocked && !_isBusy && !_credentialOperationsBlocked;
    public CredentialCandidate? SelectedCandidate
    {
        get => _selectedCandidate;
        set { if (SetProperty(ref _selectedCandidate, value)) SaveCandidateCommand.RaiseCanExecuteChanged(); }
    }
    public AsyncRelayCommand ApplyStoredCredentialCommand { get; }
    public AsyncRelayCommand AcceptRealCredentialCommand { get; }
    public AsyncRelayCommand DismissPendingCommand { get; }
    public AsyncRelayCommand SaveCandidateCommand { get; }

    public void SetCredentialState(CredentialPendingState? pending, IReadOnlyList<CredentialCandidate> candidates)
    {
        Pending = pending;
        CredentialCandidates = candidates;
        SelectedCandidate = candidates.FirstOrDefault();
        OnPropertyChanged(string.Empty);
        RefreshCredentialCommands();
    }
    public void SetCredentialOperationsBlocked(bool blocked)
    {
        _credentialOperationsBlocked = blocked;
        RefreshCredentialCommands();
    }
    private void RefreshCredentialCommands()
    {
        OnPropertyChanged(nameof(CanApplyStoredCredential));
        OnPropertyChanged(nameof(CanAcceptRealCredential));
        OnPropertyChanged(nameof(CanSaveCandidate));
        ApplyStoredCredentialCommand.RaiseCanExecuteChanged();
        AcceptRealCredentialCommand.RaiseCanExecuteChanged();
        DismissPendingCommand.RaiseCanExecuteChanged();
        SaveCandidateCommand.RaiseCanExecuteChanged();
    }

    public ICommand DetailsCommand { get; }
    public RelayCommand ResetCreditsCommand { get; }
    public AsyncRelayCommand SwitchCommand { get; }
    public AsyncRelayCommand ReloginCommand { get; }
    public ObservableCollection<RateLimitWindowItemViewModel> RateLimitWindows { get; }

    public AccountRecord Account => _account;
    public string Email => _account.Email;
    public string PlanDisplay => FormatPlan(_account.PlanType);
    public bool IsCurrent => _isCurrent;
    public bool IsBusy => _isBusy;
    public bool HasRateData => RateLimitWindows.Count > 0;
    public double RemainingPercent => RateLimitWindows.Count == 0 ? 0 : RateLimitWindows.Min(item => item.RemainingPercent);
    public string RemainingText => HasRateData
        ? RateLimitWindows.Count == 1
            ? RateLimitWindows[0].RemainingText
            : $"最低剩余 {RemainingPercent:0}%"
        : _account.Cache?.RateLimits is null ? "额度尚未查询" : string.Empty;
    public string ResetText => RateLimitWindows.FirstOrDefault()?.ResetText ?? "重置时间：暂无数据";
    public string StatusText => GetStatusText();
    public Brush StatusBrush => GetStatusBrush();
    public Brush CardBorderBrush => IsCurrent ? Brush("#4F8EF7") : Brush("#E5EAF2");
    public Brush ProgressBrush => RemainingPercent switch {
        >= 50 => Brush("#22A06B"),
        >= 20 => Brush("#D99A06"),
        _ => Brush("#D14343"),
    };
    public string LastUpdatedText =>
        _account.Cache?.RateLimitsUpdatedUtc is { } updated
            ? FormatRateLimitRefreshTimes(updated, _account.Cache)
            : "尚无额度缓存";
    public bool HasResetCredits => _account.Cache?.RateLimits?.RateLimitResetCredits is not null;
    public string ResetCreditsText => FormatResetCreditsText(_account.Cache?.RateLimits?.RateLimitResetCredits);
    public string ResetCreditsToolTip => FormatResetCreditsToolTip(_account.Cache?.RateLimits?.RateLimitResetCredits);
    public bool CanOpenResetCredits => !_isBusy && !_resetCreditsBlocked;
    public bool CanSwitch => !IsCurrent && !_recoveryBlocked && _account.Health != AccountHealth.NeedsLogin && !_isBusy;
    public bool CanRelogin => _account.Health == AccountHealth.NeedsLogin && !_isBusy;
    public string? ErrorText => _account.LastError;
    public bool HasError => !string.IsNullOrWhiteSpace(_account.LastError);

    public void RefreshFrom(AccountRecord account, bool isCurrent, bool isBusy = false) {
        _account = account;
        _isCurrent = isCurrent;
        _isBusy = isBusy;
        RebuildRateLimitWindows();
        OnPropertyChanged(string.Empty);
        SwitchCommand.RaiseCanExecuteChanged();
        ReloginCommand.RaiseCanExecuteChanged();
        ResetCreditsCommand.RaiseCanExecuteChanged();
        RefreshCredentialCommands();
    }

    public void RefreshTimeDisplays() {
        foreach (var window in RateLimitWindows)
            window.RefreshTimeDisplays();
        OnPropertyChanged(nameof(LastUpdatedText));
        OnPropertyChanged(nameof(ResetText));
    }

    public void SetBusy(bool busy) {
        _isBusy = busy;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanSwitch));
        OnPropertyChanged(nameof(CanRelogin));
        OnPropertyChanged(nameof(CanOpenResetCredits));
        SwitchCommand.RaiseCanExecuteChanged();
        ReloginCommand.RaiseCanExecuteChanged();
        ResetCreditsCommand.RaiseCanExecuteChanged();
        RefreshCredentialCommands();
    }

    public void SetResetCreditsBlocked(bool blocked) {
        if (_resetCreditsBlocked == blocked) return;
        _resetCreditsBlocked = blocked;
        OnPropertyChanged(nameof(CanOpenResetCredits));
        ResetCreditsCommand.RaiseCanExecuteChanged();
        RefreshCredentialCommands();
    }

    public void SetRecoveryBlocked(bool blocked) {
        if (_recoveryBlocked == blocked) return;
        _recoveryBlocked = blocked;
        OnPropertyChanged(nameof(CanSwitch));
        SwitchCommand.RaiseCanExecuteChanged();
        RefreshCredentialCommands();
    }

    private string GetStatusText() {
        if (_account.Health == AccountHealth.NeedsLogin) return "需要重新登录";
        if (_account.Health == AccountHealth.QueryFailed)
            return HasRateData ? "查询失败 · 使用旧数据" : "查询失败";
        if (_account.Cache?.RateLimits?.HasAccountQuotaExhaustion == true) return "账号/工作区额度受限";
        if (HasRateData && RemainingPercent <= 0) return "已耗尽";
        return "可用";
    }

    private Brush GetStatusBrush() {
        if (_account.Health == AccountHealth.NeedsLogin) return Brush("#D14343");
        if (_account.Health == AccountHealth.QueryFailed) return Brush("#8A94A6");
        if (_account.Cache?.RateLimits?.HasAccountQuotaExhaustion == true) return Brush("#D14343");
        if (HasRateData && RemainingPercent <= 19) return Brush("#D14343");
        if (HasRateData && RemainingPercent < 50) return Brush("#A36A00");
        return Brush("#18845B");
    }

    private void RebuildRateLimitWindows() {
        RateLimitWindows.Clear();
        var selected = new Dictionary<string, WindowCandidate>(StringComparer.Ordinal);
        foreach (var snapshot in _account.Cache?.RateLimits?.EffectiveSnapshots ?? []) {
            AddWindowCandidate(selected, snapshot, snapshot.Primary);
            AddWindowCandidate(selected, snapshot, snapshot.Secondary);
        }

        foreach (var label in WindowLabels) {
            if (selected.TryGetValue(label, out var candidate))
                RateLimitWindows.Add(new RateLimitWindowItemViewModel(label, candidate.Window));
        }
    }

    private static void AddWindowCandidate(
        Dictionary<string, WindowCandidate> selected,
        RateLimitSnapshot snapshot,
        RateLimitWindow? window) {
        if (window is null) return;
        var classification = ClassifyWindow(snapshot, window);
        if (classification is null) return;

        var candidate = new WindowCandidate(classification.Value.Label, window, classification.Value.Score);
        if (!selected.TryGetValue(candidate.Label, out var previous) || IsBetterCandidate(candidate, previous))
            selected[candidate.Label] = candidate;
    }

    private static bool IsBetterCandidate(WindowCandidate candidate, WindowCandidate previous) {
        if (candidate.Score != previous.Score)
            return candidate.Score > previous.Score;
        if (candidate.Window.RemainingPercent != previous.Window.RemainingPercent)
            return candidate.Window.RemainingPercent < previous.Window.RemainingPercent;

        var candidateReset = candidate.Window.ResetsAt ?? long.MaxValue;
        var previousReset = previous.Window.ResetsAt ?? long.MaxValue;
        return candidateReset < previousReset;
    }

    private static (string Label, int Score)? ClassifyWindow(RateLimitSnapshot snapshot, RateLimitWindow window) {
        var serverLabel = $"{snapshot.LimitName} {snapshot.LimitId}".Trim().ToLowerInvariant();
        if (ContainsAny(serverLabel, "5h", "5-hour", "5 hour", "five-hour", "five hour", "5小时"))
            return ("5h", 3);
        if (ContainsAny(serverLabel, "weekly", "week", "7-day", "7 day", "7d", "周"))
            return ("周", 3);
        if (ContainsAny(serverLabel, "monthly", "month", "30-day", "30 day", "30d", "31d", "月"))
            return ("月", 3);

        if (window.WindowDurationMins is not { } minutes) return null;
        if (minutes is >= 240 and <= 360) return ("5h", 1);
        if (minutes is >= 6 * 1440 and <= 8 * 1440) return ("周", 1);
        if (minutes is >= 27 * 1440 and <= 32 * 1440) return ("月", 1);
        return null;
    }

    private static bool ContainsAny(string value, params string[] candidates) =>
        candidates.Any(value.Contains);

    internal static string FormatResetText(RateLimitWindow? window) {
        if (window?.ResetsAt is not { } resetsAt) return "重置时间：暂无数据";
        try {
            var reset = DateTimeOffset.FromUnixTimeSeconds(resetsAt).ToLocalTime();
            var remaining = reset - DateTimeOffset.Now;
            var resetAtText = reset.ToString("M'月'd'日' HH:mm");
            if (remaining <= TimeSpan.Zero) return $"即将重置 · {resetAtText}";

            var countdown = remaining.Days > 0
                ? $"{remaining.Days}天{remaining.Hours}小时{remaining.Minutes}分"
                : remaining.Hours > 0
                    ? $"{remaining.Hours}小时{remaining.Minutes}分"
                    : $"{Math.Max(1, remaining.Minutes)}分";
            return $"{countdown}后重置 · {resetAtText}";
        } catch (ArgumentOutOfRangeException) {
            return "重置时间：服务端数据异常";
        }
    }

    private static readonly string[] WindowLabels = ["5h", "周", "月"];

    private sealed record WindowCandidate(string Label, RateLimitWindow Window, int Score);

    private static string FormatPlan(string? plan) {
        if (string.IsNullOrWhiteSpace(plan)) return "套餐未知";
        return plan.Trim().ToLowerInvariant() switch {
            "plus" => "Plus",
            "pro" => "Pro",
            "team" => "Team",
            "business" => "Business",
            "enterprise" => "Enterprise",
            "free" => "Free",
            "edu" => "Edu",
            var value => value.Replace('_', ' '),
        };
    }

    private static string FormatRateLimitRefreshTimes(DateTimeOffset updated, AccountCache? cache) {
        var now = DateTimeOffset.Now;
        var age = now - updated;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;

        var nextRefreshUtc = GetNextRateLimitRefreshUtc(updated, cache);
        var untilNextRefresh = nextRefreshUtc - now;
        if (untilNextRefresh < TimeSpan.Zero) untilNextRefresh = TimeSpan.Zero;

        return $"额度更新于{FormatMinuteSecond(age)}前，距下次更新{FormatMinuteSecond(untilNextRefresh)}";
    }

    public static DateTimeOffset GetNextRateLimitRefreshUtc(DateTimeOffset updated, AccountCache? cache) {
        var normalDue = updated + AccountManager.RateLimitCacheLifetime;
        if (cache?.RateLimits is not { } rateLimits) return normalDue;

        var pendingReset = rateLimits.GetEarliestPendingResetUtc(updated);
        if (pendingReset is { } reset && reset < normalDue)
            return reset;

        return normalDue;
    }

    private static string FormatMinuteSecond(TimeSpan value) {
        var totalSeconds = Math.Max(0L, (long)Math.Floor(value.TotalSeconds));
        return $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
    }

    private static string FormatResetCreditsText(RateLimitResetCreditsSummary? summary) {
        if (summary is null) return string.Empty;
        if (summary.AvailableCount <= 0) return $"重置次数 {summary.AvailableCount}";

        var nearestExpiry = summary.Credits?
            .Where(IsAvailableCredit)
            .Where(credit => credit.ExpiresAt is { } expiry && IsUsableExpiry(expiry))
            .Select(credit => credit.ExpiresAt)
            .OrderBy(value => value)
            .FirstOrDefault();
        return nearestExpiry is not null
            ? $"重置次数 {summary.AvailableCount} · 最近 {FormatTimestamp(nearestExpiry.Value)} 到期"
            : $"重置次数 {summary.AvailableCount} · 过期时间未提供";
    }

    private static string FormatResetCreditsToolTip(RateLimitResetCreditsSummary? summary) {
        if (summary is null) return string.Empty;
        if (summary.AvailableCount <= 0)
            return $"服务端返回可用重置次数：{summary.AvailableCount}；当前没有可用重置额度。";

        var expiries = summary.Credits?
            .Where(IsAvailableCredit)
            .Where(credit => credit.ExpiresAt is { } expiry && IsUsableExpiry(expiry))
            .Select(credit => FormatTimestamp(credit.ExpiresAt!.Value))
            .ToList() ?? [];
        return expiries.Count == 0
            ? $"服务端返回可用重置次数：{summary.AvailableCount}；未返回有效过期时间。"
            : $"服务端返回可用重置次数：{summary.AvailableCount}\n过期时间：{string.Join("、", expiries)}";
    }

    private static bool IsUsableExpiry(DateTimeOffset expiry) => expiry > DateTimeOffset.UnixEpoch;

    private static bool IsAvailableCredit(RateLimitResetCredit credit) =>
        string.IsNullOrWhiteSpace(credit.Status) ||
        string.Equals(credit.Status, "available", StringComparison.OrdinalIgnoreCase);

    private static string FormatTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private static SolidColorBrush Brush(string hex) {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
