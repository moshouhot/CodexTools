using System.Threading;
using System.Windows.Threading;

namespace CodexUpdateManager.Services;

public sealed class SingleInstanceService : IDisposable
{
    private const string MutexName = @"Local\CodexUpdateManager.MainInstance";
    private const string ShowEventName = @"Local\CodexUpdateManager.ShowMainWindow";

    private readonly Mutex mutex;
    private readonly EventWaitHandle showEvent;
    private RegisteredWaitHandle? registeredWait;

    private SingleInstanceService(Mutex mutex, EventWaitHandle showEvent, bool isPrimary)
    {
        this.mutex = mutex;
        this.showEvent = showEvent;
        IsPrimary = isPrimary;
    }

    public bool IsPrimary { get; }

    public static SingleInstanceService Create()
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        return new SingleInstanceService(mutex, showEvent, createdNew);
    }

    public void SignalShowMainWindow() => showEvent.Set();

    public void ListenForShowRequests(Dispatcher dispatcher, Action showMainWindow)
    {
        if (!IsPrimary)
            return;

        registeredWait = ThreadPool.RegisterWaitForSingleObject(
            showEvent,
            (_, _) => dispatcher.BeginInvoke(showMainWindow),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public void Dispose()
    {
        registeredWait?.Unregister(null);
        showEvent.Dispose();
        if (IsPrimary)
        {
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
        mutex.Dispose();
    }
}

