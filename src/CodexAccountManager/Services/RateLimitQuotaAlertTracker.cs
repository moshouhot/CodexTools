namespace CodexAccountManager.Services;

public sealed record QuotaWindowTransition(
    string WindowLabel,
    int PreviousRemaining,
    int CurrentRemaining,
    bool IsDepleted,
    bool IsIncreased);

/// <summary>
/// Tracks quota depletion (5h -> 0%) and recovery/increase (5h/周 remaining increased)
/// per account and window, preventing spammy duplicate popups on repeated refreshes.
/// </summary>
public sealed class RateLimitQuotaAlertTracker
{
    private readonly Dictionary<string, int> _lastKnownRemaining = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Seeds the initial known remaining percent without triggering alerts.
    /// Typically called at startup from existing cached values.
    /// </summary>
    public void SeedBaseline(string email, string windowLabel, int? remainingPercent)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(windowLabel) || !remainingPercent.HasValue)
            return;

        _lastKnownRemaining[MakeKey(email, windowLabel)] = remainingPercent.Value;
    }

    /// <summary>
    /// Backward-compatible overload for 5-hour window baseline seeding.
    /// </summary>
    public void SeedBaseline(string email, int? remainingPercent) =>
        SeedBaseline(email, "5h", remainingPercent);

    /// <summary>
    /// Evaluates the new remaining percentage for the specified account window.
    /// Returns a transition result if the value changed in an alertable direction
    /// (depleted from >0 to 0, or increased), or null if no alert condition was met.
    /// </summary>
    public QuotaWindowTransition? CheckAndRecord(string email, string windowLabel, int? currentRemainingPercent)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(windowLabel) || !currentRemainingPercent.HasValue)
            return null;

        var key = MakeKey(email, windowLabel);
        var current = currentRemainingPercent.Value;
        QuotaWindowTransition? transition = null;

        if (_lastKnownRemaining.TryGetValue(key, out var previous))
        {
            var isDepleted = previous > 0 && current == 0;
            var isIncreased = current > previous;

            if (isDepleted || isIncreased)
            {
                transition = new QuotaWindowTransition(windowLabel, previous, current, isDepleted, isIncreased);
            }
        }

        _lastKnownRemaining[key] = current;
        return transition;
    }

    /// <summary>
    /// Backward-compatible 5-hour depletion transition check.
    /// </summary>
    public bool CheckAndRecordTransition(string email, int? currentRemainingPercent) =>
        CheckAndRecord(email, "5h", currentRemainingPercent)?.IsDepleted == true;

    /// <summary>
    /// Gets the last known remaining percentage for test assertions.
    /// </summary>
    public int? GetLastKnownRemaining(string email, string windowLabel = "5h")
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        return _lastKnownRemaining.TryGetValue(MakeKey(email, windowLabel), out var value)
            ? value
            : null;
    }

    public void Remove(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return;
        var prefix = email.Trim().ToLowerInvariant() + ":";
        var keysToRemove = _lastKnownRemaining.Keys
            .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var key in keysToRemove)
            _lastKnownRemaining.Remove(key);
    }

    public void Clear() => _lastKnownRemaining.Clear();

    private static string MakeKey(string email, string windowLabel) =>
        $"{email.Trim().ToLowerInvariant()}:{windowLabel.Trim().ToLowerInvariant()}";
}
