using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed class CacheStore
{
    private readonly AppPaths _paths;
    private readonly SafeLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CacheStore(AppPaths paths, SafeLogger logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public async Task LoadIntoAsync(IEnumerable<AccountRecord> accounts, CancellationToken cancellationToken = default)
    {
        foreach (var account in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            account.Cache = await ReadAsync(account.Email, cancellationToken);
        }
    }

    public async Task<AccountCache> ReadAsync(string email, CancellationToken cancellationToken = default)
    {
        var path = GetPath(email);
        if (!File.Exists(path)) return NewCache(email);

        try
        {
            var cache = await JsonStore.ReadAsync<AccountCache>(path, cancellationToken);
            if (cache is null) return NewCache(email);
            cache.Email = email;
            return cache;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.Error("读取额度缓存失败", ex);
            return NewCache(email);
        }
    }

    public async Task SaveRateLimitsAsync(
        AccountRecord account,
        RateLimitResponse response,
        DateTimeOffset updatedUtc,
        CancellationToken cancellationToken = default,
        DateTimeOffset? resetCreditsUpdatedUtc = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var cache = account.Cache ?? NewCache(account.Email);
            cache.Email = account.Email;
            var previousResetCount = cache.RateLimits?.RateLimitResetCredits?.AvailableCount;
            var incomingResetCount = response.RateLimitResetCredits?.AvailableCount;
            response.RateLimitResetCredits = MergeResetCredits(
                cache.RateLimits?.RateLimitResetCredits,
                response.RateLimitResetCredits);
            cache.RateLimits = response;
            cache.RateLimitsUpdatedUtc = updatedUtc;
            if (resetCreditsUpdatedUtc.HasValue)
                cache.ResetCreditsUpdatedUtc = resetCreditsUpdatedUtc;
            else if (incomingResetCount.HasValue && incomingResetCount != previousResetCount)
                cache.ResetCreditsUpdatedUtc = null;
            cache.RateLimitsError = null;
            account.Cache = cache;
            await JsonStore.WriteAtomicAsync(GetPath(account.Email), cache, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveResetCreditsAsync(
        AccountRecord account,
        RateLimitResetCreditsSummary? summary,
        DateTimeOffset queriedUtc,
        CancellationToken cancellationToken = default)
    {
        if (summary is null) return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var cache = account.Cache ?? NewCache(account.Email);
            cache.Email = account.Email;
            cache.RateLimits ??= new RateLimitResponse();
            cache.RateLimits.RateLimitResetCredits = MergeResetCredits(
                cache.RateLimits.RateLimitResetCredits,
                summary);
            cache.ResetCreditsUpdatedUtc = queriedUtc;
            account.Cache = cache;
            await JsonStore.WriteAtomicAsync(GetPath(account.Email), cache, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveRateLimitErrorAsync(
        AccountRecord account,
        string error,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var cache = account.Cache ?? NewCache(account.Email);
            cache.Email = account.Email;
            cache.RateLimitsError = SafeLogger.Redact(error);
            account.Cache = cache;
            await JsonStore.WriteAtomicAsync(GetPath(account.Email), cache, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveUsageAsync(
        AccountRecord account,
        UsageResponse response,
        DateTimeOffset updatedUtc,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var cache = account.Cache ?? NewCache(account.Email);
            cache.Email = account.Email;
            cache.Usage = response;
            cache.UsageUpdatedUtc = updatedUtc;
            cache.UsageError = null;
            account.Cache = cache;
            await JsonStore.WriteAtomicAsync(GetPath(account.Email), cache, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveUsageErrorAsync(
        AccountRecord account,
        string error,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var cache = account.Cache ?? NewCache(account.Email);
            cache.Email = account.Email;
            cache.UsageError = SafeLogger.Redact(error);
            account.Cache = cache;
            await JsonStore.WriteAtomicAsync(GetPath(account.Email), cache, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string GetPath(string email)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()));
        return Path.Combine(_paths.CacheDirectory, $"{Convert.ToHexString(key).ToLowerInvariant()}.json");
    }

    private static RateLimitResetCreditsSummary? MergeResetCredits(
        RateLimitResetCreditsSummary? cached,
        RateLimitResetCreditsSummary? incoming)
    {
        if (incoming is null) return cached;
        if (incoming.AvailableCount > 0 &&
            (incoming.Credits is null || incoming.Credits.Count == 0) &&
            cached?.AvailableCount == incoming.AvailableCount &&
            cached.Credits is { Count: > 0 })
        {
            return new RateLimitResetCreditsSummary
            {
                AvailableCount = incoming.AvailableCount,
                Credits = cached.Credits,
            };
        }

        return incoming;
    }

    private static AccountCache NewCache(string email) => new() { Email = email };
}
