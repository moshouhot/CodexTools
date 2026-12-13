using CodexAccountManager.Models;
using CodexAccountManager.Services;

namespace CodexAccountManager.ViewModels;

public sealed class QuotaEstimateViewModel : ObservableObject
{
    private QuotaEstimate? _estimate;
    private RateLimitSnapshot? _snapshot;
    public string ShortText => $"{Money(_estimate?.Short?.Full, 1)}/5h";
    public string WeekText => $"{Money(_estimate?.Week?.Full, 1)}/1w";
    public bool ShortMeasured => _estimate?.Short is { Peer: false };
    public bool WeekMeasured => _estimate?.Week is { Peer: false };

    public void Update(AccountRecord account, QuotaEstimate? estimate)
    {
        _snapshot = QuotaEstimateService.Codex(account);
        _estimate = estimate;
        OnPropertyChanged(string.Empty);
    }

    public string Details
    {
        get
        {
            var week = _estimate?.Week;
            var shortWindow = _estimate?.Short;
            var weekly = Remaining(week, 10080);
            var available = Remaining(shortWindow, 300);
            if (weekly is { } w && available is { } s) available = Math.Min(w, s);
            var lines = new List<string>
            {
                Line("5 小时", shortWindow, available),
                Line("一周", week, weekly)
            };
            if (shortWindow == null || week == null)
                lines.Add("待校准：需同一周期内可归属的本机用量，且额度至少下降 5 个百分点。");
            if (_estimate != null) lines.Add("价格来源：" + _estimate.Pricing);
            if (_estimate?.Note is { } note) lines.Add(note);
            lines.Add("Fast 按 Standard 标准价折算，不计加价。");
            lines.Add("API 等值不是订阅余额，两个窗口不可相加。");
            return string.Join("\n", lines);
        }
    }

    private decimal? Remaining(Capacity? capacity, int minutes)
    {
        var window = QuotaEstimateService.Window(_snapshot, minutes);
        if (window == null || RateLimitTimeUtils.FromUnixTimestampSafe(window.ResetsAt) is not { } reset ||
            reset <= DateTimeOffset.UtcNow) return null;
        return window.RemainingPercent == 0 ? 0 : capacity?.Full * window.RemainingPercent / 100;
    }

    private static string Line(string label, Capacity? capacity, decimal? remaining)
    {
        var source = capacity == null ? "" : capacity.Peer
            ? $"同套餐参考 · {capacity.Samples} 个账号"
            : $"本机校准 · {capacity.Samples} 个周期";
        if (capacity != null) source += $" · {capacity.At.ToLocalTime():MM-dd HH:mm}";
        return $"{label}　满额 {Money(capacity?.Full)}　剩余 {Money(remaining)}　{source}".TrimEnd();
    }

    private static string Money(decimal? value, int decimals = 2) =>
        value.HasValue ? "$" + value.Value.ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture) : "--";
}
