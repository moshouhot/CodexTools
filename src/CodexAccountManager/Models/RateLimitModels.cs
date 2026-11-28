using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexAccountManager.Models;

public sealed class RateLimitResponse
{
    [JsonPropertyName("rateLimits")]
    public RateLimitSnapshot? RateLimits { get; set; }

    [JsonPropertyName("rateLimitsByLimitId")]
    public Dictionary<string, RateLimitSnapshot>? RateLimitsByLimitId { get; set; }

    [JsonPropertyName("rateLimitResetCredits")]
    public RateLimitResetCreditsSummary? RateLimitResetCredits { get; set; }

    [JsonIgnore]
    public IReadOnlyList<RateLimitSnapshot> EffectiveSnapshots
    {
        get
        {
            if (RateLimitsByLimitId is { Count: > 0 })
                return RateLimitsByLimitId.Values.ToList();
            return RateLimits is null ? [] : [RateLimits];
        }
    }

    [JsonIgnore]
    public RateLimitSnapshot? PrimarySnapshot =>
        EffectiveSnapshots.FirstOrDefault(snapshot => snapshot.Primary is not null)
        ?? EffectiveSnapshots.FirstOrDefault();

    /// <summary>
    /// This is an account/workspace quota state returned inside a successful
    /// rateLimits snapshot. It is deliberately not a request-level throttle signal.
    /// </summary>
    [JsonIgnore]
    public bool HasAccountQuotaExhaustion =>
        EffectiveSnapshots.Any(snapshot => !string.IsNullOrWhiteSpace(snapshot.RateLimitReachedType));

    /// <summary>
    /// Finds the earliest upcoming quota reset point across effective windows
    /// that occurs strictly after <paramref name="lastUpdatedUtc"/>.
    /// </summary>
    public DateTimeOffset? GetEarliestPendingResetUtc(DateTimeOffset lastUpdatedUtc)
    {
        DateTimeOffset? earliest = null;
        foreach (var snapshot in EffectiveSnapshots)
        {
            Check(snapshot.Primary?.ResetsAt);
            Check(snapshot.Secondary?.ResetsAt);
            if (snapshot.IndividualLimit is { ResetsAt: > 0 } spend)
                Check(spend.ResetsAt);
        }
        return earliest;

        void Check(long? unixTimestamp)
        {
            if (RateLimitTimeUtils.FromUnixTimestampSafe(unixTimestamp) is not { } resetUtc) return;
            if (resetUtc <= lastUpdatedUtc) return;

            if (earliest is null || resetUtc < earliest.Value)
                earliest = resetUtc;
        }
    }

    /// <summary>
    /// Finds the best 5-hour rate-limit window candidate from the effective snapshots.
    /// </summary>
    public RateLimitWindow? Find5HourWindow() => FindWindowByLabel("5h");

    /// <summary>
    /// Finds the best weekly rate-limit window candidate from the effective snapshots.
    /// </summary>
    public RateLimitWindow? FindWeeklyWindow() => FindWindowByLabel("周");

    /// <summary>
    /// Finds the best rate-limit window matching the requested classification label
    /// (e.g. "5h", "周", "月").
    /// </summary>
    public RateLimitWindow? FindWindowByLabel(string targetLabel)
    {
        RateLimitWindow? bestWindow = null;
        var bestScore = -1;
        var bestRemaining = int.MaxValue;
        var bestReset = long.MaxValue;

        foreach (var snapshot in EffectiveSnapshots)
        {
            Evaluate(snapshot, snapshot.Primary);
            Evaluate(snapshot, snapshot.Secondary);
        }
        return bestWindow;

        void Evaluate(RateLimitSnapshot snapshot, RateLimitWindow? window)
        {
            if (window is null) return;
            var (matchedLabel, score) = ClassifyWindowLabel(snapshot, window);
            if (!string.Equals(matchedLabel, targetLabel, StringComparison.OrdinalIgnoreCase) || score <= 0)
                return;

            if (bestWindow is null ||
                score > bestScore ||
                (score == bestScore && window.RemainingPercent < bestRemaining) ||
                (score == bestScore && window.RemainingPercent == bestRemaining && (window.ResetsAt ?? long.MaxValue) < bestReset))
            {
                bestWindow = window;
                bestScore = score;
                bestRemaining = window.RemainingPercent;
                bestReset = window.ResetsAt ?? long.MaxValue;
            }
        }
    }

    public static (string? Label, int Score) ClassifyWindowLabel(RateLimitSnapshot snapshot, RateLimitWindow window)
    {
        var serverLabel = $"{snapshot.LimitName} {snapshot.LimitId}".Trim().ToLowerInvariant();
        if (serverLabel.Contains("5h", StringComparison.Ordinal) ||
            serverLabel.Contains("5-hour", StringComparison.Ordinal) ||
            serverLabel.Contains("5 hour", StringComparison.Ordinal) ||
            serverLabel.Contains("five-hour", StringComparison.Ordinal) ||
            serverLabel.Contains("five hour", StringComparison.Ordinal) ||
            serverLabel.Contains("5小时", StringComparison.Ordinal))
            return ("5h", 3);

        if (serverLabel.Contains("weekly", StringComparison.Ordinal) ||
            serverLabel.Contains("week", StringComparison.Ordinal) ||
            serverLabel.Contains("7-day", StringComparison.Ordinal) ||
            serverLabel.Contains("7 day", StringComparison.Ordinal) ||
            serverLabel.Contains("7d", StringComparison.Ordinal) ||
            serverLabel.Contains("周", StringComparison.Ordinal))
            return ("周", 3);

        if (serverLabel.Contains("monthly", StringComparison.Ordinal) ||
            serverLabel.Contains("month", StringComparison.Ordinal) ||
            serverLabel.Contains("30-day", StringComparison.Ordinal) ||
            serverLabel.Contains("30 day", StringComparison.Ordinal) ||
            serverLabel.Contains("30d", StringComparison.Ordinal) ||
            serverLabel.Contains("31d", StringComparison.Ordinal) ||
            serverLabel.Contains("月", StringComparison.Ordinal))
            return ("月", 3);

        if (window.WindowDurationMins is { } minutes)
        {
            if (minutes is >= 240 and <= 360) return ("5h", 1);
            if (minutes is >= 6 * 1440 and <= 8 * 1440) return ("周", 1);
            if (minutes is >= 27 * 1440 and <= 32 * 1440) return ("月", 1);
        }

        return (null, 0);
    }
}

public static class RateLimitTimeUtils
{
    public static readonly TimeSpan ResetBuffer = TimeSpan.FromSeconds(2);

    public static DateTimeOffset? FromUnixTimestampSafe(long? value)
    {
        if (value is null || value <= 0) return null;
        try
        {
            return (value.Value >= 100_000_000_000 || value.Value <= -100_000_000_000)
                ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value)
                : DateTimeOffset.FromUnixTimeSeconds(value.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

public sealed class RateLimitSnapshot
{
    public string? LimitId { get; set; }
    public string? LimitName { get; set; }
    public RateLimitWindow? Primary { get; set; }
    public RateLimitWindow? Secondary { get; set; }
    public CreditsSnapshot? Credits { get; set; }
    public SpendControlLimitSnapshot? IndividualLimit { get; set; }
    public bool? SpendControlReached { get; set; }
    public string? PlanType { get; set; }
    public string? RateLimitReachedType { get; set; }
}

public sealed class RateLimitWindow
{
    public int UsedPercent { get; set; }
    public long? WindowDurationMins { get; set; }
    public long? ResetsAt { get; set; }

    [JsonIgnore]
    public int RemainingPercent => Math.Clamp(100 - UsedPercent, 0, 100);
}

public sealed class CreditsSnapshot
{
    public bool HasCredits { get; set; }
    public bool Unlimited { get; set; }
    public string? Balance { get; set; }
}

public sealed class SpendControlLimitSnapshot
{
    public string Limit { get; set; } = string.Empty;
    public int RemainingPercent { get; set; }
    public long ResetsAt { get; set; }
    public string Used { get; set; } = string.Empty;
}

public sealed class RateLimitResetCreditsSummary
{
    public long AvailableCount { get; set; }
    public List<RateLimitResetCredit>? Credits { get; set; }
}

public sealed class RateLimitResetCredit
{
    public string Id { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Description { get; set; }
    public long GrantedAt { get; set; }
    [JsonConverter(typeof(FlexibleDateTimeOffsetConverter))]
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? ResetType { get; set; }
    public string? Status { get; set; }
}

public sealed class FlexibleDateTimeOffsetConverter : JsonConverter<DateTimeOffset?>
{
    public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString();
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
                return timestamp;
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
                return FromUnixTimestamp(seconds);
        }
        else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var unixValue))
        {
            return FromUnixTimestamp(unixValue);
        }

        throw new JsonException("无法识别的时间戳格式。");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStringValue(value.Value);
    }

    private static DateTimeOffset FromUnixTimestamp(long value)
    {
        try
        {
            return (value >= 100_000_000_000 || value <= -100_000_000_000)
                ? DateTimeOffset.FromUnixTimeMilliseconds(value)
                : DateTimeOffset.FromUnixTimeSeconds(value);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new JsonException("Unix 时间戳超出范围。", ex);
        }
    }
}
