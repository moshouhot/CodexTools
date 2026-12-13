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

    public bool Confirm(
        string currentVersion,
        string targetVersion,
        string? currentAppVersion = null,
        string? targetAppVersion = null,
        bool desktopRunning = true,
        int staleT3SessionCount = 0)
    {
        var message = BuildMessage(currentVersion, targetVersion, currentAppVersion, targetAppVersion, desktopRunning, staleT3SessionCount);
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
    public static string BuildMessage(
        string currentVersion,
        string targetVersion,
        string? currentAppVersion = null,
        string? targetAppVersion = null,
        bool desktopRunning = true,
        int staleT3SessionCount = 0)
    {
        var header = (currentAppVersion is null ? "" : $"应用版本：{currentAppVersion} → {targetAppVersion}\n") +
                     $"Windows 包版本：{currentVersion} → {targetVersion}\n\n";
        if (!desktopRunning && staleT3SessionCount > 0)
        {
            return header +
                   "检测到 Codex 桌面端当前未运行，但认证已更换且 T3 Code 后台仍在使用旧账号会话。确认后将安装更新，并在更新完成后重置 T3 Code 的 Codex 会话进程（不会关闭 T3 窗口），正在执行的 T3 Codex 任务会中断。\n" +
                   "确认继续吗？";
        }

        var t3Note = staleT3SessionCount > 0
            ? "同时检测到认证已更换且 T3 Code 后台仍在使用旧账号会话；更新完成后会重置该会话进程（不会关闭 T3 窗口），正在执行的 T3 Codex 任务会中断。\n"
            : "";

        return header +
               "检测到 Codex 正在运行。确认后，本次更新执行时会退出当前已安装的 Codex，正在执行的任务会中断；Windows 仍判定为运行中的同一应用也会被关闭。请先保存工作。\n" +
               "退出后会核实更新包并安装；若系统仍在部署，最多等待 30 秒，超时将停止安装。\n" +
               t3Note +
               "确认继续吗？";
    }
}
