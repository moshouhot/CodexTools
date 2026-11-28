using System.Windows;
using CodexAccountManager.Services;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace CodexTools.Desktop;

public sealed class HostTray : IQuotaToastNotifier, IDisposable
{
    private readonly Forms.NotifyIcon icon;
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Drawing.Icon image;
    private readonly Forms.ToolStripMenuItem startupItem;
    public HostTray(Action<string> show, Action check, Action restart, Action exit, HostStartupRegistration startup, Func<bool, Task>? setStartup = null)
    {
        foreach (var page in new[] { ("打开工具箱", "accounts"), ("账户管理", "accounts"), ("更新管理", "updates"), ("Telegram 通知", "telegram"), ("设置", "settings") })
            menu.Items.Add(page.Item1, null, (_, _) => show(page.Item2));
        menu.Items.Add(new Forms.ToolStripSeparator()); menu.Items.Add("立即检查更新", null, (_, _) => check());
        menu.Items.Add("启动 / 重启 Codex…", null, (_, _) => restart());
        startupItem = new Forms.ToolStripMenuItem("开机自启") { CheckOnClick = false };
        startupItem.Click += async (_, _) =>
        {
            try { if (setStartup is null) startup.SetEnabled(!startup.IsEnabled); else await setStartup(!startup.IsEnabled); startupItem.Checked = startup.IsEnabled; }
            catch (Exception ex) { CodexAccountManager.Views.StyledDialogWindow.Show(ex.Message, "开机自启", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        menu.Items.Add(startupItem); menu.Items.Add("退出工具箱", null, (_, _) => exit());
        menu.Opening += (_, _) => startupItem.Checked = startup.IsEnabled;
        using var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/CodexTools;component/Assets/codex.ico"))!.Stream;
        using var loaded = new Drawing.Icon(stream); image = new Drawing.Icon(loaded, loaded.Size);
        icon = new Forms.NotifyIcon { Icon = image, Text = AppIdentity.WindowTitle, ContextMenuStrip = menu, Visible = true };
        icon.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) show(""); };
        icon.BalloonTipClicked += (_, _) => show("");
    }
    public void ShowQuotaToast(string title, string message, bool isWarning) => icon.ShowBalloonTip(5000, title, message, isWarning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    public void Dispose() { icon.Visible = false; icon.Dispose(); menu.Dispose(); image.Dispose(); }
}
