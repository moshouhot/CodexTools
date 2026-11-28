using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed record TransferExportResult(int AccountCount, int CacheCount, string ZipPath);

public sealed record TransferImportResult(int Added, int Updated, int Skipped, int CacheCount);

public sealed class AccountTransferException : Exception
{
    public AccountTransferException(string message) : base(message) { }
}

/// <summary>
/// Packs the local account library (original auth bytes plus caches) into a
/// zip file and imports such archives back, overwriting same-email accounts
/// with the archived version. Settings, logs and recovery data are excluded.
/// </summary>
public sealed partial class AccountTransferService
{
    private const int ManifestVersion = 1;

    private readonly AppPaths _paths;
    private readonly AccountStore _store;
    private readonly AuthFileParser _parser;
    private readonly SafeLogger _logger;
    internal SemaphoreSlim? OperationGate { get; init; }
    internal Func<string, CancellationToken, Task>? AfterImport { get; init; }
    internal Func<byte[], string, CancellationToken, Task>? SaveCandidate { get; init; }

    public AccountTransferService(AppPaths paths, AccountStore store, AuthFileParser parser, SafeLogger logger)
    {
        _paths = paths;
        _store = store;
        _parser = parser;
        _logger = logger;
    }

    [GeneratedRegex(@"^accounts/auth_[^/\\]+\.json$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthEntryPattern();

    public async Task<TransferExportResult> ExportAsync(string zipPath, CancellationToken cancellationToken = default)
    {
        var accounts = _store.Snapshot();
        if (accounts.Count == 0)
            throw new AccountTransferException("账号库为空，没有可导出的账号。");

        var fullPath = Path.GetFullPath(zipPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            throw new AccountTransferException("导出目录不存在。");

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var cacheCount = 0;
            await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                AddEntry(archive, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(new TransferManifest
                {
                    Version = ManifestVersion,
                    ExportedUtc = DateTimeOffset.UtcNow,
                    AccountCount = accounts.Count,
                }));

                if (File.Exists(_paths.AccountsIndexFile))
                    await AddFileEntryAsync(archive, "accounts/index.json", _paths.AccountsIndexFile, cancellationToken);

                foreach (var account in accounts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytes = await _store.ReadRawAsync(account, cancellationToken);
                    AddEntry(archive, $"accounts/{Path.GetFileName(account.AuthFilePath)}", bytes);

                    var cacheFile = CacheFilePath(account.NormalizedEmail);
                    if (File.Exists(cacheFile))
                    {
                        await AddFileEntryAsync(
                            archive,
                            $"cache/{Path.GetFileName(cacheFile)}",
                            cacheFile,
                            cancellationToken);
                        cacheCount++;
                    }
                }
            }

            File.Move(tempPath, fullPath, overwrite: true);
            _logger.Info($"导出账号库完成：{SafeLogger.Redact(fullPath)}，账号 {accounts.Count} 个。");
            return new TransferExportResult(accounts.Count, cacheCount, fullPath);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch (IOException) { }
            }
        }
    }

    public async Task<TransferImportResult> ImportAsync(string zipPath, CancellationToken cancellationToken = default)
    {
        if (OperationGate is not null) await OperationGate.WaitAsync(cancellationToken);
        try { return await ImportCoreAsync(zipPath, cancellationToken); }
        finally { OperationGate?.Release(); }
    }

    private async Task<TransferImportResult> ImportCoreAsync(string zipPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(zipPath))
            throw new AccountTransferException("找不到要导入的压缩包。");

        await using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Contains("..", StringComparison.Ordinal) ||
                Path.IsPathRooted(entry.FullName))
            {
                throw new AccountTransferException("压缩包内包含非法路径，已拒绝导入。");
            }
        }

        var manifestEntry = archive.GetEntry("manifest.json");
        if (manifestEntry is not null)
        {
            await using var manifestStream = manifestEntry.Open();
            TransferManifest? manifest;
            try
            {
                manifest = await JsonSerializer.DeserializeAsync<TransferManifest>(
                    manifestStream,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                    cancellationToken);
            }
            catch (JsonException)
            {
                manifest = null;
            }

            if (manifest is null || manifest.Version != ManifestVersion)
                throw new AccountTransferException("压缩包版本不受支持，已拒绝导入。");
        }

        var authEntries = archive.Entries
            .Where(entry => AuthEntryPattern().IsMatch(entry.FullName))
            .ToList();
        if (authEntries.Count == 0)
            throw new AccountTransferException("压缩包中没有可导入的账号文件。");

        var added = 0;
        var updated = 0;
        var skipped = 0;
        var cacheCount = 0;

        foreach (var entry in authEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var entryStream = entry.Open();
            using var buffer = new MemoryStream();
            await entryStream.CopyToAsync(buffer, cancellationToken);
            var bytes = buffer.ToArray();

            var info = _parser.ParseBytes(bytes);
            if (!info.IsChatGpt || string.IsNullOrWhiteSpace(info.Email))
            {
                skipped++;
                _logger.Warn($"跳过无效账号文件：accounts/{Path.GetFileName(entry.FullName)}");
                continue;
            }

            var existing = _store.Find(info.NormalizedEmail);
            var source = existing is not null && File.Exists(existing.AuthFilePath)
                ? await _store.ReadRawAsync(existing, cancellationToken) : null;
            var cas = await _store.UpsertRawIfAsync(bytes, info.NormalizedEmail,
                source is null ? null : AuthFileParser.ComputeFingerprint(source), cancellationToken);
            if (cas.Outcome is UpsertOutcome.SkippedStale or UpsertOutcome.SkippedIdentityMismatch)
            {
                if (SaveCandidate is not null) await SaveCandidate(bytes, "导入", cancellationToken);
                skipped++;
                continue;
            }
            if (existing is not null) updated++; else added++;
            if (AfterImport is not null) await AfterImport(info.NormalizedEmail, cancellationToken);

            var cacheEntry = archive.GetEntry($"cache/{CacheFileName(info.NormalizedEmail)}");
            if (cacheEntry is not null)
            {
                await using var cacheStream = cacheEntry.Open();
                using var cacheBuffer = new MemoryStream();
                await cacheStream.CopyToAsync(cacheBuffer, cancellationToken);
                await AtomicFile.WriteAllBytesAtomicAsync(
                    CacheFilePath(info.NormalizedEmail),
                    cacheBuffer.ToArray(),
                    cancellationToken);
                cacheCount++;
            }
        }

        _logger.Info($"导入账号库完成：新增 {added} · 更新 {updated} · 跳过 {skipped} · 缓存 {cacheCount}。");
        return new TransferImportResult(added, updated, skipped, cacheCount);
    }

    private static void AddEntry(ZipArchive archive, string entryName, byte[] bytes)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        entryStream.Write(bytes, 0, bytes.Length);
    }

    private static async Task AddFileEntryAsync(
        ZipArchive archive,
        string entryName,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(sourcePath, cancellationToken);
        AddEntry(archive, entryName, bytes);
    }

    private string CacheFilePath(string normalizedEmail) =>
        Path.Combine(_paths.CacheDirectory, CacheFileName(normalizedEmail));

    private static string CacheFileName(string normalizedEmail)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedEmail.Trim().ToLowerInvariant()));
        return $"{Convert.ToHexString(key).ToLowerInvariant()}.json";
    }

    private sealed class TransferManifest
    {
        public int Version { get; set; }
        public DateTimeOffset ExportedUtc { get; set; }
        public int AccountCount { get; set; }
    }
}
