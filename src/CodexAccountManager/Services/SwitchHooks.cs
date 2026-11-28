namespace CodexAccountManager.Services;

/// <summary>
/// A narrow transaction seam used by deterministic regression tests. Production
/// uses the no-op implementation; it does not alter the switch algorithm.
/// </summary>
public interface IAccountSwitchHooks
{
    Task AfterAtomicReplaceAsync(string targetEmail, bool isRollback, CancellationToken cancellationToken);
}

public sealed class NoOpAccountSwitchHooks : IAccountSwitchHooks
{
    public static readonly NoOpAccountSwitchHooks Instance = new();

    private NoOpAccountSwitchHooks() { }

    public Task AfterAtomicReplaceAsync(string targetEmail, bool isRollback, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
