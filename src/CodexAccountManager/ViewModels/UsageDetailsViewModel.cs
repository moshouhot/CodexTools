using System.Collections.ObjectModel;

using CodexAccountManager.Models;
using CodexAccountManager.Services;

namespace CodexAccountManager.ViewModels;

public sealed class UsageDetailsViewModel : ObservableObject
{
    private readonly AccountManager _manager;
    private readonly string _email;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private bool _isLoading;
    private string? _errorText;
    private string _lastUpdatedText = "尚无缓存";
    private string _planText = "套餐未知";
    private bool _hasQuotaRestriction;

    public QuotaEstimateViewModel Estimate { get; }

    public UsageDetailsViewModel(AccountManager manager, string email, QuotaEstimateViewModel? estimate = null)
    {
        Estimate = estimate ?? new();
        _manager = manager;
        _email = email;
        RefreshCommand = new AsyncRelayCommand(() => LoadAsync(force: true), () => !IsLoading);
    }

    public string Email => _email;
    public string PlanText => _planText;
    public bool HasQuotaRestriction => _hasQuotaRestriction;
    public string QuotaRestrictionText => "账号/工作区额度受限";
    public bool IsLoading => _isLoading;
    public string? ErrorText => _errorText;
    public bool HasError => !string.IsNullOrWhiteSpace(_errorText);
    public string LastUpdatedText => _lastUpdatedText;
    public ObservableCollection<UsageWindowViewModel> Windows { get; } = [];
    public ObservableCollection<UsageDayViewModel> DailyBuckets { get; } = [];
    public ObservableCollection<DetailItemViewModel> SummaryItems { get; } = [];
    public ObservableCollection<DetailItemViewModel> SpecialItems { get; } = [];
    public bool HasWindows => Windows.Count > 0;
    public bool HasDailyBuckets => DailyBuckets.Count > 0;
    public bool HasSummaryItems => SummaryItems.Count > 0;
    public bool HasSpecialItems => SpecialItems.Count > 0;
    public AsyncRelayCommand RefreshCommand { get; }

    public async Task LoadAsync(bool force = false)
    {
        if (_isLoading) return;
        _isLoading = true;
        _errorText = null;
        var cached = _manager.GetCachedDetails(_email);
        if (cached is not null)
            Render(cached);
        _lastUpdatedText = "正在查询额度和用量…";
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(LastUpdatedText));
        RefreshCommand.RaiseCanExecuteChanged();

        try
        {
            var cache = await _manager.RefreshDetailsAsync(_email, force, _lifetimeCancellation.Token);
            Render(cache);
        }
        catch (Exception ex)
        {
            var cache = _manager.GetCachedDetails(_email);
            if (cache is not null)
            {
                Render(cache);
                _errorText = SafeLogger.Redact(ex.Message);
            }
            else
            {
                _errorText = SafeLogger.Redact(ex.Message);
            }
            OnPropertyChanged(nameof(ErrorText));
            OnPropertyChanged(nameof(HasError));
        }
        finally
        {
            _isLoading = false;
            OnPropertyChanged(nameof(IsLoading));
            RefreshCommand.RaiseCanExecuteChanged();
        }
    }

    public void Dispose()
    {
        _lifetimeCancellation.Cancel();
        _lifetimeCancellation.Dispose();
    }

    private void Render(AccountCache cache)
    {
        var rate = cache.RateLimits;
        var usage = cache.Usage;
        _planText = rate?.PrimarySnapshot?.PlanType is { } ratePlan
            ? FormatPlan(ratePlan)
            : "套餐未知";
        _hasQuotaRestriction = rate?.HasAccountQuotaExhaustion == true;
        OnPropertyChanged(nameof(PlanText));
        OnPropertyChanged(nameof(HasQuotaRestriction));

        Windows.Clear();
        if (rate is not null)
        {
            foreach (var snapshot in rate.EffectiveSnapshots.OrderBy(item => item.LimitId, StringComparer.OrdinalIgnoreCase))
            {
                AddWindow(snapshot, "主窗口", snapshot.Primary);
                AddWindow(snapshot, "辅助窗口", snapshot.Secondary);
            }
        }

        SummaryItems.Clear();
        if (usage?.Summary is { } summary)
        {
            AddIfPresent(SummaryItems, "累计 Token", summary.LifetimeTokens, FormatNumber);
            AddIfPresent(SummaryItems, "单日最高", summary.PeakDailyTokens, FormatNumber);
            AddIfPresent(SummaryItems, "最长单次运行", summary.LongestRunningTurnSec, value => FormatDuration(TimeSpan.FromSeconds(value)));
            AddIfPresent(SummaryItems, "当前连续使用", summary.CurrentStreakDays, value => $"{value} 天");
            AddIfPresent(SummaryItems, "最长连续使用", summary.LongestStreakDays, value => $"{value} 天");
        }

        DailyBuckets.Clear();
        var buckets = usage?.DailyUsageBuckets?
            .OrderBy(bucket => bucket.StartDate, StringComparer.Ordinal)
            .TakeLast(7)
            .ToList() ?? [];
        var max = buckets.Count == 0 ? 1 : Math.Max(1, buckets.Max(bucket => bucket.Tokens));
        foreach (var bucket in buckets)
        {
            DailyBuckets.Add(new UsageDayViewModel(bucket.StartDate, bucket.Tokens, bucket.Tokens * 100d / max));
        }

        SpecialItems.Clear();
        var snapshots = rate?.EffectiveSnapshots ?? [];
        var creditsShown = false;
        foreach (var snapshot in snapshots)
        {
            if (!creditsShown && snapshot.Credits is { } credits)
            {
                var value = credits.Unlimited ? "无限" :
                    credits.HasCredits ? (credits.Balance ?? "有可用 Credits") : "无可用 Credits";
                SpecialItems.Add(new("Credits", value));
                creditsShown = true;
            }

            if (snapshot.IndividualLimit is { } spend)
            {
                var label = string.IsNullOrWhiteSpace(snapshot.LimitId)
                    ? "Spend Control"
                    : $"Spend Control · {snapshot.LimitId}";
                SpecialItems.Add(new(label, $"剩余 {spend.RemainingPercent}% · 已用 {spend.Used} / {spend.Limit}"));
                if (spend.ResetsAt > 0)
                    SpecialItems.Add(new("Spend Control 重置", FormatTimestamp(spend.ResetsAt)));
            }
        }
        if (rate?.RateLimitResetCredits is { } resetCredits)
        {
            SpecialItems.Add(new("Reset Credits", $"可用 {resetCredits.AvailableCount} 个（点击账号卡片的重置次数查看和使用）"));
        }

        var updated = new[] { cache.RateLimitsUpdatedUtc, cache.UsageUpdatedUtc }
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .OrderByDescending(value => value)
            .FirstOrDefault();
        _lastUpdatedText = updated == default ? "尚无缓存" : $"最近更新于 {FormatTimestamp(updated)}";
        OnPropertyChanged(nameof(LastUpdatedText));
        OnPropertyChanged(nameof(HasWindows));
        OnPropertyChanged(nameof(HasDailyBuckets));
        OnPropertyChanged(nameof(HasSummaryItems));
        OnPropertyChanged(nameof(HasSpecialItems));
    }

    private void AddWindow(RateLimitSnapshot snapshot, string fallbackName, RateLimitWindow? window)
    {
        if (window is null) return;
        var name = string.IsNullOrWhiteSpace(snapshot.LimitName) ? fallbackName : snapshot.LimitName!;
        if (!string.IsNullOrWhiteSpace(snapshot.LimitId)) name += $" · {snapshot.LimitId}";
        Windows.Add(new UsageWindowViewModel(
            name,
            window.RemainingPercent,
            window.WindowDurationMins,
            window.ResetsAt));
    }

    private static void AddIfPresent(
        ICollection<DetailItemViewModel> target,
        string label,
        long? value,
        Func<long, string> formatter)
    {
        if (value.HasValue) target.Add(new(label, formatter(value.Value)));
    }

    private static string FormatPlan(string plan) => plan switch
    {
        "plus" => "Plus",
        "pro" => "Pro",
        "team" => "Team",
        "business" => "Business",
        "enterprise" => "Enterprise",
        var value => value.Replace('_', ' '),
    };

    private static string FormatNumber(long value) => value.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1) return $"{(int)duration.TotalHours} 小时 {duration.Minutes} 分钟";
        return $"{Math.Max(1, duration.Minutes)} 分钟";
    }

    private static string FormatTimestamp(long unixSeconds)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm"); }
        catch (ArgumentOutOfRangeException) { return "时间不可用"; }
    }

    private static string FormatTimestamp(DateTimeOffset timestamp) => timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed class UsageWindowViewModel
{
    public UsageWindowViewModel(string name, int remainingPercent, long? durationMinutes, long? resetsAt)
    {
        Name = name;
        RemainingPercent = remainingPercent;
        DurationText = durationMinutes.HasValue ? FormatDuration(durationMinutes.Value) : "窗口时长未知";
        ResetText = resetsAt.HasValue ? $"重置：{FormatTimestamp(resetsAt.Value)}" : "重置时间未知";
    }

    public string Name { get; }
    public int RemainingPercent { get; }
    public string DurationText { get; }
    public string ResetText { get; }

    private static string FormatDuration(long minutes)
    {
        if (minutes < 120) return $"{minutes} 分钟窗口";
        if (minutes < 2880) return $"{minutes / 60} 小时窗口";
        return $"{minutes / 1440.0:0.#} 天窗口";
    }

    private static string FormatTimestamp(long unixSeconds)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm"); }
        catch (ArgumentOutOfRangeException) { return "时间不可用"; }
    }

}

public sealed record UsageDayViewModel(string Date, long Tokens, double BarWidth);
public sealed record DetailItemViewModel(string Label, string Value);
