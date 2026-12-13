using Microsoft.Win32;
using CodexAccountManager.Services;
using CodexTools.Notifications;

namespace CodexTools.Desktop;

public sealed class HostSettings
{
    public string LastPage { get; set; } = "accounts";
    public string TelegramStateDirectory { get; set; } = NotificationPaths.DefaultState;
    public bool ResetT3CodexOnRestart { get; set; } = true;
    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexTools", "settings.json");
    public static string T3AuthStateFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexTools", "t3-auth-state.json");
    public static HostSettings Load()
    {
        if (!File.Exists(FilePath)) return new();
        try { return System.Text.Json.JsonSerializer.Deserialize<HostSettings>(File.ReadAllText(FilePath), StateJson.Options) ?? new(); }
        catch { return new(); }
    }
    public void Save() => StateJson.Write(FilePath, new { LastPage, TelegramStateDirectory, ResetT3CodexOnRestart });
}

public sealed class HostStartupRegistration(string? valueName = null, string? executable = null) : IStartupRegistration
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private string ValueName => valueName ?? "CodexTools";
    private string Command => $"\"{executable ?? Environment.ProcessPath}\" --tray";
    public bool IsEnabled
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(KeyPath); return string.Equals(key?.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase); }
    }
    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath) ?? throw new IOException("无法访问开机启动项。");
        var current = key.GetValue(ValueName) as string;
        if (current is not null && !string.Equals(current, Command, StringComparison.OrdinalIgnoreCase)) throw new IOException("启动项已由其他路径占用，请先核对。");
        if (enabled) key.SetValue(ValueName, Command, RegistryValueKind.String);
        else key.DeleteValue(ValueName, false);
        if (IsEnabled != enabled) throw new IOException("启动项读回未确认。");
    }
}
