namespace CodexAccountManager.Models;

public sealed class UsageResponse
{
    public UsageSummary Summary { get; set; } = new();
    public List<DailyUsageBucket>? DailyUsageBuckets { get; set; }
    public ThreadUsage? ThreadUsage { get; set; }
}

public sealed class UsageSummary
{
    public long? LifetimeTokens { get; set; }
    public long? PeakDailyTokens { get; set; }
    public long? LongestRunningTurnSec { get; set; }
    public long? CurrentStreakDays { get; set; }
    public long? LongestStreakDays { get; set; }
}

public sealed class DailyUsageBucket
{
    public string StartDate { get; set; } = string.Empty;
    public long Tokens { get; set; }
}

public sealed class ThreadUsage
{
    public string ThreadId { get; set; } = string.Empty;
    public long EstimatedUsageCreditsMicros { get; set; }
    public long? EstimatedUsageUsdMicros { get; set; }
    public List<ThreadUsageBreakdownGroup> Groups { get; set; } = [];
}

public sealed class ThreadUsageBreakdownGroup
{
    public string? Model { get; set; }
    public string? ReasoningEffort { get; set; }
    public string? Speed { get; set; }
    public long? InputTokens { get; set; }
    public long? CachedInputTokens { get; set; }
    public long? NetNewInputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? TotalTokens { get; set; }
    public long EstimatedUsageCreditsMicros { get; set; }
}
