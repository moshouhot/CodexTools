namespace CodexAccountManager.Services;

public sealed class SingleInstanceService : IDisposable
{
    private readonly Mutex _mutex;
    private bool _ownsMutex;

    public SingleInstanceService()
    {
        var name = $"Local\\CodexAccountManager-{Environment.UserName}";
        _mutex = new Mutex(initiallyOwned: true, name, out _ownsMutex);
    }

    public bool IsPrimaryInstance => _ownsMutex;

    public void Dispose()
    {
        if (!_ownsMutex) return;
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        _mutex.Dispose();
        _ownsMutex = false;
    }
}
