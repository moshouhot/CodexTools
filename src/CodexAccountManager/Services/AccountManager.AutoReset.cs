using System.Text.Json;
using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed partial class AccountManager
{
    private readonly TimeProvider _resetTimeProvider;
    private TaskCompletionSource? _resetUseCompletion;
    private string? _resetOperationsError;
    private volatile bool _autoResetStopRequested;
    private readonly Dictionary<string, DateTimeOffset> _autoNextCheck = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _autoFailures = new(StringComparer.Ordinal);

    public bool IsUsingResetCredit => _resetUseCompletion is { Task.IsCompleted: false };
    public Task WaitForResetCreditOperationAsync() => _resetUseCompletion?.Task ?? Task.CompletedTask;
    public int AutoResetPausedAccountCount => _resetCreditAttempts.Values
        .Where(operation => !operation.AutoPauseAcknowledged &&
            (operation.Status is ResetCreditOperationStatus.Pending or ResetCreditOperationStatus.Unknown ||
             operation.AwaitingQuotaConfirmation))
        .Select(operation => operation.Email).Distinct(StringComparer.Ordinal).Count();
    public string AutoResetStatusText => _resetOperationsError ??
        (AutoResetPausedAccountCount > 0 ? $"{AutoResetPausedAccountCount} 个账号暂停自动用券，需先核对券列表及额度。" :
            "适用于账号库全部账号；周剩余 <90% 时使用最早到期的一张。托盘常驻有效，退出或休眠期间不执行。");

    private async Task LoadResetCreditOperationsAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_paths.ResetCreditOperationsFile)) return;
        try
        {
            var records = await JsonStore.ReadAsync<List<ResetCreditOperation>>(_paths.ResetCreditOperationsFile, cancellationToken)
                ?? throw new JsonException("Missing operation list");
            foreach (var record in records)
            {
                if (record is null || string.IsNullOrWhiteSpace(record.Email) || record.Email != record.Email.Trim().ToLowerInvariant() ||
                    string.IsNullOrWhiteSpace(record.CreditId) || !Guid.TryParse(record.RequestId, out _) ||
                    record.ExpiresAt <= DateTimeOffset.UnixEpoch || !Enum.IsDefined(record.Status) ||
                    !_resetCreditAttempts.TryAdd(record.Email + "\n" + record.CreditId, record))
                    throw new JsonException("Invalid reset operation record");
                if (record.Status == ResetCreditOperationStatus.Pending)
                {
                    record.Status = ResetCreditOperationStatus.Unknown;
                    record.HadTransportFailure = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _resetOperationsError = "用券操作记录无法读取，已暂停使用；请检查 reset-credit-operations.json，勿直接删除未确认记录。";
            _logger.Error(_resetOperationsError, ex);
        }
    }

    private Task SaveResetCreditOperationsAsync(CancellationToken cancellationToken) =>
        JsonStore.WriteAtomicAsync(_paths.ResetCreditOperationsFile, _resetCreditAttempts.Values.ToList(), cancellationToken);

    public async Task SetAutoResetCreditsAsync(bool enabled, int leadMinutes, CancellationToken cancellationToken = default)
    {
        if (leadMinutes is not (5 or 10)) throw new ArgumentOutOfRangeException(nameof(leadMinutes));
        if (!enabled) _autoResetStopRequested = true;
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        var previousEnabled = _settings.AutoResetCreditsEnabled;
        var previousLead = _settings.AutoResetCreditsLeadMinutes;
        try
        {
            _settings.AutoResetCreditsEnabled = enabled;
            _settings.AutoResetCreditsLeadMinutes = leadMinutes;
            await _settingsStore.SaveAsync(_settings, cancellationToken);
            _autoResetStopRequested = !enabled;
            _autoNextCheck.Clear();
            _autoFailures.Clear();
        }
        catch
        {
            _settings.AutoResetCreditsEnabled = previousEnabled;
            _settings.AutoResetCreditsLeadMinutes = previousLead;
            _autoResetStopRequested = !previousEnabled;
            throw;
        }
        finally { _operationGate.Release(); RaiseAccountsChanged(); }
    }

    public void StopAutomaticResetCredits() => _autoResetStopRequested = true;

    public async Task AcknowledgeAutoResetPauseAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (_resetOperationsError is not null) throw new InvalidOperationException(_resetOperationsError);
            var previous = _resetCreditAttempts.Values.Select(operation => (operation, operation.AutoPauseAcknowledged)).ToList();
            try
            {
                foreach (var (operation, _) in previous) operation.AutoPauseAcknowledged = true;
                await SaveResetCreditOperationsAsync(cancellationToken);
            }
            catch
            {
                foreach (var (operation, acknowledged) in previous) operation.AutoPauseAcknowledged = acknowledged;
                throw;
            }
            _autoNextCheck.Clear();
        }
        finally { _operationGate.Release(); RaiseAccountsChanged(); }
    }

    private bool IsAutomaticResetEligible(AccountRecord account, RateLimitResetCredit credit, DateTimeOffset now)
    {
        var weekly = account.Cache?.RateLimits?.FindWeeklyWindow();
        var remaining = credit.ExpiresAt - now;
        var naturalReset = RateLimitTimeUtils.FromUnixTimestampSafe(weekly?.ResetsAt);
        return _settings.AutoResetCreditsEnabled && !_autoResetStopRequested && !RecoveryBlocked &&
            (_settings.RateLimitBlockedUntilUtc is null || _settings.RateLimitBlockedUntilUtc <= now) &&
            weekly is { UsedPercent: >= 0 and <= 100 } && weekly.RemainingPercent < 90 &&
            (naturalReset is null || naturalReset > now) &&
            remaining > TimeSpan.FromSeconds(30) &&
            remaining <= TimeSpan.FromMinutes(_settings.AutoResetCreditsLeadMinutes is 5 ? 5 : 10);
    }

    public async Task<ResetCreditUseOutcome?> TryAutoUseExpiringResetCreditAsync(
        string email, CancellationToken cancellationToken = default)
    {
        email = email.Trim().ToLowerInvariant();
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            var now = _resetTimeProvider.GetUtcNow();
            if (!_settings.AutoResetCreditsEnabled || _autoResetStopRequested || RecoveryBlocked ||
                _resetOperationsError is not null || !_cliInfo.IsAvailable ||
                _settings.RateLimitBlockedUntilUtc > now ||
                (_autoNextCheck.TryGetValue(email, out var nextCheck) && nextCheck > now)) return null;
            var account = _accountStore.Find(email);
            if (account is null) return null;
            _autoNextCheck[email] = now.AddMinutes(1);
            var operations = _resetCreditAttempts.Values.Where(operation => operation.Email == account.NormalizedEmail).ToList();
            var ambiguous = operations.Any(operation => !operation.AutoPauseAcknowledged &&
                operation.Status is ResetCreditOperationStatus.Pending or ResetCreditOperationStatus.Unknown);
            var awaiting = operations.Any(operation => !operation.AutoPauseAcknowledged && operation.AwaitingQuotaConfirmation);

            if (ambiguous || awaiting)
            {
                // Only read while an earlier write is unresolved. Never automatically resend its UUID.
                await RefreshResetCreditsCoreAsync(account, cancellationToken);
                await RefreshAutoResetQuotaCoreAsync(account, cancellationToken);
                if (!ambiguous && account.Cache?.RateLimits?.FindWeeklyWindow()?.RemainingPercent >= 90)
                {
                    foreach (var operation in operations) operation.AwaitingQuotaConfirmation = false;
                    await SaveResetCreditOperationsAsync(cancellationToken);
                }
                return null;
            }

            if (account.Cache?.HasFreshResetCredits(ResetCreditsCacheLifetime, now) != true)
                await RefreshResetCreditsCoreAsync(account, cancellationToken);
            var candidate = FindAutoResetCandidate(account, now);
            if (candidate is null) return null;
            // Refresh quota and credit details under the same gate as consumption; caches only identify candidates.
            await RefreshAutoResetQuotaCoreAsync(account, cancellationToken);
            await RefreshResetCreditsCoreAsync(account, cancellationToken);
            now = _resetTimeProvider.GetUtcNow();
            candidate = FindAutoResetCandidate(account, now);
            if (candidate is null || !IsAutomaticResetEligible(account, candidate, now)) return null;
            var outcome = await UseResetCreditCoreAsync(account, candidate.Id, candidate.ExpiresAt!.Value, true, cancellationToken);
            _autoFailures.Remove(email);
            _logger.Info("自动用券检查完成：" + outcome.Message);
            return outcome;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var failures = _autoFailures.GetValueOrDefault(email) + 1;
            _autoFailures[email] = failures;
            _autoNextCheck[email] = _resetTimeProvider.GetUtcNow().AddMinutes(failures switch { 1 => 1, 2 => 5, _ => 15 });
            if (ex is CodexProtocolException { IsRequestRateLimited: true } throttled)
            {
                _settings.RateLimitBlockedUntilUtc = _resetTimeProvider.GetUtcNow() +
                    (throttled.RetryAfter ?? DefaultRequestRateLimitCooldown);
                _settings.RateLimitBlockReason = "Codex app-server 请求级限流";
                await _settingsStore.SaveAsync(_settings, CancellationToken.None);
            }
            _logger.Error("自动用券检查失败，本轮未继续提交", ex);
            return null;
        }
        finally { _operationGate.Release(); RaiseAccountsChanged(); }
    }

    private RateLimitResetCredit? FindAutoResetCandidate(AccountRecord account, DateTimeOffset now) =>
        account.Cache?.RateLimits?.RateLimitResetCredits is { AvailableCount: > 0, Credits: { } credits }
        ? credits
            .Where(credit => credit.Status == "available" && credit.ResetType == "codex_rate_limits" &&
                !string.IsNullOrWhiteSpace(credit.Id) && credit.ExpiresAt > now &&
                credit.ExpiresAt <= now.AddMinutes(_settings.AutoResetCreditsLeadMinutes is 5 ? 5 : 10) &&
                (!_resetCreditAttempts.TryGetValue(account.NormalizedEmail + "\n" + credit.Id, out var operation) ||
                 operation.Status == ResetCreditOperationStatus.Rejected))
            .OrderBy(credit => credit.ExpiresAt).FirstOrDefault() : null;

    private async Task RefreshAutoResetQuotaCoreAsync(AccountRecord account, CancellationToken cancellationToken)
    {
        var result = await _codexService.QueryRateLimitsAsync(account, _cliInfo.Path!, false, cancellationToken);
        account = await ApplyUpdatedAuthAsync(account, result.UpdatedAuthBytes, result.SourceFingerprint, cancellationToken);
        result.Response.RateLimitResetCredits = account.Cache?.RateLimits?.RateLimitResetCredits;
        await _cacheStore.SaveRateLimitsAsync(account, result.Response, _resetTimeProvider.GetUtcNow(),
            cancellationToken, account.Cache?.ResetCreditsUpdatedUtc);
    }
}
