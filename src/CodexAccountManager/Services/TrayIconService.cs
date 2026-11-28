using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using System.Windows;

namespace CodexAccountManager.Services;

public sealed class TrayIconService : IQuotaToastNotifier, IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _contextMenu;
    private readonly Drawing.Icon _icon;
    private bool _disposed;

    public TrayIconService()
    {
        _contextMenu = new Forms.ContextMenuStrip();
        _contextMenu.Items.Add("打开主窗口", null, (_, _) => ShowRequested?.Invoke(this, EventArgs.Empty));
        _contextMenu.Items.Add("设置", null, (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty));
        _contextMenu.Items.Add("重启Codex", null, (_, _) => RestartCodexRequested?.Invoke(this, EventArgs.Empty));
        _contextMenu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _icon = LoadIcon();
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _icon,
            Text = "Codex Account Manager",
            ContextMenuStrip = _contextMenu,
            Visible = true,
        };
        _notifyIcon.DoubleClick += NotifyIcon_OnDoubleClick;
        _notifyIcon.BalloonTipClicked += NotifyIcon_OnBalloonTipClicked;
    }

    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? RestartCodexRequested;
    public event EventHandler? ShowRequested;

    private void NotifyIcon_OnDoubleClick(object? sender, EventArgs e) => ShowRequested?.Invoke(this, e);

    private void NotifyIcon_OnBalloonTipClicked(object? sender, EventArgs e) => ShowRequested?.Invoke(this, e);

    /// <summary>
    /// Shows a Windows toast notification for quota alerts. Balloon tips are
    /// rendered as native toasts on Windows 10/11 and play their own system
    /// sound, so callers do not need to play any additional sound.
    /// </summary>
    public void ShowQuotaToast(string title, string message, bool isWarning)
    {
        _notifyIcon.ShowBalloonTip(
            timeout: 5000,
            tipTitle: title,
            tipText: message,
            tipIcon: isWarning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    private static Drawing.Icon LoadIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri(
            "pack://application:,,,/CodexAccountManager;component/Assets/codex.ico",
            UriKind.Absolute));
        if (resource is null)
            throw new InvalidOperationException("找不到托盘图标资源。");

        using var stream = resource.Stream;
        using var icon = new Drawing.Icon(stream);
        return new Drawing.Icon(icon, icon.Size);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.DoubleClick -= NotifyIcon_OnDoubleClick;
        _notifyIcon.BalloonTipClicked -= NotifyIcon_OnBalloonTipClicked;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
        _icon.Dispose();
    }
}
