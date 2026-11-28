namespace CodexAccountManager.Services;
public sealed partial class AccountManager
{
    /// <summary>Uses the transaction gate so host install/restart excludes all account operations, including automatic credit consumption.</summary>
    public async Task<IDisposable> AcquireHostOperationAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken);
        return new HostLease(_operationGate);
    }
    public async Task InitializeForHostAsync(bool startupEnabled, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken, synchronizeStartup: false);
        _settings.StartWithWindows = startupEnabled;
    }
    private sealed class HostLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? current = gate;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.Release();
    }
}
