using System.IO;

namespace CodexAccountManager.Services;

public sealed class AuthFileWatcher : IDisposable
{
    private readonly string _authPath;
    private readonly SafeLogger _logger;
    private readonly Func<Task> _onStableChange;
    private readonly FileSystemWatcher? _watcher;
    private readonly object _sync = new();
    private CancellationTokenSource? _debounceCancellation;
    private bool _disposed;

    public AuthFileWatcher(AppPaths paths, SafeLogger logger, Func<Task> onStableChange)
    {
        _authPath = paths.AuthFile;
        _logger = logger;
        _onStableChange = onStableChange;
        Directory.CreateDirectory(paths.CodexHome);
        _watcher = new FileSystemWatcher(paths.CodexHome, "auth.json")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = false,
        };
        _watcher.Changed += OnChanged;
        _watcher.Created += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += OnError;
    }

    public void Start() => _watcher!.EnableRaisingEvents = true;

    private void OnChanged(object sender, FileSystemEventArgs args) => Schedule();

    private void OnRenamed(object sender, RenamedEventArgs args) => Schedule();

    private void OnError(object sender, ErrorEventArgs args)
    {
        _logger.Error("认证文件监听器发生错误", args.GetException());
        Schedule();
    }

    private void Schedule()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _debounceCancellation?.Cancel();
            _debounceCancellation?.Dispose();
            _debounceCancellation = new CancellationTokenSource();
            _ = DebouncedCallbackAsync(_debounceCancellation.Token);
        }
    }

    private async Task DebouncedCallbackAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(750, cancellationToken);
            // Wait for an external writer to finish its replace/write sequence.
            for (var attempt = 0; attempt < 8; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(_authPath))
                {
                    try
                    {
                        using var stream = new FileStream(_authPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        _ = stream.Length;
                        break;
                    }
                    catch (IOException)
                    {
                        await Task.Delay(250, cancellationToken);
                    }
                }
                else
                {
                    break;
                }
            }
            await _onStableChange();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Error("处理认证文件变化失败", ex);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceCancellation?.Cancel();
            _debounceCancellation?.Dispose();
        }

        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnChanged;
            _watcher.Created -= OnChanged;
            _watcher.Deleted -= OnChanged;
            _watcher.Renamed -= OnRenamed;
            _watcher.Error -= OnError;
            _watcher.Dispose();
        }
    }
}
