using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

/// <summary>App-owned scheduling independent of main-window visibility. No writes while disabled.</summary>
public sealed class AutoResetCreditsScheduler(AccountManager manager) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private Task? _loop;
    public event Action<string, ResetCreditUseOutcome>? UseCompleted;

    public void Start() => _loop ??= LoopAsync();

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            await RunOnceAsync(_stop.Token);
            while (await timer.WaitForNextTickAsync(_stop.Token)) await RunOnceAsync(_stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { manager.Logger.Error("自动用券调度停止", ex); }
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        if (!manager.Settings.AutoResetCreditsEnabled || !await _cycleGate.WaitAsync(0, linked.Token)) return;
        try
        {
            foreach (var account in manager.Accounts.OrderBy(account => account.Cache?.RateLimits?
                         .RateLimitResetCredits?.Credits?.Where(credit => credit.Status == "available")
                         .Min(credit => credit.ExpiresAt) ?? DateTimeOffset.MinValue))
            {
                linked.Token.ThrowIfCancellationRequested();
                var outcome = await manager.TryAutoUseExpiringResetCreditAsync(account.Email, linked.Token);
                if (outcome is not null && (outcome.IsSuccess || outcome.IsUnknown))
                    UseCompleted?.Invoke(account.Email, outcome);
            }
        }
        finally { _cycleGate.Release(); }
    }

    public async Task StopAsync()
    {
        manager.StopAutomaticResetCredits();
        _stop.Cancel();
        if (_loop is not null) await _loop;
        await _cycleGate.WaitAsync();
        _cycleGate.Release();
    }

    public void Dispose() { _stop.Cancel(); _stop.Dispose(); }
}
