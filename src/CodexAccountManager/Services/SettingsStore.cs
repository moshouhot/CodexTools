using System.Text.Json;

using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed class SettingsStore
{
    private readonly AppPaths _paths;
    private readonly SafeLogger _logger;

    public SettingsStore(AppPaths paths, SafeLogger logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_paths.SettingsFile)) return new();
        try
        {
            return await JsonStore.ReadAsync<AppSettings>(_paths.SettingsFile, cancellationToken) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.Error("读取设置失败", ex);
            return new();
        }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) =>
        JsonStore.WriteAtomicAsync(_paths.SettingsFile, settings, cancellationToken);
}
