using System.Windows.Threading;

namespace CodexTools.Desktop;

public sealed class HostSingleInstance : IDisposable
{
    private readonly Mutex mutex;
    private readonly EventWaitHandle show;
    private readonly CancellationTokenSource closing = new();
    private Task? listener;
    public bool IsPrimary { get; }
    public HostSingleInstance(string? isolatedKey = null)
    {
        var key = isolatedKey ?? Environment.UserName;
        mutex = new Mutex(true, @"Local\CodexTools-" + key, out var primary); IsPrimary = primary;
        show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexToolsShow-" + key);
    }
    public void Signal() => show.Set();
    public void Listen(Dispatcher dispatcher, Action callback) => listener = Task.Run(() =>
    {
        while (WaitHandle.WaitAny([show, closing.Token.WaitHandle]) == 0)
            if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvoke(callback);
    });
    public void Dispose()
    {
        closing.Cancel();
        // Dispose wait handles only after WaitAny releases them.
        if (listener is null) { show.Dispose(); closing.Dispose(); }
        else _ = listener.ContinueWith(_ => { show.Dispose(); closing.Dispose(); }, TaskScheduler.Default);
        if (IsPrimary) { try { mutex.ReleaseMutex(); } catch (ApplicationException) { } }
        mutex.Dispose();
    }
}
