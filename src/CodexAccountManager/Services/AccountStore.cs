using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed class AuthDataException : Exception
{
    public AuthDataException(string message) : base(message) { }
}

public sealed class AccountStore
{
    private readonly AppPaths _paths;
    private readonly AuthFileParser _parser;
    private readonly SafeLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<AccountRecord> _accounts = [];

    public AccountStore(AppPaths paths, AuthFileParser parser, SafeLogger logger)
    {
        _paths = paths;
        _parser = parser;
        _logger = logger;
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _paths.EnsureDirectories();
            lock (_accounts) _accounts.Clear();

            var index = await ReadIndexAsync(cancellationToken);
            var indexByEmail = index
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Email))
                .GroupBy(entry => Normalize(entry.Email), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            var files = Directory.EnumerateFiles(_paths.AccountsDirectory, "auth_*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(path => File.GetCreationTimeUtc(path))
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var loaded = new Dictionary<string, AccountRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AuthFileInfo info;
                try
                {
                    info = _parser.ParseBytes(await File.ReadAllBytesAsync(path, cancellationToken));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.Error("读取账号库文件失败", ex);
                    continue;
                }

                if (!info.IsChatGpt) continue;
                var key = info.NormalizedEmail;
                var firstSeen = indexByEmail.TryGetValue(key, out var indexed)
                    ? indexed.FirstSeenUtc
                    : new DateTimeOffset(File.GetCreationTimeUtc(path));
                var updated = indexByEmail.TryGetValue(key, out indexed)
                    ? indexed.UpdatedUtc
                    : new DateTimeOffset(File.GetLastWriteTimeUtc(path));
                if (firstSeen == default) firstSeen = DateTimeOffset.UtcNow;
                if (updated == default) updated = DateTimeOffset.UtcNow;

                var candidate = new AccountRecord(info.Email!, path)
                {
                    PlanType = info.PlanType,
                    FirstSeenUtc = firstSeen,
                    UpdatedUtc = updated,
                };

                if (!loaded.TryGetValue(key, out var current) || ShouldPrefer(candidate, current, indexByEmail, key))
                    loaded[key] = candidate;
            }

            lock (_accounts)
            {
                _accounts.AddRange(loaded.Values
                    .OrderBy(record => record.FirstSeenUtc)
                    .ThenBy(record => record.Email, StringComparer.OrdinalIgnoreCase));
            }

            await PersistIndexUnsafeAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<AccountRecord> Snapshot()
    {
        lock (_accounts)
        {
            return _accounts.ToList();
        }
    }

    public AccountRecord? Find(string email)
    {
        var key = Normalize(email);
        lock (_accounts)
        {
            return _accounts.FirstOrDefault(account => account.NormalizedEmail == key);
        }
    }

    public async Task<AccountRecord> UpsertRawAsync(
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default) =>
        (await UpsertCoreAsync(bytes, null, null, false, cancellationToken)).Record!;

    public Task<CasResult> UpsertRawIfAsync(ReadOnlyMemory<byte> bytes, string expectedEmail,
        string? expectedCurrentFingerprint, CancellationToken cancellationToken = default) =>
        UpsertCoreAsync(bytes, Normalize(expectedEmail), expectedCurrentFingerprint, true, cancellationToken);

    private async Task<CasResult> UpsertCoreAsync(ReadOnlyMemory<byte> bytes, string? expectedEmail,
        string? expectedCurrentFingerprint, bool conditional, CancellationToken cancellationToken)
    {
        var info = _parser.ParseBytes(bytes.Span);
        if (!info.IsChatGpt)
        {
            throw new AuthDataException(info.Error ?? "认证文件不是可用的 ChatGPT 登录凭据。");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            AccountRecord? existing;
            lock (_accounts)
                existing = _accounts.FirstOrDefault(account => account.NormalizedEmail == info.NormalizedEmail);
            if (conditional && info.NormalizedEmail != expectedEmail)
                return new(UpsertOutcome.SkippedIdentityMismatch, null);
            var now = DateTimeOffset.UtcNow;
            var targetPath = existing?.AuthFilePath ?? GetNewAuthPath(info.Email!);
            var current = File.Exists(targetPath) ? await File.ReadAllBytesAsync(targetPath, cancellationToken) : null;
            if (conditional && (current is null ? null : AuthFileParser.ComputeFingerprint(current)) != expectedCurrentFingerprint)
                return new(UpsertOutcome.SkippedStale, null);
            if (conditional && current is not null && current.AsSpan().SequenceEqual(bytes.Span) && existing is not null)
                return new(UpsertOutcome.SkippedUnchanged, existing);
            await AtomicFile.WriteAllBytesAtomicAsync(targetPath, bytes, cancellationToken);

            lock (_accounts)
            {
                if (existing is null)
                {
                    existing = new AccountRecord(info.Email!, targetPath)
                    {
                        PlanType = info.PlanType,
                        FirstSeenUtc = now,
                        UpdatedUtc = now,
                    };
                    _accounts.Add(existing);
                }
                else
                {
                    existing.Email = info.Email!;
                    existing.PlanType = info.PlanType ?? existing.PlanType;
                    existing.UpdatedUtc = now;
                    existing.Health = AccountHealth.Ready;
                    existing.LastError = null;
                }
            }

            await PersistIndexUnsafeAsync(cancellationToken);
            return new(UpsertOutcome.Applied, existing);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<byte[]> ReadRawAsync(AccountRecord account, CancellationToken cancellationToken = default)
    {
        return await File.ReadAllBytesAsync(account.AuthFilePath, cancellationToken);
    }

    public async Task UpdateHealthAsync(
        string email,
        AccountHealth health,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            lock (_accounts)
            {
                var account = _accounts.FirstOrDefault(item => item.NormalizedEmail == Normalize(email));
                if (account is null) return;
                account.Health = health;
                account.LastError = error;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<AccountIndexEntry>> ReadIndexAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_paths.AccountsIndexFile)) return [];
        try
        {
            return await JsonStore.ReadAsync<List<AccountIndexEntry>>(_paths.AccountsIndexFile, cancellationToken) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.Error("读取账号库索引失败", ex);
            return [];
        }
    }

    private async Task PersistIndexUnsafeAsync(CancellationToken cancellationToken)
    {
        List<AccountIndexEntry> index;
        lock (_accounts)
        {
            index = _accounts.Select(account => new AccountIndexEntry
            {
                Email = account.Email,
                AuthFileName = Path.GetFileName(account.AuthFilePath),
                PlanType = account.PlanType,
                FirstSeenUtc = account.FirstSeenUtc,
                UpdatedUtc = account.UpdatedUtc,
            }).ToList();
        }
        await JsonStore.WriteAtomicAsync(_paths.AccountsIndexFile, index, cancellationToken);
    }

    private static bool ShouldPrefer(
        AccountRecord candidate,
        AccountRecord current,
        IReadOnlyDictionary<string, AccountIndexEntry> index,
        string key)
    {
        if (index.TryGetValue(key, out var preferred))
        {
            var preferredName = preferred.AuthFileName;
            if (string.Equals(Path.GetFileName(candidate.AuthFilePath), preferredName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(Path.GetFileName(current.AuthFilePath), preferredName, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return File.GetLastWriteTimeUtc(candidate.AuthFilePath) > File.GetLastWriteTimeUtc(current.AuthFilePath);
    }

    private string GetNewAuthPath(string email)
    {
        var safe = SanitizeFilePart(email);
        var basePath = Path.Combine(_paths.AccountsDirectory, $"auth_{safe}.json");
        if (!File.Exists(basePath)) return basePath;

        var existingInfo = _parser.ParseFile(basePath);
        if (existingInfo.IsChatGpt && existingInfo.NormalizedEmail == Normalize(email)) return basePath;

        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(email))))[..8].ToLowerInvariant();
        return Path.Combine(_paths.AccountsDirectory, $"auth_{safe}_{suffix}.json");
    }

    private static string SanitizeFilePart(string email)
    {
        var builder = new StringBuilder(email.Length);
        foreach (var character in email.Trim())
        {
            if (char.IsControl(character) || "<>:\"/\\|?*".Contains(character, StringComparison.Ordinal))
                builder.Append('_');
            else
                builder.Append(character);
        }

        var value = builder.ToString().Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(value)) value = "account";
        if (value.Length > 150) value = value[..150].TrimEnd('.', ' ');
        return value;
    }

    private static string Normalize(string email) => email.Trim().ToLowerInvariant();
}
