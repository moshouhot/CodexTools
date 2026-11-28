using Microsoft.Win32;

namespace CodexUpdateManager.Services;

public sealed class TrayStateService
{
    private const string KeyPath = @"Software\CodexUpdateManager";
    private const string LastNotifiedValue = "LastNotifiedTargetVersion";

    public string? GetLastNotifiedTargetVersion()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
        return key?.GetValue(LastNotifiedValue) as string;
    }

    public void SetLastNotifiedTargetVersion(string version)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true)
            ?? throw new InvalidOperationException("无法保存托盘提醒状态。 ");
        key.SetValue(LastNotifiedValue, version, RegistryValueKind.String);
    }
}

