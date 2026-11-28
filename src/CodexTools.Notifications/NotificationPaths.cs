namespace CodexTools.Notifications;

public static class NotificationPaths
{
    public static string DefaultState => Environment.GetEnvironmentVariable("CODEX_TG_STATE_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexTools", "telegram");
    public static string DefaultHome => Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    // The desktop shell and the CLI / Hook entry point ship as a single executable.
    public static string CliPath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "CodexTools.exe");
}
