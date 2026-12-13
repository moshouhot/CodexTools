using System.Text.Json;
using System.Text;
using System.Diagnostics;
using System.Reflection;
using System.Net.Http;
using Microsoft.Data.Sqlite;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodexAccountManager.Models;
using CodexAccountManager.Services;
using CodexTelegramNotifier;
using CodexTools.Notifications;

namespace CodexTools.Desktop;

public static class ShellSmoke
{
    public static async Task RunAsync(string output)
    {
        using var environment = new IsolatedEnvironment();
        output = Path.GetFullPath(output); Directory.CreateDirectory(output);
        var root = Path.Combine(output, "isolated", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var paths = new AppPaths(Path.Combine(root, "accounts"), Path.Combine(root, "profile")); paths.EnsureDirectories();
        using var logger = new SafeLogger(paths);
        string Auth(string email, string plan) => JsonSerializer.Serialize(new { auth_mode = "chatgpt", tokens = new { id_token = "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object> { ["email"] = email, ["https://api.openai.com/auth"] = new { chatgpt_plan_type = plan } }))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".test" } });
        Directory.CreateDirectory(paths.CodexHome);
        await File.WriteAllTextAsync(paths.AuthFile, Auth("demo@example.com", "plus"));
        await File.WriteAllTextAsync(Path.Combine(paths.AccountsDirectory, "auth_team@example.com.json"), Auth("team@example.com", "team"));
        await new SettingsStore(paths, logger).SaveAsync(new AppSettings { AutoResetCreditsEnabled = false, MinimizeToTray = true, StartWithWindows = true });
        var threadPath = Path.Combine(paths.CodexHome, "sessions", "demo.jsonl"); Directory.CreateDirectory(Path.GetDirectoryName(threadPath)!);
        await File.WriteAllTextAsync(threadPath, new System.Text.Json.Nodes.JsonObject { ["type"] = "session_meta", ["payload"] = new System.Text.Json.Nodes.JsonObject { ["id"] = "demo-thread", ["cwd"] = @"F:\示例项目", ["source"] = "cli", ["agent_path"] = "/root" } }.ToJsonString() + "\n");
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(paths.CodexHome, "state_5.sqlite"), Pooling = false }.ToString()))
        {
            database.Open(); using var query = database.CreateCommand(); query.CommandText = "CREATE TABLE IF NOT EXISTS threads(id TEXT,name TEXT,title TEXT,cwd TEXT,rollout_path TEXT,source TEXT,archived INTEGER,updated_at INTEGER); DELETE FROM threads; INSERT INTO threads VALUES('demo-thread','聚合工具界面验收','', 'F:\\示例项目',$path,'cli',0,1)";
            query.Parameters.AddWithValue("$path", threadPath); query.ExecuteNonQuery();
        }
        var registration = new NoStartup();
        using var manager = new AccountManager(paths, logger, new OfflineCodex(), startupRegistration: registration);
        var settings = new HostSettings { TelegramStateDirectory = Path.Combine(root, "telegram") };
        new StateStore(settings.TelegramStateDirectory).SetSelected("demo-thread", true);
        using var network = new NoNetwork();
        var window = new ShellWindow(manager, logger, new HostStartupRegistration(), settings, paths.CodexHome, () => { }, smoke: true, httpHandler: network);
        using var bindingErrors = new BindingErrors();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors); PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        await window.InitializeModulesAsync(background: true);
        var now = DateTimeOffset.UtcNow;
        foreach (var card in window.Accounts.Accounts)
        {
            var peer = !card.IsCurrent;
            card.Account.Cache = new AccountCache
            {
                Email = card.Email, RateLimitsUpdatedUtc = now, UsageUpdatedUtc = now, Usage = new(),
                ResetCreditsUpdatedUtc = now,
                RateLimits = new RateLimitResponse
                {
                    RateLimits = new RateLimitSnapshot
                    {
                        LimitId = "codex", PlanType = card.Account.PlanType,
                        Primary = new() { UsedPercent = 28, WindowDurationMins = 300, ResetsAt = now.AddHours(2.6).ToUnixTimeSeconds() },
                        Secondary = new() { UsedPercent = 55, WindowDurationMins = 10080, ResetsAt = now.AddDays(3.5).ToUnixTimeSeconds() }
                    }
                }
            };
            card.RefreshFrom(card.Account, card.IsCurrent);
            card.Estimate.Update(card.Account, new(new(30, 3, now, peer), peer ? null : new(120, 2, now), "LiteLLM 缓存"));
        }
        window.Updates.CurrentVersion = "26.1001.8.0"; window.Updates.TargetVersion = "26.1004.4.0"; window.Updates.HasUpdate = true;
        window.Updates.CurrentAppVersion = "26.1001.51308"; window.Updates.TargetAppVersion = "26.1004.52244";
        window.Updates.TargetState = "Ok"; window.Updates.IsUpdateReady = true; window.Updates.CanAttemptUpdate = true;
        window.Updates.StatusTitle = "示例：Codex 新版本已准备好"; window.Updates.StatusDescription = "界面测试数据；不会安装更新。";
        window.Show();
        void Assert(bool value, string name) { if (!value) throw new InvalidOperationException(name); }
        Assert(window.Accounts.Accounts.Count == 2 && !manager.Settings.AutoResetCreditsEnabled, "synthetic account startup failed");
        Assert(registration.Calls == 0, "initialization changed startup registration");
        Assert(settings.ResetT3CodexOnRestart, "T3 reset setting must default to true");
        var legacySettings = JsonSerializer.Deserialize<HostSettings>("{\"last_page\":\"accounts\",\"telegram_state_directory\":\"C:\\\\demo\"}", StateJson.Options);
        Assert(legacySettings is not null && legacySettings.ResetT3CodexOnRestart, "legacy host settings did not default ResetT3CodexOnRestart to true");
        Assert(File.Exists(Path.Combine(root, "t3-auth-state.json")), "isolated t3-auth-state.json was not written under smoke root");
        var productVersion = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        Assert(AppIdentity.Version == productVersion && window.Title == "Codex 工具箱 v" + productVersion, "window version differs from assembly metadata");
        var versionLabel = (System.Windows.Controls.TextBlock)window.FindName("VersionLabel");
        Assert(versionLabel.IsVisible && versionLabel.Text == "v" + productVersion + " · 本机工具", "sidebar version is not visible or differs from assembly metadata");
        foreach (var page in new[] { "accounts", "updates", "telegram", "settings" })
        {
            window.SelectPage(page); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout();
            Assert(window.CurrentPage == page, "navigation failed: " + page);
            if (page == "telegram") { await window.Telegram.RunAsync(new { action = "snapshot" }); Assert(window.Telegram.VisibleThreads.Count == 1 && window.Telegram.VisibleThreads[0].Selected, "Telegram fixture failed"); }
            foreach (var scale in new[] { 1.0, 1.5 }) Capture(window, Path.Combine(output, $"{page}-{scale:0.0}.png"), scale);
            if (page == "accounts")
            {
                var width = window.Width;
                window.Width = window.MinWidth;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Capture(window, Path.Combine(output, "accounts-narrow.png"), 1);
                window.Width = width;
                var current = window.Accounts.Accounts.Single(c => c.IsCurrent);
                var details = new CodexAccountManager.Views.UsageWindow(manager, current.Email, current.Estimate) { Owner = window };
                try
                {
                    details.Show();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Capture(details, Path.Combine(output, "quota-details.png"), 1);
                }
                finally { details.Close(); }
            }
        }
        window.SelectPage("updates");
        Assert(window.Updates.CanInstall && window.Updates.CurrentAppVersion != window.Updates.CurrentVersion, "dual version ready state failed");
        window.Updates.TargetState = "Servicing"; window.Updates.IsUpdateReady = false; window.Updates.CanAttemptUpdate = true;
        window.Updates.StatusTitle = "发现暂存更新，安装状态待核实";
        window.Updates.StatusDescription = "点击立即更新后会核实更新包的部署状态。如 Codex 正在运行，确认后退出并安装；系统仍在部署时会等待，最多 30 秒。";
        window.Updates.LastInstallMessage = "示例：等待后仍未就绪时，停止注册并保留诊断结果。";
        Assert(window.Updates.CanInstall && window.Updates.InstallCommand.CanExecute(null) && !window.Updates.IsUpdateReady, "servicing exit and recheck policy failed");
        foreach (var scale in new[] { 1.0, 1.5 }) Capture(window, Path.Combine(output, $"updates-servicing-{scale:0.0}.png"), scale);
        window.SelectPage("accounts");
        var lease = await window.AcquireHostOperationAsync(); Assert(window.IsHostMutation, "host operation not locked");
        var waiting = manager.SwitchAccountAsync("team@example.com"); Assert(!waiting.IsCompleted && manager.CurrentDefaultEmail == "demo@example.com", "account switch was not blocked");
        lease.Dispose(); Assert((await waiting).Success && manager.CurrentDefaultEmail == "team@example.com", "account switch did not resume"); Assert(!window.IsHostMutation, "host operation not released");
        var accountVm = window.Accounts; var telegramVm = window.Telegram; window.SelectPage("telegram"); window.SelectPage("updates"); window.SelectPage("accounts");
        Assert(ReferenceEquals(accountVm, window.Accounts) && ReferenceEquals(telegramVm, window.Telegram), "navigation discarded module state");
        Assert(!ElevatedMode.IsResultPath(Path.Combine(root, "arbitrary.json")), "invalid elevated output accepted");
        Assert(window.UpdateConfirmation.ConfirmOverride is not null, "update confirmation must use the styled dialog, not the native MessageBox");
        var updateDialogArtifacts = Path.Combine(output, "update-confirmation");
        Directory.CreateDirectory(updateDialogArtifacts);
        var updateDialog = new CodexAccountManager.Views.StyledDialogWindow();
        try
        {
            updateDialog.Configure(
                CodexUpdateManager.Services.InstallConfirmationService.BuildMessage("26.930.3930.0", "26.930.7945.0", "26.930.31416", "26.930.40906"),
                "确认更新 Codex",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            updateDialog.Show();
            foreach (var scale in new[] { 1.0, 1.5 }) Capture(updateDialog, Path.Combine(updateDialogArtifacts, $"update-confirmation-{scale:0.0}.png"), scale);
        }
        finally { updateDialog.Close(); }
        await CheckRestartConfirmationAsync(window, manager, output);
        window.Close(); Assert(!window.IsVisible && !window.AllowClose, "close-to-tray failed"); window.ShowPage("updates"); Assert(window.IsVisible && window.CurrentPage == "updates", "show navigation failed");
        var showCalls = 0;
        using (var tray = new HostTray(_ => showCalls++, () => { }, () => { }, () => { }, new HostStartupRegistration()))
        {
            var icon = typeof(HostTray).GetField("icon", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(tray)!;
            Assert(((System.Windows.Forms.NotifyIcon)icon).Text == "Codex 工具箱 v" + productVersion, "tray version differs from assembly metadata");
            var invoke = typeof(System.Windows.Forms.NotifyIcon).GetMethod("OnMouseDoubleClick", BindingFlags.NonPublic | BindingFlags.Instance)!;
            invoke.Invoke(icon, [new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Right, 2, 0, 0, 0)]); Assert(showCalls == 0, "right tray click opened window");
            invoke.Invoke(icon, [new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 2, 0, 0, 0)]); Assert(showCalls == 1, "left tray double click failed");
        }
        using (var primary = new HostSingleInstance("smoke-" + Guid.NewGuid().ToString("N"))) Assert(primary.IsPrimary, "isolated GUI mutex failed");
        Assert(bindingErrors.Errors.Count == 0, "binding errors: " + string.Join("\n", bindingErrors.Errors)); Assert(network.Calls == 0, "smoke tried HTTP");
        // Exit while the confirmation owns the transaction gate must cancel it
        // before StopAsync waits for that gate. Never invoke the real restarter.
        Task? stop = null;
        var exitLease = await window.AcquireHostOperationAsync();
        _ = window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => stop = window.StopAsync()));
        try { Assert(!window.ConfirmRestart(), "exit must refuse a pending restart"); }
        finally { exitLease.Dispose(); }
        Assert(stop is not null, "exit callback did not run inside modal loop");
        await stop!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert(window.AllowClose && !window.IsHostMutation, "exit did not drain restart gate");
        window.Close();
        PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingErrors);
        StateJson.Write(Path.Combine(output, "summary.json"), new { passed = true, application_version = productVersion, version_visible = true, tray_version = true, pages = 4, scales = new[] { 1.0, 1.5 }, host_account_gate = true,
            window_lifecycle = true, startup_registration_writes = registration.Calls, module_state_preserved = true, tray_left_right_events = true, binding_errors = bindingErrors.Errors.Count,
            elevated_path_boundary = true, update_dual_versions = true, update_servicing_exit_recheck = true,
            restart_confirmation_owner = true, restart_confirmation_tray_reactivation = true, restart_confirmation_exit = true,
            synthetic = true, network_calls = network.Calls });
    }
    private static async Task CheckRestartConfirmationAsync(ShellWindow window, AccountManager manager, string output)
    {
        void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        foreach (var state in new[] { "visible", "tray", "minimized" })
        {
            window.ShowPage("accounts");
            if (state == "tray") window.Hide();
            if (state == "minimized") window.WindowState = WindowState.Minimized;
            Exception? failure = null;
            Task? waiting = null;
            using (await window.AcquireHostOperationAsync())
            {
                waiting = manager.SwitchAccountAsync("team@example.com");
                _ = window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    var dialog = System.Windows.Application.Current.Windows.OfType<CodexAccountManager.Views.StyledDialogWindow>()
                        .SingleOrDefault(item => item.IsVisible && item.Title == "重启 Codex");
                    try
                    {
                        Assert(dialog is not null && dialog.Owner == window, state + ": confirmation has no owner");
                        Assert(window.IsVisible && window.WindowState != WindowState.Minimized, state + ": owner not restored");
                        Assert(waiting is { IsCompleted: false }, state + ": confirmation lost transaction gate");
                        window.ShowPage("updates");
                        Assert(window.CurrentPage == "accounts", state + ": navigation ran behind modal");
                        Assert(dialog!.IsVisible && dialog.IsActive, state + ": pending dialog not activated");
                        Capture(dialog, Path.Combine(output, "restart-confirmation-" + state + ".png"), 1);
                        var buttons = (System.Windows.Controls.StackPanel)dialog.FindName("ButtonsPanel");
                        var no = buttons.Children.OfType<System.Windows.Controls.Button>().Single(button => Equals(button.Content, "否"));
                        Assert(no.IsDefault && no.IsCancel, "restart confirmation must default to refusal");
                        no.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { dialog?.Close(); }
                }));
                var confirmed = window.ConfirmRestart();
                if (failure is not null) throw failure;
                Assert(!confirmed, state + ": refusal unexpectedly authorized restart");
            }
            await waiting!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert(!window.IsHostMutation, state + ": refusal did not release host gate");
        }
        // Modeless quota alerts must not become navigation blockers.
        var alert = CodexAccountManager.Views.StyledDialogWindow.ShowAlert(window, "离线测试", "提示");
        try { window.ShowPage("updates"); Assert(window.CurrentPage == "updates", "modeless alert blocked navigation"); }
        finally { alert.Close(); }
    }
    private static void Capture(Window window, string path, double scale)
    {
        // Include the window background and outer padding for the details view.
        var root = window is CodexAccountManager.Views.UsageWindow
            ? (FrameworkElement)VisualTreeHelper.GetChild(window, 0)
            : (FrameworkElement)window.Content;
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale), (int)Math.Ceiling(root.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(root); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var file = File.Create(path); encoder.Save(file);
    }
    private sealed class NoStartup : IStartupRegistration { public int Calls { get; private set; } public void SetEnabled(bool enabled) { Calls++; throw new InvalidOperationException("smoke must not write startup"); } }
    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) { Calls++; throw new InvalidOperationException("smoke network forbidden"); }
    }
    private sealed class BindingErrors : TraceListener
    {
        public List<string> Errors { get; } = [];
        public override void Write(string? text) { if (!string.IsNullOrEmpty(text)) Errors.Add(text); }
        public override void WriteLine(string? text) => Write(text);
    }
    private sealed class IsolatedEnvironment : IDisposable
    {
        private readonly Dictionary<string, string?> values = new[] { "CODEX_TG_BOT_TOKEN", "CODEX_TG_CHAT_ID" }.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        public IsolatedEnvironment() { foreach (var name in values.Keys) Environment.SetEnvironmentVariable(name, null); }
        public void Dispose() { foreach (var item in values) Environment.SetEnvironmentVariable(item.Key, item.Value); }
    }
    private sealed class OfflineCodex : ICodexService
    {
        public CodexCliInfo DetectCli(string? configuredPath = null) => new(null, null, "离线测试");
        public Task<CodexRateLimitQueryResult> QueryRateLimitsAsync(AccountRecord account, string codexPath, bool includeResetCredits = false, CancellationToken cancellationToken = default) => throw new InvalidOperationException("network disabled");
        public Task<ResetCreditsQueryResult> QueryResetCreditsAsync(AccountRecord account, CancellationToken cancellationToken = default) => throw new InvalidOperationException("network disabled");
        public Task<ResetCreditConsumeResult> ConsumeResetCreditAsync(AccountRecord account, string creditId, string redeemRequestId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("consumption disabled");
        public Task<CodexDetailsQueryResult> QueryDetailsAsync(AccountRecord account, string codexPath, CancellationToken cancellationToken = default) => throw new InvalidOperationException("network disabled");
        public Task<LoginWorkflowResult> LoginAsync(string codexPath, string? expectedEmail, IProgress<LoginProgress>? progress = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("login disabled");
    }
}
