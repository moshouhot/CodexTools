namespace CodexAccountManager.Models;

public sealed class AccountCache
{
    public string Email { get; set; } = string.Empty;
    public DateTimeOffset? RateLimitsUpdatedUtc { get; set; }
    public RateLimitResponse? RateLimits { get; set; }
    public DateTimeOffset? ResetCreditsUpdatedUtc { get; set; }
    public string? RateLimitsError { get; set; }
    public DateTimeOffset? UsageUpdatedUtc { get; set; }
    public UsageResponse? Usage { get; set; }
    public string? UsageError { get; set; }

    public bool HasFreshUsage(TimeSpan maxAge, DateTimeOffset now) =>
        Usage is not null && UsageUpdatedUtc.HasValue && now - UsageUpdatedUtc.Value <= maxAge;

    public bool HasFreshRateLimits(TimeSpan maxAge, DateTimeOffset now)
    {
        if (RateLimits is null || !RateLimitsUpdatedUtc.HasValue) return false;
        var updated = RateLimitsUpdatedUtc.Value;
        if (now - updated > maxAge) return false;

        var pendingReset = RateLimits.GetEarliestPendingResetUtc(updated);
        if (pendingReset is { } reset && now >= reset + RateLimitTimeUtils.ResetBuffer)
            return false;

        return true;
    }

    public bool HasFreshResetCredits(TimeSpan maxAge, DateTimeOffset now) =>
        ResetCreditsUpdatedUtc.HasValue && now < GetResetCreditsDueUtc(maxAge);

    public DateTimeOffset GetResetCreditsDueUtc(TimeSpan maxAge)
    {
        if (ResetCreditsUpdatedUtc is not { } updated) return DateTimeOffset.MinValue;
        var due = updated + maxAge;
        foreach (var credit in RateLimits?.RateLimitResetCredits?.Credits ?? [])
        {
            if (!string.IsNullOrWhiteSpace(credit.Status) &&
                !string.Equals(credit.Status, "available", StringComparison.OrdinalIgnoreCase))
                continue;
            if (credit.ExpiresAt is not { } expiry || expiry <= updated) continue;
            var expiryDue = expiry + RateLimitTimeUtils.ResetBuffer;
            if (expiryDue < due) due = expiryDue;
        }
        return due;
    }
}

public sealed record AccountCacheEnvelope(
    string Email,
    DateTimeOffset? RateLimitsUpdatedUtc,
    RateLimitResponse? RateLimits,
    DateTimeOffset? ResetCreditsUpdatedUtc,
    string? RateLimitsError,
    DateTimeOffset? UsageUpdatedUtc,
    UsageResponse? Usage,
    string? UsageError);

public sealed record RecoveryTransaction(
    string TransactionId,
    string AuthPath,
    string BackupPath,
    string? PreviousEmail,
    string TargetEmail,
    DateTimeOffset CreatedUtc,
    int SchemaVersion = 1,
    PreviousExistence PreviousExistence = PreviousExistence.Unknown,
    string? PreviousFingerprint = null,
    string? TargetFingerprint = null);
