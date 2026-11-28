using System.Drawing;
using System.Windows.Forms;
using CodexUpdateManager.ViewModels;

namespace CodexUpdateManager.Services;

public sealed class TrayService : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);

    private readonly MainViewModel viewModel;
    private readonly StartupService startupService;
    private readonly TrayStateService trayStateService;
    private readonly Action showMainWindow;
    private readonly Action exitApplication;
    private readonly NotifyIcon notifyIcon;
    private readonly ToolStripMenuItem startupItem;
    private readonly System.Windows.Forms.Timer checkTimer;
    private bool minimizedTipShown;

    public TrayService(
        MainViewModel viewModel,
        StartupService startupService,
        TrayStateService trayStateService,
        Action showMainWindow,
        Action exitApplication)
    {
        this.viewModel = viewModel;
        this.startupService = startupService;
        this.trayStateService = trayStateService;
        this.showMainWindow = showMainWindow;
        this.exitApplication = exitApplication;

        var menu = new ContextMenuStrip();
        var openItem = new ToolStripMenuItem("打开主界面");
        openItem.Click += (_, _) => showMainWindow();

        var checkItem = new ToolStripMenuItem("立即检查更新");
        checkItem.Click += async (_, _) =>
        {
            showMainWindow();
            await CheckForUpdatesAsync(showNotification: false);
        };

        startupItem = new ToolStripMenuItem("开机自启")
        {
            Checked = startupService.IsEnabled(),
            CheckOnClick = true,
        };
        startupItem.Click += (_, _) => ToggleStartup();

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => exitApplication();

        menu.Items.Add(openItem);
        menu.Items.Add(checkItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定当前程序路径。 ");
        notifyIcon = new NotifyIcon
        {
            Text = "Codex Update Manager",
            Icon = Icon.ExtractAssociatedIcon(executable),
            ContextMenuStrip = menu,
            Visible = true,
        };
        notifyIcon.DoubleClick += (_, _) => showMainWindow();
        notifyIcon.BalloonTipClicked += (_, _) => showMainWindow();

        checkTimer = new System.Windows.Forms.Timer
        {
            Interval = (int)CheckInterval.TotalMilliseconds,
        };
        checkTimer.Tick += async (_, _) => await CheckForUpdatesAsync(showNotification: true);
    }

    public async Task StartAsync(bool showNotificationOnInitialCheck)
    {
        await CheckForUpdatesAsync(showNotificationOnInitialCheck);
        checkTimer.Start();
    }

    public void ShowMinimizedTipOnce()
    {
        if (minimizedTipShown)
            return;

        minimizedTipShown = true;
        notifyIcon.BalloonTipTitle = "Codex Update Manager 仍在后台运行";
        notifyIcon.BalloonTipText = "右键托盘图标可以打开主界面、检查更新、设置开机自启或退出。";
        notifyIcon.ShowBalloonTip(5000);
    }

    private async Task CheckForUpdatesAsync(bool showNotification)
    {
        if (viewModel.IsBusy || !viewModel.RefreshCommand.CanExecute(null))
            return;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        if (!showNotification || !viewModel.IsUpdateReady || string.IsNullOrWhiteSpace(viewModel.TargetVersion))
            return;

        var lastNotified = trayStateService.GetLastNotifiedTargetVersion();
        if (string.Equals(lastNotified, viewModel.TargetVersion, StringComparison.OrdinalIgnoreCase))
            return;

        trayStateService.SetLastNotifiedTargetVersion(viewModel.TargetVersion);
        notifyIcon.BalloonTipTitle = "Codex 新版本已准备好";
        notifyIcon.BalloonTipText = $"已下载并暂存 {viewModel.TargetVersion}，点击打开更新管理器。";
        notifyIcon.ShowBalloonTip(10000);
    }

    private void ToggleStartup()
    {
        try
        {
            startupService.SetEnabled(startupItem.Checked);
            startupItem.Checked = startupService.IsEnabled();
        }
        catch
        {
            startupItem.Checked = startupService.IsEnabled();
            notifyIcon.BalloonTipTitle = "开机自启设置失败";
            notifyIcon.BalloonTipText = "未能修改当前用户的开机启动设置。";
            notifyIcon.ShowBalloonTip(5000);
        }
    }

    public void Dispose()
    {
        checkTimer.Stop();
        checkTimer.Dispose();
        notifyIcon.Visible = false;
        notifyIcon.Dispose();
    }
}
