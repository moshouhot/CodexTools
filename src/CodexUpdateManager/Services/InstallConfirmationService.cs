using System.Windows;

namespace CodexUpdateManager.Services;

public sealed class InstallConfirmationService
{
    /// <summary>
    /// Optional host-supplied confirmation dialog. The aggregated desktop shell injects its
    /// application-styled dialog here so the update prompt matches the rest of the toolbox;
    /// when unset (e.g. the standalone update manager) the native MessageBox is kept.
    /// Returns true to continue with the update.
    /// </summary>
    public Func<string, string, bool>? ConfirmOverride { get; init; }

    public bool Confirm(string currentVersion, string targetVersion, string? currentAppVersion = null, string? targetAppVersion = null)
    {
        var message = BuildMessage(currentVersion, targetVersion, currentAppVersion, targetAppVersion);
        const string title = "确认更新 Codex";
        if (ConfirmOverride is not null)
        {
            return ConfirmOverride(message, title);
        }
        return System.Windows.MessageBox.Show(
            message,
            title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    /// <summary>Single source for the update warning text, shared by the dialog and UI smoke rendering.</summary>
    public static string BuildMessage(string currentVersion, string targetVersion, string? currentAppVersion = null, string? targetAppVersion = null) =>
        (currentAppVersion is null ? "" : $"应用版本：{currentAppVersion} → {targetAppVersion}\n") +
        $"Windows 包版本：{currentVersion} → {targetVersion}\n\n" +
        "检测到 Codex 正在运行。确认后，本次更新执行时会退出当前已安装的 Codex，正在执行的任务会中断；Windows 仍判定为运行中的同一应用也会被关闭。请先保存工作。\n" +
        "退出后会核实更新包并安装；若系统仍在部署，最多等待 30 秒，超时将停止安装。\n" +
        "确认继续吗？";
}
