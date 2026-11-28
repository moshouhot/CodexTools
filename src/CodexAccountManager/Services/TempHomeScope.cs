using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed class TempHomeScope : IAsyncDisposable
{
    private readonly AppPaths _paths;
    private bool _disposed;

    private TempHomeScope(AppPaths paths, string directory)
    {
        _paths = paths;
        Directory = directory;
    }

    public string? SourceFingerprint { get; private set; }
    public string Directory { get; }
    public string AuthFilePath => Path.Combine(Directory, "auth.json");

    public static async Task<TempHomeScope> CreateAsync(
        AppPaths paths,
        ReadOnlyMemory<byte>? authBytes = null,
        CancellationToken cancellationToken = default)
    {
        paths.EnsureDirectories();
        var directory = Path.Combine(paths.TempDirectory, $"session-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(directory);
        var scope = new TempHomeScope(paths, directory);
        if (authBytes.HasValue)
        {
            var snapshot = authBytes.Value.ToArray();
            scope.SourceFingerprint = AuthFileParser.ComputeFingerprint(snapshot);
            await AtomicFile.WriteAllBytesAtomicAsync(scope.AuthFilePath, snapshot, cancellationToken);
        }
        return scope;
    }

    public async Task<byte[]> ReadAuthBytesWhenStableAsync(
        TimeSpan timeout,
        AuthFileParser parser,
        string? expectedEmail,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        DateTime lastWrite = default;
        long lastLength = -1;
        var stableReads = 0;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(AuthFilePath))
            {
                try
                {
                    var info = new FileInfo(AuthFilePath);
                    var bytes = await File.ReadAllBytesAsync(AuthFilePath, cancellationToken);
                    var parsed = parser.ParseBytes(bytes);
                    if (parsed.IsChatGpt &&
                        (string.IsNullOrWhiteSpace(expectedEmail) ||
                         parsed.NormalizedEmail == expectedEmail.Trim().ToLowerInvariant()))
                    {
                        if (info.LastWriteTimeUtc == lastWrite && info.Length == lastLength)
                            stableReads++;
                        else
                            stableReads = 0;
                        lastWrite = info.LastWriteTimeUtc;
                        lastLength = info.Length;
                        if (stableReads >= 1) return bytes;
                    }
                }
                catch (IOException)
                {
                    // The CLI can be replacing the file; retry after the short delay.
                }
                catch (UnauthorizedAccessException)
                {
                    // The CLI can temporarily hold the file exclusively.
                }
            }

            await Task.Delay(250, cancellationToken);
        }

        throw new TimeoutException("登录完成，但未能在临时账号目录中确认有效凭据。");
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        AtomicFile.TryDeleteDirectory(Directory);
        return ValueTask.CompletedTask;
    }
}
