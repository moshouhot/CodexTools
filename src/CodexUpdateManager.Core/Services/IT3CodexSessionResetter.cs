namespace CodexUpdateManager.Core.Services;

public sealed record T3SessionResetOutcome(
    bool Success,
    int ResetCount,
    IReadOnlyList<int> TerminatedPids,
    string? Warning = null,
    string? SkipReason = null);

public interface IT3CodexSessionResetter
{
    Task<int> CountStaleSessionsAsync(CancellationToken cancellationToken = default);
    Task<T3SessionResetOutcome> ResetStaleSessionsAsync(CancellationToken cancellationToken = default);
}
