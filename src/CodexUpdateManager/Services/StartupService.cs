using Microsoft.Win32;

namespace CodexUpdateManager.Services;

public sealed class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Codex Update Manager";
    private readonly string executablePath;

    public StartupService(string? executablePath = null)
    {
        this.executablePath = executablePath
            ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定当前程序路径。 ");
    }

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        var value = key?.GetValue(ValueName) as string;
        return string.Equals(value, BuildCommand(), StringComparison.OrdinalIgnoreCase);
    }

    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("无法打开当前用户的开机启动设置。 ");

        if (enabled)
            key.SetValue(ValueName, BuildCommand(), RegistryValueKind.String);
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private string BuildCommand()
    {
        return $"\"{executablePath}\" --background";
    }
}

