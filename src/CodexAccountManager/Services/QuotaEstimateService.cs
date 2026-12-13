using System.Net.Http;
using System.Text.Json;
using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed record Capacity(decimal Full, int Samples, DateTimeOffset At, bool Peer = false);
public sealed record QuotaEstimate(Capacity? Short, Capacity? Week, string Pricing, string? Note = null);

internal sealed record WeekAnchor(string Owner, string Plan, long Reset);
internal sealed class CalibrationHistory
{
    public List<WeekAnchor> Weeks { get; set; } = [];
    public Dictionary<string, RolloutCursor> Files { get; set; } = [];
}

internal sealed class QuotaEstimateService(AppPaths paths, HttpClient http)
{
    private readonly ModelPricingService _prices = new(paths, http);
    private readonly string _file = Path.Combine(paths.DataRoot, "quota-estimates.json");
    private CalibrationHistory? _history;
    private readonly AuthFileParser _parser = new();
    private sealed record Target(AccountRecord Account, string Owner, string Plan, RateLimitSnapshot Snapshot);

    internal static RateLimitSnapshot? Codex(AccountRecord account) =>
        account.Cache?.RateLimits?.EffectiveSnapshots.FirstOrDefault(s =>
            string.Equals(s.LimitId, "codex", StringComparison.OrdinalIgnoreCase));

    private Target? Identify(AccountRecord account)
    {
        if (Codex(account) is not { PlanType: { Length: > 0 } plan } snapshot) return null;
        try
        {
            var bytes = File.ReadAllBytes(account.AuthFilePath);
            var info = _parser.ParseBytes(bytes);
            if (!info.IsChatGpt || info.NormalizedEmail != account.NormalizedEmail ||
                info.PlanType is { Length: > 0 } tier && !tier.Equals(plan, StringComparison.OrdinalIgnoreCase)) return null;
            var owner = CodexUsageCostReader.Owner(_parser.GetAccountId(bytes), _parser.GetUserId(bytes));
            return owner.Length == 0 ? null : new(account, owner, plan, snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public async Task<Dictionary<AccountRecord, QuotaEstimate>> RefreshAsync(
        IReadOnlyList<AccountRecord> accounts, DateTimeOffset now, CancellationToken ct)
    {
        var targets = accounts.Select(Identify).OfType<Target>().ToList();
        if (targets.Count == 0) return [];
        await _prices.UpdateAsync(now, ct);
        var since = now.AddDays(-28);
        var history = _history ??= await LoadAsync(ct);
        var changed = history.Weeks.RemoveAll(w => w.Reset < since.ToUnixTimeSeconds()) > 0;
        foreach (var t in targets)
        {
            if (Window(t.Snapshot, 10080)?.ResetsAt is not { } raw ||
                RateLimitTimeUtils.FromUnixTimestampSafe(raw) is not { } end || end < since || end > now.AddDays(7).AddSeconds(5))
                continue;
            var reset = end.ToUnixTimeSeconds();
            if (history.Weeks.Any(w => w.Owner == t.Owner && w.Plan == t.Plan && Same(w.Reset, reset))) continue;
            history.Weeks.Add(new(t.Owner, t.Plan, reset));
            changed = true;
        }

        changed |= CodexUsageCostReader.Update(paths.CodexHome, history.Files, since, ct);
        if (changed)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(history);
            await AtomicFile.WriteAllBytesAtomicAsync(_file, bytes, ct);
        }

        var estimates = new Dictionary<AccountRecord, QuotaEstimate>();
        foreach (var t in targets)
        {
            // A creator is not necessarily the user executing a resumed turn. Require independent
            // corroboration from the same account's weekly snapshot; never reassign conflicting events.
            var owned = history.Weeks.Where(w => w.Owner == t.Owner && w.Plan == t.Plan &&
                !history.Weeks.Any(other => other.Owner != t.Owner && Same(other.Reset, w.Reset))).ToList();
            var points = history.Files.Values.SelectMany(f => f.Points.Select(p => (f.Owner, Point: p)))
                .Where(x => x.Point.At <= now.ToUnixTimeMilliseconds() &&
                    (x.Owner == t.Owner || owned.Any(w => Same(w.Reset, x.Point.WeekReset))))
                .OrderBy(x => x.Point.At).DistinctBy(x => (x.Point.At, x.Point.Total, x.Point.Input, x.Point.Output));
            var shortWindow = new Series();
            var week = new Series();
            var fallback = false;
            var missing = new HashSet<string>();
            foreach (var (owner, point) in points)
            {
                decimal? cost = null;
                if (owner == t.Owner && point.Plan == t.Plan && owned.Any(w => Same(w.Reset, point.WeekReset)))
                {
                    cost = _prices.Cost(point, out var builtin);
                    if (cost is null && point.Model.Length > 0) missing.Add(point.Model);
                    fallback |= builtin;
                }
                shortWindow.Add(point.At, point.ShortReset, point.Short, cost, 300);
                week.Add(point.At, point.WeekReset, point.Weekly, cost, 10080);
            }
            var source = _prices.Source;
            if (_prices.Updated is { } updated)
                source += $"（{updated.ToLocalTime():MM-dd HH:mm}）" + (fallback ? " + 内置参考价" : "");
            estimates[t.Account] = new(shortWindow.Result(), week.Result(), source,
                missing.Count == 0 ? null : "待补充计价：" + string.Join("、", missing.Take(3)));
        }

        // Use only direct observations, never feed another account's reference back into the pool.
        var result = new Dictionary<AccountRecord, QuotaEstimate>();
        foreach (var t in targets)
        {
            var own = estimates[t.Account];
            var peers = targets.Where(p => p.Owner != t.Owner && p.Plan == t.Plan).Select(p => estimates[p.Account]);
            result[t.Account] = own with
            {
                Short = Window(t.Snapshot, 300) == null ? null : own.Short ?? Median(peers.Select(e => e.Short)),
                Week = Window(t.Snapshot, 10080) == null ? null : own.Week ?? Median(peers.Select(e => e.Week))
            };
        }
        return result;
    }

    internal static RateLimitWindow? Window(RateLimitSnapshot? snapshot, int minutes) =>
        snapshot?.Primary?.WindowDurationMins == minutes ? snapshot.Primary :
        snapshot?.Secondary?.WindowDurationMins == minutes ? snapshot.Secondary : null;

    private async Task<CalibrationHistory> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_file)) return new();
        try
        {
            var h = await JsonStore.ReadAsync<CalibrationHistory>(_file, ct);
            if (h is { Weeks: not null, Files: not null } && h.Weeks.All(w => w != null) &&
                h.Files.Values.All(f => f?.Points != null && f.Points.All(p => p?.Model != null && p.Tier != null)))
                return h;
        }
        catch (JsonException) { }
        return new();
    }

    private static bool Same(long a, long b) => a > 0 && b > 0 && Math.Abs(a - b) <= 3;

    private static Capacity? Median(IEnumerable<Capacity?> candidates)
    {
        var values = candidates.OfType<Capacity>().OrderBy(c => c.Full).ToArray();
        var n = values.Length;
        if (n == 0) return null;
        return new((values[(n - 1) / 2].Full + values[n / 2].Full) / 2, n, values.Max(c => c.At), true);
    }

    // Each reset contributes one sample, even after repeated refreshes. Sum only intervals
    // bounded by two observed percentages; trailing charges without a new tick remain pending.
    internal sealed class Series
    {
        private sealed record Sample(long Reset, int Delta, decimal Cost, long At);
        private readonly List<Sample> _samples = [];
        private long _reset;
        private int _last = -1;
        private decimal _pending;
        private int _delta;
        private decimal _cost;

        public void Add(long at, long reset, int used, decimal? cost, int minutes)
        {
            var remaining = reset - at / 1000;
            if (remaining <= 0 || remaining > minutes * 60 + 5 || used is < 0 or > 100 || cost is null)
            {
                _last = -1;
                _pending = 0;
                return;
            }
            if (!Same(_reset, reset) || used < _last)
            {
                _reset = reset;
                _last = -1;
                _pending = _cost = 0;
                _delta = 0;
            }
            if (_last >= 0 && _last < 100)
            {
                _pending += cost.Value;
                if (used > _last)
                {
                    _delta += used - _last;
                    _cost += _pending;
                    _pending = 0;
                    if (_delta >= 5 && _cost >= 0.20m)
                    {
                        var sample = new Sample(_reset, _delta, _cost, at);
                        var index = _samples.FindIndex(s => Same(s.Reset, _reset));
                        if (index < 0) _samples.Add(sample);
                        else if (_delta >= _samples[index].Delta) _samples[index] = sample;
                    }
                }
            }
            _last = used;
        }

        public Capacity? Result()
        {
            if (_samples.Count == 0) return null;
            var recent = _samples.TakeLast(12).ToArray();
            return new(recent.Sum(s => s.Cost) * 100 / recent.Sum(s => s.Delta), recent.Length,
                DateTimeOffset.FromUnixTimeMilliseconds(recent.Max(s => s.At)));
        }
    }
}
