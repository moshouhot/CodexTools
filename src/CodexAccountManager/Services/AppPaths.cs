namespace CodexAccountManager.Services;

public sealed class AppPaths
{
    public AppPaths(string? dataRootOverride = null, string? userProfileOverride = null)
    {
        UserProfile = userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        DataRoot = dataRootOverride ?? Path.Combine(LocalAppData, "CodexAccountManager");
        AccountsDirectory = Path.Combine(DataRoot, "accounts");
        CacheDirectory = Path.Combine(DataRoot, "cache");
        LogsDirectory = Path.Combine(DataRoot, "logs");
        TempDirectory = Path.Combine(DataRoot, "temp");
        RecoveryDirectory = Path.Combine(DataRoot, "recovery");
        SettingsFile = Path.Combine(DataRoot, "settings.json");
        AccountsIndexFile = Path.Combine(AccountsDirectory, "index.json");
    }

    public string UserProfile { get; }
    public string LocalAppData { get; }
    public string CodexHome => Path.Combine(UserProfile, ".codex");
    public string AuthFile => Path.Combine(CodexHome, "auth.json");
    public string DataRoot { get; }
    public string AccountsDirectory { get; }
    public string CacheDirectory { get; }
    public string LogsDirectory { get; }
    public string TempDirectory { get; }
    public string RecoveryDirectory { get; }
    public string SettingsFile { get; }
    public string AccountsIndexFile { get; }
    public string ResetCreditOperationsFile => Path.Combine(DataRoot, "reset-credit-operations.json");

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(AccountsDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(TempDirectory);
        Directory.CreateDirectory(RecoveryDirectory);
    }

    public void CleanupStaleTempDirectories(TimeSpan maxAge)
    {
        if (!Directory.Exists(TempDirectory)) return;
        var cutoff = DateTime.UtcNow - maxAge;
        foreach (var directory in Directory.EnumerateDirectories(TempDirectory, "session-*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(directory) < cutoff)
                    Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // A locked stale session is safe to retry on the next startup.
            }
        }
    }
}
