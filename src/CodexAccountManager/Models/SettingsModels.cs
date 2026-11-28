namespace CodexAccountManager.Models;

public enum RecoveryState
{
    None,
    PendingUserAction,
    Severe,
}

public sealed class AppSettings
{
    public string? CodexCliPath { get; set; }
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; }
    public bool AutoResetCreditsEnabled { get; set; }
    public int AutoResetCreditsLeadMinutes { get; set; } = 10;
    public DateTimeOffset? LastFullRateLimitRefreshUtc { get; set; }
    public DateTimeOffset? RateLimitBlockedUntilUtc { get; set; }
    public string? RateLimitBlockReason { get; set; }
    public Dictionary<string, DateTimeOffset> LastDetailRefreshUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record RecoveryNotice(
    string TransactionPath,
    string BackupPath,
    string? PreviousEmail,
    string TargetEmail,
    DateTimeOffset CreatedUtc,
    RecoveryState State,
    string StatusMessage,
    bool CanRestorePrevious)
{
    public bool IsSevere => State == RecoveryState.Severe;
}
