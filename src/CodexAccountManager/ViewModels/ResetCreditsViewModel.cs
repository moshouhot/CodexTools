using System.Collections.ObjectModel;
using System.Globalization;

using CodexAccountManager.Models;
using CodexAccountManager.Services;

namespace CodexAccountManager.ViewModels;

public sealed class ResetCreditsViewModel : ObservableObject, IDisposable
{
    private readonly Func<CancellationToken, Task<RateLimitResetCreditsSummary>> _refresh;
    private readonly Func<string, DateTimeOffset, CancellationToken, Task<ResetCreditUseOutcome>> _use;
    private readonly Func<ResetCreditItemViewModel, bool> _confirm;
    private readonly Func<RateLimitResetCreditsSummary?>? _readCached;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private bool _isLoading;
    private bool _isUsing;
    private bool _isConfirming;
    private bool _hasFreshDetails;
    private bool _hasError;
    private bool _disposed;
    private long _availableCount;
    private string _statusText = "正在准备查询重置券…";

    public ResetCreditsViewModel(AccountManager manager, string email, Func<ResetCreditItemViewModel, bool> confirm)
        : this(email,
            cancellation => manager.RefreshResetCreditsAsync(email, cancellation),
            (creditId, expiresAt, cancellation) => manager.UseResetCreditAsync(email, creditId, expiresAt, cancellation),
            confirm,
            () =>
            {
                var cache = manager.GetCachedDetails(email);
                return cache?.HasFreshResetCredits(AccountManager.ResetCreditsCacheLifetime, DateTimeOffset.UtcNow) == true
                    ? cache.RateLimits?.RateLimitResetCredits
                    : null;
            }) { }

    public ResetCreditsViewModel(
        string email,
        Func<CancellationToken, Task<RateLimitResetCreditsSummary>> refresh,
        Func<string, DateTimeOffset, CancellationToken, Task<ResetCreditUseOutcome>> use,
        Func<ResetCreditItemViewModel, bool> confirm,
        Func<RateLimitResetCreditsSummary?>? readCached = null)
    {
        Email = email;
        _refresh = refresh;
        _use = use;
        _confirm = confirm;
        _readCached = readCached;
        RefreshCommand = new AsyncRelayCommand(LoadAsync, () => CanRefresh);
        UseCommand = new AsyncRelayCommand(
            parameter => parameter is ResetCreditItemViewModel item ? UseAsync(item) : Task.CompletedTask,
            parameter => parameter is ResetCreditItemViewModel item && CanUse(item));
    }

    public string Email { get; }
    public ObservableCollection<ResetCreditItemViewModel> Credits { get; } = [];
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand UseCommand { get; }
    public bool IsLoading => _isLoading;
    public bool IsUsing => _isUsing;
    public bool CanClose => !_isUsing;
    public bool CanRefresh => !_disposed && !_isLoading && !_isUsing && !_isConfirming;
    public bool HasCredits => Credits.Count > 0;
    public ResetCreditItemViewModel? PreferredCredit => Credits.FirstOrDefault(item => item.IsPreferred && item.IsEligible);
    public bool HasError => _hasError;
    public long AvailableCount => _availableCount;
    public string CountText => _hasFreshDetails ? $"服务端可用 {_availableCount} 次" : "可用次数待查询";
    public string StatusText => _statusText;

    public async Task LoadAsync()
    {
        if (!CanRefresh) return;
        _isLoading = true;
        _hasError = false;
        ClearDetails();
        _statusText = "正在查询最新重置券，请稍候…";
        NotifyState();
        try
        {
            var summary = await _refresh(_lifetimeCancellation.Token);
            if (_disposed) return;
            Render(summary);
            _statusText = BuildDetailsStatus(summary);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
            if (_disposed) return;
            _hasError = true;
            _statusText = "查询已取消，请刷新后再使用。";
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            ClearDetails();
            _hasError = true;
            _statusText = $"重置券查询失败：{SafeLogger.Redact(ex.Message)} 请刷新后再使用。";
        }
        finally
        {
            if (!_disposed)
            {
                _isLoading = false;
                NotifyState();
            }
        }
    }

    public async Task UseAsync(ResetCreditItemViewModel item)
    {
        if (!CanUse(item)) return;
        _isConfirming = true;
        NotifyState();
        try
        {
            if (!_confirm(item) || _disposed) return;
            // The selected row may have expired while the confirmation was open.
            if (!item.IsEligible)
            {
                _hasError = true;
                _statusText = "要使用的重置券已不可用，请刷新后重试。";
                return;
            }
            _isConfirming = false;
            _isUsing = true;
            _hasFreshDetails = false;
            _hasError = false;
            _statusText = "正在使用所选重置券并更新额度，请勿重复操作…";
            NotifyState();

            var outcome = await _use(item.CreditId, item.ExpiresAt!.Value, _lifetimeCancellation.Token);
            if (_disposed) return;
            if (outcome.IsUnknown)
            {
                ClearDetails();
                _hasError = true;
                _statusText = $"{outcome.Message} 请先刷新核实，不要重复使用。";
                return;
            }

            var updated = _readCached is not null
                ? _readCached()
                : await _refresh(_lifetimeCancellation.Token);
            if (_disposed) return;
            if (updated is null)
            {
                ClearDetails();
                _hasError = true;
                _statusText = $"{outcome.Message} 未取得最新券明细，请刷新核实。";
                return;
            }
            Render(updated);
            _hasError = !outcome.IsSuccess;
            _statusText = $"{outcome.Message} {BuildDetailsStatus(updated)}";
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            ClearDetails();
            _hasError = true;
            _statusText = _isUsing
                ? $"使用结果未能确认：{SafeLogger.Redact(ex.Message)} 请先刷新核实，不要重复使用。"
                : $"无法确认操作：{SafeLogger.Redact(ex.Message)} 请刷新后重试。";
        }
        finally
        {
            if (!_disposed)
            {
                _isConfirming = false;
                _isUsing = false;
                NotifyState();
            }
        }
    }

    public string BuildConfirmationText(ResetCreditItemViewModel item) =>
        $"账号：{Email}\n\n将使用一张完全重置券（每周 + 5 小时）。\n所选券到期时间：{item.ExpiryText}\n\n确认使用这张重置券？使用后无法撤销。";

    public void RefreshTimeDisplays()
    {
        if (!_disposed && _hasFreshDetails && CanRefresh)
            NotifyState();
    }

    private bool CanUse(ResetCreditItemViewModel item) =>
        CanRefresh && _hasFreshDetails && Credits.Contains(item) && item.CanUse;

    private void Render(RateLimitResetCreditsSummary summary)
    {
        Credits.Clear();
        _availableCount = Math.Max(0, summary.AvailableCount);
        foreach (var item in (summary.Credits ?? [])
                     .Where(credit => !IsTerminalCreditStatus(credit.Status))
                     .Select(credit => new ResetCreditItemViewModel(credit))
                     .OrderBy(item => item.IsEligible ? 0 : 1)
                     .ThenBy(item => item.ExpiresAt.HasValue ? 0 : 1)
                     .ThenBy(item => item.ExpiresAt)
                     .ThenBy(item => item.CreditId, StringComparer.Ordinal))
            Credits.Add(item);

        _hasFreshDetails = true;
        var preferred = Credits.Where(credit => credit.IsEligible).OrderBy(credit => credit.ExpiresAt).FirstOrDefault();
        if (preferred is not null && _availableCount > 0)
            preferred.IsPreferred = true;
    }

    private string BuildDetailsStatus(RateLimitResetCreditsSummary summary)
    {
        if (summary.AvailableCount <= 0) return "当前没有可用的重置券。";
        if (Credits.Count == 0) return $"服务端返回可用 {summary.AvailableCount} 次，但未提供券明细，暂时无法使用。";
        if (!Credits.Any(credit => credit.IsEligible)) return "券明细中没有可安全使用的券，请查看各券的状态说明。";
        var verifiedCount = Credits.Count(credit => credit.IsEligible);
        if (verifiedCount < summary.AvailableCount)
            return $"服务端返回可用 {summary.AvailableCount} 次，仅有 {verifiedCount} 张可核验的券明细。优先使用最早到期的券。";
        return "按到期时间排序，优先使用最早到期的券。";
    }

    private static bool IsTerminalCreditStatus(string? status) => status?.Trim().ToLowerInvariant() is
        "redeemed" or "used" or "consumed" or "expired";

    private void ClearDetails()
    {
        _hasFreshDetails = false;
        _availableCount = 0;
        Credits.Clear();
    }

    private void NotifyState()
    {
        var ordered = Credits.OrderBy(item => item.IsEligible ? 0 : 1)
            .ThenBy(item => item.ExpiresAt.HasValue ? 0 : 1)
            .ThenBy(item => item.ExpiresAt)
            .ThenBy(item => item.CreditId, StringComparer.Ordinal)
            .ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            var previousIndex = Credits.IndexOf(ordered[index]);
            if (previousIndex != index)
                Credits.Move(previousIndex, index);
        }
        var preferred = _availableCount > 0
            ? Credits.Where(item => item.IsEligible).OrderBy(item => item.ExpiresAt).FirstOrDefault()
            : null;
        foreach (var item in Credits)
        {
            item.IsPreferred = ReferenceEquals(item, preferred);
            item.SetEnabled(CanRefresh && _hasFreshDetails && _availableCount > 0);
        }
        OnPropertyChanged(string.Empty);
        RefreshCommand.RaiseCanExecuteChanged();
        UseCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetimeCancellation.Cancel();
        _lifetimeCancellation.Dispose();
    }
}

public sealed class ResetCreditItemViewModel : ObservableObject
{
    private readonly string? _serverStatus;
    private readonly string? _resetType;
    private bool _enabled;

    public ResetCreditItemViewModel(RateLimitResetCredit credit)
    {
        CreditId = credit.Id;
        ExpiresAt = HasValidExpiry(credit.ExpiresAt) ? credit.ExpiresAt : null;
        _serverStatus = credit.Status;
        _resetType = credit.ResetType;
        Title = string.Equals(credit.ResetType, "codex_rate_limits", StringComparison.OrdinalIgnoreCase)
            ? "完全重置（每周 + 5 小时）"
            : string.IsNullOrWhiteSpace(credit.Title) ? "重置券" : credit.Title;
    }

    public string CreditId { get; }
    public DateTimeOffset? ExpiresAt { get; }
    public string Title { get; }
    public string ExpiryText => ExpiresAt is { } expiry
        ? expiry.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss 'GMT+8'", CultureInfo.InvariantCulture)
        : "未提供有效到期时间";
    public bool IsPreferred { get; internal set; }
    public bool CanUse => _enabled && IsEligible;
    public bool IsEligible => string.IsNullOrEmpty(UnavailableReason);
    public string StatusText => IsEligible ? "可用" : "不可用";
    public string UnavailableReason
    {
        get
        {
            if (!string.Equals(_serverStatus, "available", StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(_serverStatus) ? "券状态未提供，暂时无法使用" : $"券状态：{_serverStatus}，暂时无法使用";
            if (!string.Equals(_resetType, "codex_rate_limits", StringComparison.OrdinalIgnoreCase))
                return "不支持的重置类型，暂时无法使用";
            if (string.IsNullOrWhiteSpace(CreditId)) return "券标识未提供，暂时无法使用";
            if (ExpiresAt is null) return "到期时间无效，暂时无法使用";
            if (ExpiresAt <= DateTimeOffset.UtcNow) return "此券已过期";
            return string.Empty;
        }
    }
    public bool HasUnavailableReason => !string.IsNullOrEmpty(UnavailableReason);

    internal static bool HasValidExpiry(DateTimeOffset? expiry) => expiry is { } value &&
        value > DateTimeOffset.UnixEpoch && value <= DateTimeOffset.MaxValue.AddHours(-8);

    internal void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        OnPropertyChanged(string.Empty);
    }
}
