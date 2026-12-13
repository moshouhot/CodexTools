using System.Text.Json;

namespace CodexAccountManager.Services;

public sealed record T3AuthTrackerState(string AuthIdentityHash, long LastAuthChangedUtcTicks);

public sealed class T3AuthChangeTracker
{
    private readonly string _authFilePath;
    private readonly string _stateFilePath;
    private readonly SafeLogger? _logger;
    private readonly Func<long> _utcNowTicks;
    private readonly AuthFileParser _parser = new();
    private readonly object _sync = new();
    private T3AuthTrackerState? _state;
    private bool _stateLoaded;

    public T3AuthChangeTracker(
        string authFilePath,
        string stateFilePath,
        SafeLogger? logger = null,
        Func<long>? utcNowTicks = null)
    {
        _authFilePath = authFilePath;
        _stateFilePath = stateFilePath;
        _logger = logger;
        _utcNowTicks = utcNowTicks ?? (() => DateTime.UtcNow.Ticks);
    }

    public long ObserveCurrentAuth()
    {
        lock (_sync)
        {
            LoadStateIfNeeded();

            var fileExists = File.Exists(_authFilePath);
            string currentHash;
            long fileMtimeUtcTicks = 0;

            if (fileExists)
            {
                try
                {
                    var bytes = File.ReadAllBytes(_authFilePath);
                    fileMtimeUtcTicks = File.GetLastWriteTimeUtc(_authFilePath).Ticks;
                    currentHash = _parser.ComputeAuthIdentityHash(bytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.Warn($"读取当前 auth.json 失败，保持已有认证变更基线：{ex.Message}");
                    return _state?.LastAuthChangedUtcTicks ?? 0;
                }
            }
            else
            {
                currentHash = "missing";
            }

            if (_state is null)
            {
                var initialTicks = fileExists ? fileMtimeUtcTicks : 0;
                var initial = new T3AuthTrackerState(currentHash, initialTicks);
                SaveState(initial);
                return initial.LastAuthChangedUtcTicks;
            }

            if (string.Equals(_state.AuthIdentityHash, currentHash, StringComparison.Ordinal))
                return _state.LastAuthChangedUtcTicks;

            var changeTicks = fileExists && fileMtimeUtcTicks > _state.LastAuthChangedUtcTicks
                ? fileMtimeUtcTicks
                : _utcNowTicks();
            var next = new T3AuthTrackerState(currentHash, changeTicks);
            SaveState(next);
            return next.LastAuthChangedUtcTicks;
        }
    }

    public long RecordExplicitAuthReplaced(ReadOnlySpan<byte> newAuthBytes)
    {
        lock (_sync)
        {
            LoadStateIfNeeded();
            var currentHash = _parser.ComputeAuthIdentityHash(newAuthBytes);
            var changeTicks = Math.Max(_state?.LastAuthChangedUtcTicks ?? 0, _utcNowTicks());
            var next = new T3AuthTrackerState(currentHash, changeTicks);
            SaveState(next);
            return next.LastAuthChangedUtcTicks;
        }
    }

    private void LoadStateIfNeeded()
    {
        if (_stateLoaded) return;
        _stateLoaded = true;
        if (!File.Exists(_stateFilePath)) return;

        try
        {
            var bytes = File.ReadAllBytes(_stateFilePath);
            var loaded = JsonSerializer.Deserialize<T3AuthTrackerState>(bytes, JsonStore.Options);
            if (loaded is not null && !string.IsNullOrWhiteSpace(loaded.AuthIdentityHash))
                _state = loaded;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger?.Warn($"读取 T3 认证追踪状态失败，将重新建立基线：{ex.Message}");
            _state = null;
        }
    }

    private void SaveState(T3AuthTrackerState state)
    {
        _state = state;
        try
        {
            var directory = Path.GetDirectoryName(_stateFilePath);
            if (string.IsNullOrWhiteSpace(directory)) return;
            Directory.CreateDirectory(directory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonStore.Options);
            var tempPath = Path.Combine(directory, $".{Path.GetFileName(_stateFilePath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 16 * 1024,
                    options: FileOptions.WriteThrough))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }
                AtomicFile.ReplaceExistingFile(tempPath, _stateFilePath);
            }
            finally
            {
                AtomicFile.TryDelete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Warn($"保存 T3 认证追踪状态失败：{ex.Message}");
        }
    }
}
