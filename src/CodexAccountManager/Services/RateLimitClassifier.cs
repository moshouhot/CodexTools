using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexAccountManager.Services;

public sealed record RequestRateLimitInfo(bool IsRequestRateLimited, TimeSpan? RetryAfter);

/// <summary>
/// Classifies JSON-RPC request failures. This is intentionally separate from the
/// rate-limit snapshot's RateLimitReachedType: the latter is an account/workspace
/// quota state returned by account/rateLimits/read, not proof that this request was
/// throttled.
/// </summary>
public static class RateLimitClassifier
{
    private static readonly Regex RetryMessageRegex = new(
        @"(?ix)(?:retry\s*[- ]?\s*after|try\s+again\s+in|wait(?:\s+for)?)\s*[:=]?\s*(?<value>\d+(?:\.\d+)?)\s*(?<unit>milliseconds?|ms|seconds?|secs?|s|minutes?|mins?|m|hours?|hrs?|h)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] RetryPropertyNames =
    [
        "retryAfterMs", "retry_after_ms", "retryAfterMilliseconds", "retry_after_milliseconds",
        "retryAfterSeconds", "retry_after_seconds", "retryAfter", "retry_after",
        "waitSeconds", "wait_seconds", "backoffSeconds", "backoff_seconds",
    ];

    public static RequestRateLimitInfo Classify(int? code, string? message, JsonElement? data)
    {
        var text = string.Join(" ", message ?? string.Empty, FlattenStrings(data));
        var normalized = text.ToLowerInvariant();

        // These are account/workspace quota outcomes. They may appear in an error
        // message in older CLI versions, but they must not stop other accounts.
        var isAccountQuotaState = normalized.Contains("credits depleted", StringComparison.Ordinal) ||
                                  normalized.Contains("credits exhausted", StringComparison.Ordinal) ||
                                  normalized.Contains("usage limit reached", StringComparison.Ordinal) ||
                                  normalized.Contains("workspace_owner_credits_depleted", StringComparison.Ordinal) ||
                                  normalized.Contains("workspace_member_credits_depleted", StringComparison.Ordinal) ||
                                  normalized.Contains("workspace_owner_usage_limit_reached", StringComparison.Ordinal) ||
                                  normalized.Contains("workspace_member_usage_limit_reached", StringComparison.Ordinal) ||
                                  normalized.Contains("rate_limit_reached", StringComparison.Ordinal);

        var isRequestRateLimited = !isAccountQuotaState &&
            (code is 429 or -32001 ||
             normalized.Contains("too many requests", StringComparison.Ordinal) ||
             normalized.Contains("server overloaded", StringComparison.Ordinal) ||
             normalized.Contains("retry later", StringComparison.Ordinal) ||
             normalized.Contains("retry-after", StringComparison.Ordinal) ||
             normalized.Contains("rate limit", StringComparison.Ordinal) ||
             normalized.Contains("rate_limit", StringComparison.Ordinal));

        if (!isRequestRateLimited)
            return new(false, null);

        var retryAfter = TryReadRetryAfter(data) ?? TryReadRetryAfter(text);
        return new(true, retryAfter);
    }

    private static TimeSpan? TryReadRetryAfter(JsonElement? data)
    {
        if (!data.HasValue) return null;
        return TryReadRetryAfter(data.Value);
    }

    private static TimeSpan? TryReadRetryAfter(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
            return TryParseDuration(element.GetString());

        if (element.ValueKind != JsonValueKind.Object && element.ValueKind != JsonValueKind.Array)
            return null;

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var propertyName in RetryPropertyNames)
            {
                if (TryGetPropertyIgnoreCase(element, propertyName, out var value))
                {
                    var parsed = TryParseDuration(value, propertyName);
                    if (parsed.HasValue) return parsed;
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                var nested = TryReadRetryAfter(property.Value);
                if (nested.HasValue) return nested;
            }
        }
        else
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = TryReadRetryAfter(item);
                if (nested.HasValue) return nested;
            }
        }

        return null;
    }

    private static TimeSpan? TryReadRetryAfter(string text)
    {
        var match = RetryMessageRegex.Match(text);
        if (!match.Success) return null;
        var unit = match.Groups["unit"].Value;
        return TryCreateDuration(match.Groups["value"].Value, unit);
    }

    private static TimeSpan? TryParseDuration(JsonElement value, string propertyName)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            var unit = propertyName.Contains("ms", StringComparison.OrdinalIgnoreCase) ||
                       propertyName.Contains("millisecond", StringComparison.OrdinalIgnoreCase)
                ? "ms"
                : "s";
            return CreateDuration(number, unit);
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
            {
                var unit = propertyName.Contains("ms", StringComparison.OrdinalIgnoreCase) ||
                           propertyName.Contains("millisecond", StringComparison.OrdinalIgnoreCase)
                    ? "ms"
                    : "s";
                return CreateDuration(numeric, unit);
            }
            return TryParseDuration(text);
        }

        return null;
    }

    private static TimeSpan? TryParseDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return CreateDuration(number, "s");
        return TryReadRetryAfter(value);
    }

    private static TimeSpan? TryCreateDuration(string value, string unit)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? CreateDuration(number, unit)
            : null;
    }

    private static TimeSpan? CreateDuration(double value, string unit)
    {
        if (value <= 0 || double.IsNaN(value) || double.IsInfinity(value)) return null;
        var seconds = unit.StartsWith("ms", StringComparison.OrdinalIgnoreCase) ||
                      unit.StartsWith("millisecond", StringComparison.OrdinalIgnoreCase)
            ? value / 1000d
            : unit.StartsWith("m", StringComparison.OrdinalIgnoreCase)
                ? value * 60d
                : unit.StartsWith("h", StringComparison.OrdinalIgnoreCase)
                    ? value * 3600d
                    : value;
        return TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.FromDays(7).TotalSeconds));
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string FlattenStrings(JsonElement? data)
    {
        if (!data.HasValue) return string.Empty;
        var values = new List<string>();
        CollectStrings(data.Value, values);
        return string.Join(" ", values);
    }

    private static void CollectStrings(JsonElement element, ICollection<string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                values.Add(element.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    CollectStrings(property.Value, values);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectStrings(item, values);
                break;
        }
    }
}
