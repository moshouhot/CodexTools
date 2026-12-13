using System.Text.Json;

using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public enum CooldownKind
{
    FullRefresh,
    RequestRateLimit,
    Details,
}

public sealed class CooldownException : Exception
{
    public CooldownException(
        string message,
        TimeSpan remaining,
        CooldownKind kind = CooldownKind.FullRefresh) : base(message)
    {
        Remaining = remaining;
        Kind = kind;
    }

    public TimeSpan Remaining { get; }
    public CooldownKind Kind { get; }
}

public sealed record RefreshProgress(int Completed, int Total, string? Email, string Message, bool IsComplete = false);

public sealed record SwitchOutcome(bool Success, string Message, bool RollbackSucceeded = true);

public sealed record LoginOutcome(AccountRecord Account, bool MatchedExpectedEmail, bool UsedDeviceCode);

public sealed class CriticalRecoveryException : Exception
{
    public CriticalRecoveryException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class RecoveryBlockedException : Exception
{
    public RecoveryBlockedException(RecoveryNotice notice) : base(notice.StatusMessage)
    {
        Notice = notice;
    }

    public RecoveryNotice Notice { get; }
}

public sealed partial class AccountManager : IDisposable
{
    public static readonly TimeSpan FullRefreshCooldown = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultRequestRateLimitCooldown = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RateLimitCacheLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RateLimitResetBuffer = RateLimitTimeUtils.ResetBuffer;
    public static readonly TimeSpan UsageCacheLifetime = TimeSpan.FromHours(6);
    public static readonly TimeSpan ResetCreditsCacheLifetime = TimeSpan.FromHours(6);
    public static readonly TimeSpan DetailsCacheLifetime = UsageCacheLifetime;
    public static readonly TimeSpan DetailsRefreshCooldown = TimeSpan.FromSeconds(60);

    private readonly AppPaths _paths;
    private readonly SafeLogger _logger;
    private readonly AuthFileParser _parser;
    private readonly AccountStore _accountStore;
    private readonly CacheStore _cacheStore;
    private readonly SettingsStore _settingsStore;
    private readonly IStartupRegistration _startupRegistration;
    private readonly ICodexService _codexService;
    private readonly IAccountSwitchHooks _switchHooks;
    private readonly AuthFileWatcher _watcher;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly Dictionary<string, ResetCreditOperation> _resetCreditAttempts = new(StringComparer.Ordinal);
    private AppSettings _settings = new();
    private bool _initialized;
    private bool _disposed;
    private string? _currentDefaultEmail;
    private string? _currentAuthError;
    private RecoveryNotice? _recoveryNotice;
    private CodexCliInfo _cliInfo = new(null, null, "未检测");

    public AccountManager(
        AppPaths paths,
        SafeLogger logger,
        ICodexService? codexService = null,
        IAccountSwitchHooks? switchHooks = null,
        IStartupRegistration? startupRegistration = null,
        TimeProvider? resetTimeProvider = null,
        ICredentialPersistenceHooks? persistenceHooks = null)
    {
        _paths = paths;
        _persistenceHooks = persistenceHooks;
        _resetTimeProvider = resetTimeProvider ?? TimeProvider.System;
        _logger = logger;
        _parser = new AuthFileParser();
        _accountStore = new AccountStore(paths, _parser, logger);
        _cacheStore = new CacheStore(paths, logger);
        _settingsStore = new SettingsStore(paths, logger);
        _startupRegistration = startupRegistration ?? new WindowsStartupRegistration();
        var locator = new CodexCliLocator(logger);
        _codexService = codexService ?? new CodexService(paths, _parser, locator, logger);
        _switchHooks = switchHooks ?? NoOpAccountSwitchHooks.Instance;
        Transfer = new AccountTransferService(paths, _accountStore, _parser, logger)
        { OperationGate = _operationGate, AfterImport = AfterImportCredentialAsync, SaveCandidate = SaveCredentialCandidateAsync };
        _watcher = new AuthFileWatcher(paths, logger, OnExternalAuthFileChangedAsync);
    }

    public event EventHandler? AccountsChanged;
    public event Action<byte[]>? AuthFileReplaced;

    public AppPaths Paths => _paths;
    public SafeLogger Logger => _logger;
    public AccountTransferService Transfer { get; }
    public IReadOnlyList<AccountRecord> Accounts => _accountStore.Snapshot()
        .Concat(_candidateAccounts.Values.Where(a => _accountStore.Find(a.Email) is null)).ToList();
    public string? CurrentDefaultEmail => _currentDefaultEmail;
    public string? CurrentAuthError => _currentAuthError;
    public RecoveryNotice? RecoveryNotice => _recoveryNotice;
    public bool RecoveryBlocked => _recoveryNotice is not null;
    public string? RecoveryStatusMessage => _recoveryNotice?.StatusMessage;
    public bool CanRestorePreviousRecovery => _recoveryNotice?.CanRestorePrevious == true;
    public CodexCliInfo CliInfo => _cliInfo;
    public DateTimeOffset? RateLimitBlockedUntilUtc => _settings.RateLimitBlockedUntilUtc;
    public AppSettings Settings => _settings;
    public bool StartWithWindows => _settings.StartWithWindows;
    public bool MinimizeToTray => _settings.MinimizeToTray;

    /// <summary>
    /// Reloads per-account caches from disk after an import has written new
    /// cache files, then refreshes account cards.
    /// </summary>
    public async Task ReloadCachesAsync(CancellationToken cancellationToken = default)
    {
        await _cacheStore.LoadIntoAsync(_accountStore.Snapshot(), cancellationToken);
        RaiseAccountsChanged();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default, bool synchronizeStartup = true)
    {
        if (_initialized) return;
        _paths.EnsureDirectories();
        _paths.CleanupStaleTempDirectories(TimeSpan.FromHours(1));
        _settings = await _settingsStore.LoadAsync(cancellationToken);
        if (synchronizeStartup && _settings.StartWithWindows)
        {
            try
            {
                _startupRegistration.SetEnabled(true);
            }
            catch (Exception ex)
            {
                _logger.Warn($"同步开机自启设置失败：{ex.Message}");
            }
        }
        await _accountStore.LoadAsync(cancellationToken);
        await _cacheStore.LoadIntoAsync(_accountStore.Snapshot(), cancellationToken);
        await LoadResetCreditOperationsAsync(cancellationToken);
        await LoadCredentialStatesAsync(cancellationToken);
        await InspectRecoveryAsync(cancellationToken);
        await SyncCurrentAuthCoreAsync(cancellationToken);
        _cliInfo = await Task.Run(
            () => _codexService.DetectCli(_settings.CodexCliPath),
            cancellationToken);
        _watcher.Start();
        _initialized = true;
        RaiseAccountsChanged();
    }

    public async Task RefreshAllRateLimitsAsync(
        IProgress<RefreshProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool forceRateLimits = false)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var accounts = _accountStore.Snapshot();
            if (accounts.Count == 0)
            {
                progress?.Report(new(0, 0, null, "账号库为空。", IsComplete: true));
                return;
            }

            var hasExpiredWork = forceRateLimits || accounts.Any(account =>
                !HasFreshRateLimitCache(account, now) || !HasFreshResetCreditsCache(account, now));
            if (!hasExpiredWork)
            {
                progress?.Report(new(accounts.Count, accounts.Count, null, "所有账号额度缓存仍然有效。", IsComplete: true));
                return;
            }

            if (_settings.RateLimitBlockedUntilUtc is { } blockedUntil)
            {
                if (blockedUntil > now)
                {
                    var remaining = blockedUntil - now;
                    var reason = string.IsNullOrWhiteSpace(_settings.RateLimitBlockReason)
                        ? "检测到请求级限流"
                        : _settings.RateLimitBlockReason;
                    throw new CooldownException(
                        $"{reason}，还需等待 {FormatDuration(remaining)}，本次不会发送额度请求。",
                        remaining,
                        CooldownKind.RequestRateLimit);
                }

                _settings.RateLimitBlockedUntilUtc = null;
                _settings.RateLimitBlockReason = null;
            }

            if (!forceRateLimits && _settings.LastFullRateLimitRefreshUtc is { } last)
            {
                var elapsed = now - last;
                if (elapsed < FullRefreshCooldown)
                {
                    var remaining = FullRefreshCooldown - elapsed;
                    throw new CooldownException($"额度查询还需等待 {FormatDuration(remaining)}。", remaining, CooldownKind.FullRefresh);
                }
            }

            var needsRateLimitQuery = forceRateLimits || accounts.Any(account => !HasFreshRateLimitCache(account, now));
            if (needsRateLimitQuery && !_cliInfo.IsAvailable)
                throw new InvalidOperationException("未检测到兼容的 Codex CLI，暂时无法查询额度。");

            var completed = 0;
            var requestSent = false;
            var requestRateLimitTriggered = false;
            for (var index = 0; index < accounts.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var account = accounts[index];
                var rateLimitsExpired = forceRateLimits || !HasFreshRateLimitCache(account, now);
                var resetCreditsExpired = forceRateLimits || !HasFreshResetCreditsCache(account, now);
                if (!rateLimitsExpired && !resetCreditsExpired)
                {
                    completed++;
                    progress?.Report(new(completed, accounts.Count, account.Email,
                        $"使用缓存 {account.Email}（最近 {FormatCacheAge(account.Cache!.RateLimitsUpdatedUtc!.Value)} 更新）"));
                    continue;
                }

                progress?.Report(new(completed, accounts.Count, account.Email,
                    rateLimitsExpired ? $"正在查询 {account.Email}…" : $"正在更新 {account.Email} 的 Reset Credits…"));
                try
                {
                    requestSent = true;
                    var resetCreditsFailed = false;
                    if (rateLimitsExpired)
                    {
                        var previousRateLimits = account.Cache?.RateLimits;
                        var result = await _codexService.QueryRateLimitsAsync(
                            account,
                            _cliInfo.Path!,
                            includeResetCredits: resetCreditsExpired,
                            cancellationToken);
                        account = await ApplyUpdatedAuthAsync(account, result.UpdatedAuthBytes, result.SourceFingerprint, cancellationToken);
                        var resetCreditsUpdatedUtc = result.ResetCreditsUpdatedUtc;
                        if (!resetCreditsExpired && ShouldRefreshResetCredits(previousRateLimits, result.Response))
                        {
                            resetCreditsExpired = true;
                            var resetResult = await _codexService.QueryResetCreditsAsync(account, cancellationToken);
                            if (resetResult.Summary is not null)
                            {
                                result.Response.RateLimitResetCredits = resetResult.Summary;
                                resetCreditsUpdatedUtc = resetResult.QueriedUtc;
                            }
                        }
                        resetCreditsFailed = resetCreditsExpired && !resetCreditsUpdatedUtc.HasValue;
                        if (resetCreditsFailed && account.Cache?.HasFreshResetCredits(ResetCreditsCacheLifetime, now) == true)
                            account.Cache.ResetCreditsUpdatedUtc = null;
                        await _cacheStore.SaveRateLimitsAsync(
                            account,
                            result.Response,
                            DateTimeOffset.UtcNow,
                            cancellationToken,
                            resetCreditsUpdatedUtc);
                    }
                    else
                    {
                        var result = await _codexService.QueryResetCreditsAsync(account, cancellationToken);
                        await _cacheStore.SaveResetCreditsAsync(
                            account,
                            result.Summary,
                            result.QueriedUtc,
                            cancellationToken);
                        resetCreditsFailed = result.Summary is null;
                    }

                    account.Health = resetCreditsFailed ? AccountHealth.QueryFailed : AccountHealth.Ready;
                    account.LastError = resetCreditsFailed ? "读取重置次数失败，已保留上次数据，请稍后重试。" : null;
                    if (resetCreditsFailed) _logger.Warn(account.LastError!);
                    completed++;
                    progress?.Report(new(completed, accounts.Count, account.Email,
                        resetCreditsFailed ? $"{account.Email} 重置次数读取失败，继续下一个账号。" : $"已完成 {account.Email}"));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var safeError = SafeLogger.Redact(GetUserError(ex));
                    await _cacheStore.SaveRateLimitErrorAsync(account, safeError, cancellationToken);
                    account.Health = IsAuthFailure(ex) ? AccountHealth.NeedsLogin : AccountHealth.QueryFailed;
                    account.LastError = safeError;
                    completed++;
                    _logger.Error("查询账号额度失败", ex);

                    if (ex is CodexProtocolException { IsRequestRateLimited: true } rateLimitException)
                    {
                        var retryAfter = rateLimitException.RetryAfter ?? DefaultRequestRateLimitCooldown;
                        var until = DateTimeOffset.UtcNow + retryAfter;
                        if (_settings.RateLimitBlockedUntilUtc is not { } existingUntil || existingUntil < until)
                            _settings.RateLimitBlockedUntilUtc = until;
                        _settings.RateLimitBlockReason = "Codex app-server 请求级限流";
                        requestRateLimitTriggered = true;
                        progress?.Report(new(completed, accounts.Count, account.Email,
                            $"请求级限流，已停止本轮；{FormatDuration(_settings.RateLimitBlockedUntilUtc.Value - DateTimeOffset.UtcNow)} 内不会再次请求。"));
                        break;
                    }

                    progress?.Report(new(completed, accounts.Count, account.Email, $"{account.Email} 查询失败，继续下一个账号。"));
                }

                if (index < accounts.Count - 1)
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }

            if (requestSent)
                _settings.LastFullRateLimitRefreshUtc = DateTimeOffset.UtcNow;
            await _settingsStore.SaveAsync(_settings, cancellationToken);
            progress?.Report(new(
                completed,
                accounts.Count,
                null,
                requestRateLimitTriggered ? "额度刷新已停止：请求级限流，已进入全局冷却。" : "额度刷新完成。",
                IsComplete: true));
            RaiseAccountsChanged();
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public bool HasExpiredRateLimitCache() =>
        GetNextRateLimitRefreshUtc() is { } due && due <= DateTimeOffset.UtcNow;

    public bool HasExpiredRateLimitQueryFailures()
    {
        var now = DateTimeOffset.UtcNow;
        return _accountStore.Snapshot().Any(account =>
            (account.Health is AccountHealth.QueryFailed or AccountHealth.NeedsLogin) &&
            (!HasFreshRateLimitCache(account, now) || !HasFreshResetCreditsCache(account, now)));
    }

    public DateTimeOffset? GetNextRateLimitRefreshUtc()
    {
        DateTimeOffset? next = null;
        foreach (var account in _accountStore.Snapshot())
        {
            var cache = account.Cache;
            var rateLimitsDue = cache?.RateLimits is not null && cache.RateLimitsUpdatedUtc is { } rateUpdated
                ? GetRateLimitsDueUtc(cache.RateLimits, rateUpdated)
                : DateTimeOffset.MinValue;
            var resetCreditsDue = cache?.GetResetCreditsDueUtc(ResetCreditsCacheLifetime) ?? DateTimeOffset.MinValue;
            var accountDue = rateLimitsDue <= resetCreditsDue ? rateLimitsDue : resetCreditsDue;
            if (next is null || accountDue < next)
                next = accountDue;
        }
        return next;
    }

    public static DateTimeOffset GetRateLimitsDueUtc(RateLimitResponse rateLimits, DateTimeOffset rateUpdated)
    {
        var normalDue = rateUpdated + RateLimitCacheLifetime;
        var pendingReset = rateLimits.GetEarliestPendingResetUtc(rateUpdated);
        if (pendingReset is not null)
        {
            var resetDue = pendingReset.Value + RateLimitResetBuffer;
            if (resetDue < normalDue)
                return resetDue;
        }
        return normalDue;
    }

    private static bool HasFreshRateLimitCache(AccountRecord account, DateTimeOffset now) =>
        account.Cache?.HasFreshRateLimits(RateLimitCacheLifetime, now) == true;

    private static bool HasFreshResetCreditsCache(AccountRecord account, DateTimeOffset now) =>
        account.Cache?.HasFreshResetCredits(ResetCreditsCacheLifetime, now) == true;

    private static bool ShouldRefreshResetCredits(RateLimitResponse? previous, RateLimitResponse current)
    {
        if (previous is null) return false;
        if (current.RateLimitResetCredits is { } incoming &&
            previous.RateLimitResetCredits?.AvailableCount != incoming.AvailableCount)
            return true;
        return Increased(previous.Find5HourWindow(), current.Find5HourWindow()) ||
            Increased(previous.FindWeeklyWindow(), current.FindWeeklyWindow());

        static bool Increased(RateLimitWindow? before, RateLimitWindow? after) =>
            before is not null && after is not null && after.RemainingPercent > before.RemainingPercent;
    }

    private static string FormatCacheAge(DateTimeOffset updatedUtc)
    {
        var age = DateTimeOffset.UtcNow - updatedUtc;
        if (age < TimeSpan.FromMinutes(1)) return "刚刚";
        if (age < TimeSpan.FromHours(1)) return $"{(int)age.TotalMinutes} 分钟前";
        return $"{(int)age.TotalHours} 小时前";
    }

    public async Task<AccountCache> RefreshDetailsAsync(
        string email,
        bool force,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            var account = _accountStore.Find(email)
                ?? throw new InvalidOperationException("账号已不在账号库中。");
            account.Cache ??= await _cacheStore.ReadAsync(account.Email, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            if (!force &&
                account.Cache.HasFreshRateLimits(RateLimitCacheLifetime, now) &&
                account.Cache.HasFreshUsage(UsageCacheLifetime, now) &&
                account.Cache.HasFreshResetCredits(ResetCreditsCacheLifetime, now))
                return account.Cache;

            if (force && _settings.LastDetailRefreshUtc.TryGetValue(account.NormalizedEmail, out var last))
            {
                var elapsed = now - last;
                if (elapsed < DetailsRefreshCooldown)
                    throw new CooldownException(
                        $"该账号详情还需等待 {FormatDuration(DetailsRefreshCooldown - elapsed)}。",
                        DetailsRefreshCooldown - elapsed,
                        CooldownKind.Details);
            }

            if (!_cliInfo.IsAvailable)
                throw new InvalidOperationException("未检测到兼容的 Codex CLI，暂时无法查询用量。");

            try
            {
                var result = await _codexService.QueryDetailsAsync(account, _cliInfo.Path!, cancellationToken);
                account = await ApplyUpdatedAuthAsync(account, result.UpdatedAuthBytes, result.SourceFingerprint, cancellationToken);
                var resetCreditsFailed = result.RateLimits is not null && !result.ResetCreditsUpdatedUtc.HasValue;
                if (resetCreditsFailed && account.Cache?.HasFreshResetCredits(ResetCreditsCacheLifetime, now) == true)
                    account.Cache.ResetCreditsUpdatedUtc = null;
                if (result.RateLimits is not null)
                    await _cacheStore.SaveRateLimitsAsync(
                        account,
                        result.RateLimits,
                        DateTimeOffset.UtcNow,
                        cancellationToken,
                        result.ResetCreditsUpdatedUtc);
                if (result.Usage is not null)
                    await _cacheStore.SaveUsageAsync(account, result.Usage, DateTimeOffset.UtcNow, cancellationToken);
                account.Health = resetCreditsFailed ? AccountHealth.QueryFailed : AccountHealth.Ready;
                account.LastError = resetCreditsFailed ? "读取重置次数失败，已保留上次数据，请稍后重试。" : null;
                _settings.LastDetailRefreshUtc[account.NormalizedEmail] = DateTimeOffset.UtcNow;
                await _settingsStore.SaveAsync(_settings, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var safeError = SafeLogger.Redact(GetUserError(ex));
                await _cacheStore.SaveUsageErrorAsync(account, safeError, cancellationToken);
                account.Health = IsAuthFailure(ex) ? AccountHealth.NeedsLogin : AccountHealth.QueryFailed;
                account.LastError = safeError;
                _logger.Error("查询账号用量失败", ex);
                throw;
            }

            RaiseAccountsChanged();
            return account.Cache!;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<RateLimitResetCreditsSummary> RefreshResetCreditsAsync(
        string email,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            var account = _accountStore.Find(email)
                ?? throw new InvalidOperationException("账号已不在账号库中。");
            return await RefreshResetCreditsCoreAsync(account, cancellationToken);
        }
        finally
        {
            RaiseAccountsChanged();
            _operationGate.Release();
        }
    }

    private async Task<RateLimitResetCreditsSummary> RefreshResetCreditsCoreAsync(
        AccountRecord account,
        CancellationToken cancellationToken)
    {
        account.Cache ??= await _cacheStore.ReadAsync(account.Email, cancellationToken);
        account.Cache.ResetCreditsUpdatedUtc = null;
        try
        {
            var result = await _codexService.QueryResetCreditsAsync(account, cancellationToken);
            if (result.Summary is null)
                throw new InvalidOperationException("读取重置券失败，请刷新或重新登录后重试。");
            // A fresh response must not inherit expiry details from an older count-only cache.
            account.Cache.RateLimits ??= new RateLimitResponse();
            account.Cache.RateLimits.RateLimitResetCredits = result.Summary;
            await _cacheStore.SaveResetCreditsAsync(account, result.Summary, result.QueriedUtc, cancellationToken);
            account.LastError = null;
            account.Health = AccountHealth.Ready;
            return result.Summary;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            account.Health = AccountHealth.QueryFailed;
            account.LastError = "读取重置券失败，请刷新或重新登录后重试。";
            await _cacheStore.SaveRateLimitErrorAsync(account, account.LastError, cancellationToken);
            throw;
        }
    }

    public async Task<ResetCreditUseOutcome> UseResetCreditAsync(
        string email,
        string creditId,
        DateTimeOffset expectedExpiresAt,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            var account = _accountStore.Find(email)
                ?? throw new InvalidOperationException("账号已不在账号库中。");
            return await UseResetCreditCoreAsync(account, creditId, expectedExpiresAt, false, cancellationToken);
        }
        finally
        {
            RaiseAccountsChanged();
            _operationGate.Release();
        }
    }

    private async Task<ResetCreditUseOutcome> UseResetCreditCoreAsync(
        AccountRecord account, string creditId, DateTimeOffset expectedExpiresAt,
        bool automatic, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _resetUseCompletion = completion;
        try
        {
            if (_resetOperationsError is not null) throw new InvalidOperationException(_resetOperationsError);
            if (_recoveryNotice is not null) throw new RecoveryBlockedException(_recoveryNotice);
            var attemptKey = account.NormalizedEmail + "\n" + creditId;
            if (_resetCreditAttempts.TryGetValue(attemptKey, out var previous) && previous.Completed)
                return new(false, false, "这张重置券已使用，请刷新券列表。");
            if (_resetCreditAttempts.Values.Any(operation => operation.Email == account.NormalizedEmail &&
                operation.CreditId != creditId && !operation.AutoPauseAcknowledged &&
                operation.Status is ResetCreditOperationStatus.Pending or ResetCreditOperationStatus.Unknown))
                return new(false, true, "该账号有结果未确认的用券记录，请先核对或显式重试原券。");

            var current = await RefreshResetCreditsCoreAsync(account, cancellationToken);
            var selected = current.Credits?.SingleOrDefault(credit => credit.Id == creditId);
            if (current.AvailableCount <= 0 || selected is null || string.IsNullOrWhiteSpace(selected.Id) ||
                selected.Status != "available" || selected.ResetType != "codex_rate_limits" ||
                selected.ExpiresAt is not { } expiry || expiry <= _resetTimeProvider.GetUtcNow() || expiry != expectedExpiresAt)
                return new(false, false, "所选重置券已过期、已使用或信息已变化。请刷新后重新确认。");
            if (automatic && (!IsAutomaticResetEligible(account, selected, _resetTimeProvider.GetUtcNow()) ||
                FindAutoResetCandidate(account, _resetTimeProvider.GetUtcNow())?.Id != selected.Id))
                return new(false, false, "自动用券条件已变化，本次未使用。");

            cancellationToken.ThrowIfCancellationRequested();
            var attempt = previous is { Status: ResetCreditOperationStatus.Unknown or ResetCreditOperationStatus.Pending }
                ? previous : new ResetCreditOperation
                {
                    Email = account.NormalizedEmail, CreditId = creditId, ExpiresAt = expectedExpiresAt,
                    RequestId = Guid.NewGuid().ToString(),
                };
            // Persist invalidation before the write so restarting cannot treat pre-use data as fresh.
            account.Cache!.ResetCreditsUpdatedUtc = null;
            account.Cache.RateLimitsUpdatedUtc = null;
            if (account.Cache.RateLimits?.RateLimitResetCredits is { } beforeUse)
                account.Cache.RateLimits.RateLimitResetCredits = new() { AvailableCount = beforeUse.AvailableCount };
            await _cacheStore.SaveRateLimitErrorAsync(account, "重置券操作后的数据需要重新读取。", cancellationToken);
            attempt.Status = ResetCreditOperationStatus.Pending;
            attempt.SubmittedUtc = _resetTimeProvider.GetUtcNow();
            attempt.IsAutomatic = automatic;
            attempt.AutoPauseAcknowledged = false;
            _resetCreditAttempts[attemptKey] = attempt;
            await SaveResetCreditOperationsAsync(cancellationToken);
            ResetCreditConsumeResult result;
            try
            {
                // Once submitted, finish reconciliation even if the dialog's lifetime token is cancelled.
                result = await _codexService.ConsumeResetCreditAsync(
                    account, creditId, attempt.RequestId, CancellationToken.None);
            }
            catch (Exception ex) when (ex is AuthDataException or IOException or UnauthorizedAccessException)
            {
                result = new(ResetCreditConsumeCode.Rejected);
            }
            catch (Exception ex)
            {
                _logger.Error("使用重置券未收到可确认的结果", ex);
                result = new(ResetCreditConsumeCode.Unknown);
            }

            var succeeded = result.Code == ResetCreditConsumeCode.Reset ||
                (result.Code == ResetCreditConsumeCode.AlreadyRedeemed && attempt.HadTransportFailure);
            var unknown = result.Code == ResetCreditConsumeCode.Unknown;
            if (succeeded || result.Code == ResetCreditConsumeCode.AlreadyRedeemed)
            {
                attempt.Status = ResetCreditOperationStatus.Completed;
                attempt.AwaitingQuotaConfirmation = true;
            }
            else if (unknown)
            {
                attempt.Status = ResetCreditOperationStatus.Unknown;
                attempt.HadTransportFailure = true;
            }
            else
                attempt.Status = ResetCreditOperationStatus.Rejected;
            try { await SaveResetCreditOperationsAsync(CancellationToken.None); }
            catch (Exception ex)
            {
                _resetOperationsError = "用券结果保存失败，自动用券已暂停，请核对本地操作记录。";
                _logger.Error(_resetOperationsError, ex);
            }

            if (succeeded || unknown || result.Code == ResetCreditConsumeCode.AlreadyRedeemed)
            {
                account.Cache!.ResetCreditsUpdatedUtc = null;
                account.Cache.RateLimitsUpdatedUtc = null;
                if (account.Cache.RateLimits?.RateLimitResetCredits is { } cached)
                    account.Cache.RateLimits.RateLimitResetCredits = new() { AvailableCount = cached.AvailableCount };
            }
            var refreshed = await ReconcileResetCreditUseAsync(account);
            if (refreshed && account.Cache?.RateLimits?.FindWeeklyWindow()?.RemainingPercent >= 90)
            {
                attempt.AwaitingQuotaConfirmation = false;
                try { await SaveResetCreditOperationsAsync(CancellationToken.None); }
                catch (Exception ex) { _resetOperationsError = "用券记录保存失败，请核对后再使用。"; _logger.Error(_resetOperationsError, ex); }
            }
            var message = result.Code switch
            {
                ResetCreditConsumeCode.Reset => "已使用所选重置券，5 小时和每周额度已完全重置。",
                ResetCreditConsumeCode.AlreadyRedeemed when succeeded => "已确认上次使用成功，5 小时和每周额度已完全重置。",
                ResetCreditConsumeCode.AlreadyRedeemed => "这张重置券已使用，本次没有再次使用。",
                ResetCreditConsumeCode.NoCredit => "所选重置券已不可用，请查看最新券列表。",
                ResetCreditConsumeCode.NothingToReset => "当前没有需要重置的额度，重置券未使用。",
                ResetCreditConsumeCode.Rejected => "使用请求未被接受，请刷新或重新登录后重试。",
                _ => "使用结果暂时无法确认，请先刷新并核对券列表和额度，再决定是否重试。",
            };
            if (!refreshed) message += " 最新券列表或额度暂未完整读回，请稍后刷新。";
            return new(succeeded, unknown, message);
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    private async Task<bool> ReconcileResetCreditUseAsync(AccountRecord account)
    {
        var creditsRefreshed = false;
        var quotaRefreshed = false;
        try
        {
            await RefreshResetCreditsCoreAsync(account, CancellationToken.None);
            creditsRefreshed = true;
        }
        catch (Exception ex)
        {
            _logger.Error("使用重置券后读取券列表失败", ex);
        }
        try
        {
            if (_cliInfo.IsAvailable)
            {
                var result = await _codexService.QueryRateLimitsAsync(account, _cliInfo.Path!,
                    includeResetCredits: false, CancellationToken.None);
                account = await ApplyUpdatedAuthAsync(account, result.UpdatedAuthBytes, result.SourceFingerprint, CancellationToken.None);
                result.Response.RateLimitResetCredits = account.Cache?.RateLimits?.RateLimitResetCredits;
                await _cacheStore.SaveRateLimitsAsync(account, result.Response, DateTimeOffset.UtcNow,
                    CancellationToken.None, account.Cache?.ResetCreditsUpdatedUtc);
                quotaRefreshed = true;
            }
        }
        catch (Exception ex)
        {
            _logger.Error("使用重置券后读取额度失败", ex);
        }

        if (creditsRefreshed && quotaRefreshed) return true;
        account.Health = AccountHealth.QueryFailed;
        account.LastError = "使用重置券后的最新数据暂未完整读回，请稍后刷新。";
        try
        {
            await _cacheStore.SaveRateLimitErrorAsync(account, account.LastError, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Error("保存重置券刷新状态失败", ex);
        }
        return false;
    }

    public AccountCache? GetCachedDetails(string email) =>
        _accountStore.Find(email)?.Cache;

    public async Task<LoginOutcome> LoginAsync(
        string? expectedEmail,
        IProgress<LoginProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (!_cliInfo.IsAvailable)
                throw new InvalidOperationException("未检测到兼容的 Codex CLI，无法启动隔离登录。");

            var versions = new Dictionary<string, string?>();
            foreach (var known in _accountStore.Snapshot())
                versions[known.NormalizedEmail] = Fingerprint(await ReadOptionalAsync(known.AuthFilePath, cancellationToken));
            var result = await _codexService.LoginAsync(
                _cliInfo.Path!,
                expectedEmail,
                progress,
                cancellationToken);
            if (!result.AuthInfo.IsChatGpt)
                throw new AuthDataException(result.AuthInfo.Error ?? "登录结果无法识别。");

            var email = result.AuthInfo.NormalizedEmail;
            var cas = await _accountStore.UpsertRawIfAsync(result.AuthBytes, email, versions.GetValueOrDefault(email), cancellationToken);
            if (cas.Outcome is not (UpsertOutcome.Applied or UpsertOutcome.SkippedUnchanged))
                await SaveCredentialCandidateAsync(result.AuthBytes, "登录", cancellationToken);
            var account = cas.Record ?? _accountStore.Find(email) ?? _candidateAccounts[email];
            await RecomputeCredentialStateCoreAsync(email, false, cancellationToken);
            account.Cache ??= await _cacheStore.ReadAsync(account.Email, cancellationToken);
            account.Health = AccountHealth.Ready;
            account.LastError = null;
            var matched = string.IsNullOrWhiteSpace(expectedEmail) ||
                          account.NormalizedEmail == expectedEmail.Trim().ToLowerInvariant();
            RaiseAccountsChanged();
            return new(account, matched, result.UsedDeviceCode);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<SwitchOutcome> SwitchAccountAsync(string email, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try { return await SwitchCredentialCoreAsync(email, null, null, cancellationToken); }
        finally { _operationGate.Release(); }
    }

    public async Task RedetectCliAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        _cliInfo = await Task.Run(
            () => _codexService.DetectCli(_settings.CodexCliPath),
            cancellationToken);
        RaiseAccountsChanged();
    }

    public async Task SetStartWithWindowsAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var previous = _settings.StartWithWindows;
        _startupRegistration.SetEnabled(enabled);
        try
        {
            _settings.StartWithWindows = enabled;
            await _settingsStore.SaveAsync(_settings, cancellationToken);
        }
        catch
        {
            try { _startupRegistration.SetEnabled(previous); } catch { }
            _settings.StartWithWindows = previous;
            throw;
        }
    }

    public async Task SetMinimizeToTrayAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var previous = _settings.MinimizeToTray;
        _settings.MinimizeToTray = enabled;
        try
        {
            await _settingsStore.SaveAsync(_settings, cancellationToken);
        }
        catch
        {
            _settings.MinimizeToTray = previous;
            throw;
        }
    }

    public async Task SyncCurrentAuthAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            await SyncCurrentAuthCoreAsync(cancellationToken);
            RaiseAccountsChanged();
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task OnExternalAuthFileChangedAsync()
    {
        if (_disposed || !_initialized) return;
        try
        {
            await _operationGate.WaitAsync();
            try
            {
                await SyncCurrentAuthCoreAsync(CancellationToken.None);
                RaiseAccountsChanged();
            }
            finally
            {
                _operationGate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.Error("自动同步外部认证变化失败", ex);
        }
    }

    private async Task SyncCurrentAuthCoreAsync(CancellationToken cancellationToken, bool acceptExternalUpdate = true)
    {
        if (!File.Exists(_paths.AuthFile))
        {
            _currentDefaultEmail = null;
            _currentAuthError = null;
            return;
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(_paths.AuthFile, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _currentDefaultEmail = null;
            _currentAuthError = "无法读取当前认证文件：" + ex.Message;
            _logger.Error("读取当前认证文件失败", ex);
            return;
        }

        var info = _parser.ParseBytes(bytes);
        if (!info.IsChatGpt)
        {
            _currentDefaultEmail = null;
            _currentAuthError = info.Error ?? "当前认证方式暂不支持。";
            return;
        }

        await RecomputeCredentialStateCoreAsync(info.NormalizedEmail, acceptExternalUpdate, cancellationToken);
        var account = _accountStore.Find(info.NormalizedEmail);
        if (account is not null) account.Cache ??= await _cacheStore.ReadAsync(account.Email, cancellationToken);
        _currentDefaultEmail = info.NormalizedEmail;
        _currentAuthError = null;
    }

    private async Task<AccountRecord> ApplyUpdatedAuthAsync(
        AccountRecord account,
        byte[]? updatedAuthBytes,
        string? sourceFingerprint,
        CancellationToken cancellationToken)
    {
        if (updatedAuthBytes is null || sourceFingerprint is null) return account;
        var updated = _parser.ParseBytes(updatedAuthBytes);
        if (!updated.IsChatGpt || updated.NormalizedEmail != account.NormalizedEmail)
            return account;
        var cas = await _accountStore.UpsertRawIfAsync(updatedAuthBytes, account.NormalizedEmail, sourceFingerprint, cancellationToken);
        if (cas.Outcome is UpsertOutcome.Applied or UpsertOutcome.SkippedUnchanged)
            await RecomputeCredentialStateCoreAsync(account.NormalizedEmail, false, cancellationToken);
        return cas.Record ?? account;
    }

    private async Task InspectRecoveryAsync(CancellationToken cancellationToken)
    {
        _recoveryNotice = null;
        if (await InspectAbandonProgressAsync(cancellationToken)) return;
        var transactionPaths = Directory.EnumerateFiles(_paths.RecoveryDirectory, "switch-*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(File.GetLastWriteTimeUtc)
            .ToList();

        foreach (var transactionPath in transactionPaths)
        {
            RecoveryTransaction? transaction;
            try
            {
                transaction = await JsonStore.ReadAsync<RecoveryTransaction>(transactionPath, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.Error("读取未完成切换事务失败", ex);
                _recoveryNotice = new(
                    transactionPath,
                    _paths.RecoveryDirectory,
                    null,
                    "未知账号",
                    File.GetLastWriteTimeUtc(transactionPath),
                    RecoveryState.Severe,
                    "恢复事务标记无法读取，已进入严重恢复状态；未自动修改真实认证文件。",
                    false);
                return;
            }

            if (transaction is null || string.IsNullOrWhiteSpace(transaction.TargetEmail))
            {
                _recoveryNotice = new(
                    transactionPath,
                    _paths.RecoveryDirectory,
                    null,
                    "未知账号",
                    File.GetLastWriteTimeUtc(transactionPath),
                    RecoveryState.Severe,
                    "恢复事务标记不完整，已进入严重恢复状态；未自动修改真实认证文件。",
                    false);
                return;
            }

            var assessment = await AssessRecoveryAsync(transaction, cancellationToken);
            if (assessment.AutoResolved)
            {
                if (!TryFinalizeRecovery(transactionPath, transaction.BackupPath))
                {
                    _recoveryNotice = new(
                        transactionPath,
                        transaction.BackupPath,
                        transaction.PreviousEmail,
                        transaction.TargetEmail,
                        transaction.CreatedUtc,
                        RecoveryState.PendingUserAction,
                        $"已安全识别恢复事务状态（{assessment.StatusMessage}），但清理标记失败；后续切换已锁定。",
                        assessment.CanRestorePrevious);
                    return;
                }

                _logger.Info($"已安全识别并清理恢复事务：{assessment.StatusMessage}");
                continue;
            }

            _recoveryNotice = new(
                transactionPath,
                transaction.BackupPath,
                transaction.PreviousEmail,
                transaction.TargetEmail,
                transaction.CreatedUtc,
                assessment.State,
                assessment.StatusMessage,
                assessment.CanRestorePrevious);
            return;
        }

        var markerIds = transactionPaths
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orphanBackup = Directory.EnumerateFiles(_paths.RecoveryDirectory, "switch-*.auth", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(path => !markerIds.Contains(Path.GetFileNameWithoutExtension(path)));
        if (orphanBackup is not null)
        {
            _recoveryNotice = new(
                string.Empty,
                orphanBackup,
                null,
                "未知账号",
                File.GetLastWriteTimeUtc(orphanBackup),
                RecoveryState.Severe,
                "发现没有事务标记的恢复备份，无法安全判断归属；已进入严重恢复状态，禁止继续切换。",
                false);
        }
    }

    private async Task<RecoveryAssessment> AssessRecoveryAsync(
        RecoveryTransaction transaction,
        CancellationToken cancellationToken)
    {
        return await AssessFingerprintRecoveryAsync(transaction, cancellationToken);
    }

    private static string? NormalizeEmailOrNull(string? email)
    {
        return string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
    }

    private sealed record RecoveryAssessment(
        bool AutoResolved,
        RecoveryState State,
        string StatusMessage,
        bool CanRestorePrevious)
    {
        public static RecoveryAssessment Resolved(string message, bool canRestore) =>
            new(true, RecoveryState.None, message, canRestore);

        public static RecoveryAssessment Blocked(string message, bool canRestore) =>
            new(false, RecoveryState.Severe, message, canRestore);
    }

    public async Task RecheckRecoveryAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            await InspectRecoveryAsync(cancellationToken);
            await SyncCurrentAuthCoreAsync(cancellationToken);
            RaiseAccountsChanged();
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<string> RestorePreviousRecoveryAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (_recoveryNotice is not { } notice)
                throw new InvalidOperationException("当前没有待处理的恢复事务。");
            if (!notice.CanRestorePrevious || string.IsNullOrWhiteSpace(notice.PreviousEmail) || string.IsNullOrWhiteSpace(notice.BackupPath))
                throw new RecoveryBlockedException(notice with
                {
                    State = RecoveryState.Severe,
                    StatusMessage = "当前恢复事务没有可验证的切换前备份，程序拒绝自动恢复。",
                });
            if (!File.Exists(notice.BackupPath))
                throw new RecoveryBlockedException(notice with
                {
                    State = RecoveryState.Severe,
                    StatusMessage = "切换前备份不存在，程序拒绝猜测性覆盖真实认证文件。",
                });

            var previousBytes = await File.ReadAllBytesAsync(notice.BackupPath, cancellationToken);
            var marker = await JsonStore.ReadAsync<RecoveryTransaction>(notice.TransactionPath, cancellationToken);
            if (marker is { SchemaVersion: 2 } && Fingerprint(previousBytes) != marker.PreviousFingerprint)
                throw new AuthDataException("切换前备份内容与事务不一致，拒绝恢复。");
            var previousInfo = _parser.ParseBytes(previousBytes);
            var previousEmail = notice.PreviousEmail.Trim().ToLowerInvariant();
            var restoreFingerprint = Fingerprint(previousBytes);
            if (!previousInfo.IsChatGpt || previousInfo.NormalizedEmail != previousEmail)
                throw new RecoveryBlockedException(notice with
                {
                    State = RecoveryState.Severe,
                    StatusMessage = "切换前备份校验失败，程序拒绝覆盖真实认证文件。",
                });

            var tempPath = Path.Combine(_paths.CodexHome, $".auth.json.recovery-{Guid.NewGuid():N}.tmp");
            byte[] restoredBytes;
            try
            {
                await WriteFlushedFileAsync(tempPath, previousBytes, cancellationToken);
                var tempInfo = _parser.ParseFile(tempPath);
                if (!tempInfo.IsChatGpt || tempInfo.NormalizedEmail != previousEmail)
                    throw new AuthDataException("恢复临时文件校验失败。");
                AtomicFile.ReplaceExistingFile(tempPath, _paths.AuthFile);
                restoredBytes = await File.ReadAllBytesAsync(_paths.AuthFile, cancellationToken);
                if (Fingerprint(restoredBytes) != restoreFingerprint)
                    throw new AuthDataException("恢复后读回校验失败。");
            }
            catch (Exception ex)
            {
                AtomicFile.TryDelete(tempPath);
                _recoveryNotice = notice with
                {
                    State = RecoveryState.Severe,
                    StatusMessage = "恢复切换前账号失败；真实认证文件未被确认恢复，已继续锁定切换。",
                };
                _logger.Error("恢复切换前账号失败", ex);
                throw new CriticalRecoveryException(_recoveryNotice.StatusMessage, ex);
            }

            if (!TryFinalizeRecovery(notice.TransactionPath, notice.BackupPath))
            {
                _recoveryNotice = notice with
                {
                    State = RecoveryState.PendingUserAction,
                    StatusMessage = "切换前账号已恢复，但恢复事务清理失败；后续切换仍被锁定。",
                    CanRestorePrevious = File.Exists(notice.BackupPath),
                };
                throw new CriticalRecoveryException(
                    _recoveryNotice.StatusMessage,
                    new IOException("恢复事务文件无法清理。"));
            }

            _recoveryNotice = null;
            await SyncCurrentAuthCoreAsync(cancellationToken);
            AuthFileReplaced?.Invoke(restoredBytes);
            RaiseAccountsChanged();
            return $"已安全恢复切换前账号：{previousInfo.Email}。";
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (!_initialized) await InitializeAsync(cancellationToken);
    }

    private static async Task WriteFlushedFileAsync(
        string path,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        await using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static bool IsAuthFailure(Exception exception)
    {
        var message = exception.Message;
        return message.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("login", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("401", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("credential", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryDeleteRecoveryFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        AtomicFile.TryDelete(path);
        return !File.Exists(path);
    }

    private static bool TryFinalizeRecovery(string transactionPath, string backupPath) =>
        TryDeleteRecoveryFile(transactionPath) && TryDeleteRecoveryFile(backupPath);

    private static string GetUserError(Exception exception) => exception switch
    {
        AuthDataException => exception.Message,
        CodexProtocolException => exception.Message,
        CooldownException => exception.Message,
        TimeoutException => "Codex 查询超时。",
        _ => "Codex 查询失败，请稍后重试。",
    };

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1) return $"{(int)duration.TotalHours} 小时 {duration.Minutes} 分钟";
        if (duration.TotalMinutes >= 1) return $"{(int)duration.TotalMinutes} 分钟";
        return $"{Math.Max(1, duration.Seconds)} 秒";
    }

    private void RaiseAccountsChanged() => AccountsChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher.Dispose();
        _operationGate.Dispose();
    }
}
