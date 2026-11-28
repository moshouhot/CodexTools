using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Xml.Linq;

using CodexAccountManager;
using CodexAccountManager.Models;
using CodexAccountManager.Services;
using CodexAccountManager.ViewModels;
using CodexAccountManager.Views;

internal static partial class Program
{
    [STAThread]
    public static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources = ReadProductionResources();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var tray = new TrayIconService();
        var root = Path.Combine(Path.GetTempPath(), "codex-account-manager-ui-smoke", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "profile"));
        paths.EnsureDirectories();
        using var logger = new SafeLogger(paths);
        using var manager = new AccountManager(paths, logger);

        var mainViewModel = new MainViewModel(manager);
        var main = new MainWindow { DataContext = mainViewModel };
        var settings = new SettingsWindow(manager);
        settings.Show();
        FlushUi();
        Assert(((CheckBox)settings.FindName("AutoResetCreditsCheckBox")).IsChecked == false &&
               ((ComboBox)settings.FindName("AutoResetLeadComboBox")).SelectedIndex == 1 &&
               !((Button)settings.FindName("AcknowledgeResetPauseButton")).IsEnabled,
            "automatic reset settings must default off with ten-minute lead and no paused accounts");
        var settingsArtifacts = Path.Combine(FindProjectRoot(), "artifacts", "auto-reset-ui");
        Directory.CreateDirectory(settingsArtifacts);
        SaveScreenshot(settings, Path.Combine(settingsArtifacts, "settings-100.png"), 1);
        SaveScreenshot(settings, Path.Combine(settingsArtifacts, "settings-150.png"), 1.5);
        settings.Hide();
        Console.WriteLine("[PASS] automatic reset settings defaults, five/ten-minute selector and 100%/150% render");
        var details = new UsageWindow(manager, "test@example.com");
        var login = new LoginWindow(manager, null);
        var styledDialog = new StyledDialogWindow();
        styledDialog.Configure(
            "确认操作？",
            "确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        styledDialog.Show();
        styledDialog.Close();
        var cascadedAlert = StyledDialogWindow.ShowAlert(
            main,
            "账号【test@example.com】的额度已恢复：\n· 5小时额度：0% → 100%（+100%）",
            "额度已恢复",
            MessageBoxImage.Information,
            cascadeIndex: 1);
        cascadedAlert.Close();
        RunQuotaAlertReplacementSmoke(main, manager);
        if (Environment.GetEnvironmentVariable("CAM_UI_TOAST_SMOKE") == "1")
        {
            tray.ShowQuotaToast("5小时额度已耗尽", "账号【test@example.com】的 5 小时额度已耗尽（剩余 0%）", isWarning: true);
            tray.ShowQuotaToast("额度已恢复", "账号【test@example.com】的额度已恢复：\n· 5小时额度：0% → 100%（+100%）", isWarning: false);
        }
        RunResetCreditsWindowSmoke();
        RunCredentialSmoke();
        login.Close();
        details.Close();
        settings.Close();
        mainViewModel.Dispose();
        main.Close();
        app.Shutdown();
        AtomicFile.TryDeleteDirectory(root);
        Console.WriteLine("UI smoke tests passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
    }

    private static string FindProjectRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src", "CodexAccountManager", "App.xaml"))) return directory.FullName;
        throw new InvalidOperationException("UI smoke must run from the project checkout.");
    }

    private static ResourceDictionary ReadProductionResources()
    {
        // Read exactly the production styles without instantiating its App or running real startup.
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var source = XDocument.Load(Path.Combine(FindProjectRoot(), "src", "CodexAccountManager", "App.xaml"));
        var resources = source.Root!.Element(presentation + "Application.Resources")!;
        var dictionary = new XElement(presentation + "ResourceDictionary",
            new XAttribute("xmlns", presentation.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
            resources.Elements());
        return (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
    }

    private static void RunResetCreditsWindowSmoke()
    {
        var artifacts = Path.Combine(FindProjectRoot(), "artifacts", "reset-credits-ui");
        Directory.CreateDirectory(artifacts);
        var firstExpiry = new DateTimeOffset(2027, 1, 5, 6, 2, 21, TimeSpan.FromHours(8));
        var current = Summary(
            Credit("last", firstExpiry.AddDays(25)),
            Credit("first", firstExpiry),
            Credit("next", firstExpiry.AddDays(18)));
        var refreshCalls = 0;
        var useCalls = 0;
        var completion = new TaskCompletionSource<ResetCreditUseOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new ResetCreditsViewModel("synthetic@example.com",
            _ => { refreshCalls++; return Task.FromResult(current); },
            (_, _, _) => { useCalls++; return completion.Task; },
            _ => true,
            () => current);
        var window = new ResetCreditsWindow(viewModel);
        window.Show();
        FlushUi();
        Assert(refreshCalls == 1 && viewModel.AvailableCount == 3, "showing the popup should perform exactly one synthetic detail query");
        Assert(viewModel.Credits.First().CreditId == "first" && viewModel.Credits.First().IsPreferred, "the popup should prefer the earliest expiration");
        var useButtons = VisualDescendants<Button>(window).Where(button => ReferenceEquals(button.Command, viewModel.UseCommand)).ToArray();
        Assert(useButtons.Length == 1 && useButtons.Single().IsEnabled &&
               ReferenceEquals(useButtons.Single().CommandParameter, viewModel.Credits.First()),
            "the popup must have one use button targeting the earliest-expiry credit");
        SaveScreenshot(window, Path.Combine(artifacts, "reset-credits-100.png"), 1);
        SaveScreenshot(window, Path.Combine(artifacts, "reset-credits-150.png"), 1.5);
        var selected = viewModel.Credits.First();
        var usingTask = viewModel.UseAsync(selected);
        FlushUi();
        Assert(viewModel.IsUsing && !viewModel.CanClose && useButtons.All(button => !button.IsEnabled), "a pending use should disable all row buttons and block closing");
        window.Close();
        Assert(window.IsVisible, "closing during consumption should be canceled");
        PumpTask(viewModel.UseAsync(selected));
        Assert(useCalls == 1, "a repeated click must not start another consume");
        current = Summary(Credit("next", firstExpiry.AddDays(18)), Credit("last", firstExpiry.AddDays(25)));
        completion.SetResult(new(true, false, "完全重置已完成。"));
        PumpTask(usingTask);
        FlushUi();
        Assert(viewModel.AvailableCount == 2 && viewModel.Credits.All(item => item.CreditId != "first"), "popup should remove consumed credit after readback");
        Assert(ReferenceEquals(useButtons.Single().CommandParameter, viewModel.Credits.First()) &&
               viewModel.Credits.First().CreditId == "next", "the sole use button must advance automatically to the next expiration after readback");
        window.Close();
        Assert(!window.IsVisible && !viewModel.CanRefresh, "closing should dispose popup view model");
        Console.WriteLine("[PASS] reset popup XAML, sorting, 100%/150% render, busy lock, readback, and lifecycle");

        var emptyModel = new ResetCreditsViewModel("empty@example.com",
            _ => Task.FromResult(Summary()),
            (_, _, _) => throw new InvalidOperationException("empty popup must not consume"),
            _ => false);
        var emptyWindow = new ResetCreditsWindow(emptyModel);
        emptyWindow.Show();
        FlushUi();
        Assert(!emptyModel.HasCredits && emptyModel.AvailableCount == 0 && !emptyModel.UseCommand.CanExecute(null), "empty popup should disable consumption");
        SaveScreenshot(emptyWindow, Path.Combine(artifacts, "reset-credits-empty.png"), 1);
        emptyWindow.Close();
        Console.WriteLine("[PASS] reset popup empty state");

        var unavailable = Credit("unavailable", firstExpiry, "redeemed");
        var unknownType = Credit("unknown-type", firstExpiry.AddDays(5));
        unknownType.ResetType = "future_reset_type";
        unknownType.Title = string.Concat(Enumerable.Repeat("很长的券标题与说明文本", 15));
        var longEmail = new string('a', 120) + "@synthetic.example.com";
        var longModel = new ResetCreditsViewModel(longEmail,
            _ => Task.FromResult(Summary(unavailable, unknownType)),
            (_, _, _) => throw new InvalidOperationException("unavailable popup must not consume"),
            _ => false);
        var longWindow = new ResetCreditsWindow(longModel);
        longWindow.Show();
        FlushUi();
        Assert(longModel.Credits.All(item => !item.CanUse), "unknown type and redeemed credits must have disabled use buttons");
        var unavailableButtons = VisualDescendants<Button>(longWindow).Where(button => ReferenceEquals(button.Command, longModel.UseCommand)).ToArray();
        Assert(unavailableButtons.Length == 1 && !unavailableButtons.Single().IsEnabled, "the single use button must be disabled when no supported credit is available");
        SaveScreenshot(longWindow, Path.Combine(artifacts, "reset-credits-long.png"), 1);
        longWindow.Close();
        Console.WriteLine("[PASS] reset popup long text and unavailable credit state");
        Console.WriteLine($"Reset-credit UI artifacts: {artifacts}");
    }

    private static void RunQuotaAlertReplacementSmoke(MainWindow owner, AccountManager manager)
    {
        var viewModel = new MainViewModel(manager) { OwnerWindow = owner };
        var wasVisible = owner.IsVisible;
        if (!wasVisible)
        {
            owner.Show();
            FlushUi();
        }

        try
        {
            viewModel.ShowAccountAlert(
                "alpha@example.com",
                "账号【alpha@example.com】的额度已恢复：\n· 5小时额度：0% → 100%（+100%）",
                "额度已恢复",
                MessageBoxImage.Information);
            FlushUi();
            var alphaFirst = viewModel.TryGetActiveAccountAlert("alpha@example.com");
            Assert(alphaFirst is { IsVisible: true } && viewModel.ActiveAccountAlertCount == 1,
                "first alert for alpha must open and be tracked");
            alphaFirst!.Left = 180;
            alphaFirst.Top = 160;
            FlushUi();

            viewModel.ShowAccountAlert(
                "beta@example.com",
                "账号【beta@example.com】的额度已恢复：\n· 5小时额度：10% → 100%（+90%）",
                "额度已恢复",
                MessageBoxImage.Information);
            FlushUi();
            var betaFirst = viewModel.TryGetActiveAccountAlert("beta@example.com");
            Assert(betaFirst is { IsVisible: true } && alphaFirst.IsVisible && viewModel.ActiveAccountAlertCount == 2,
                "alerts for different accounts must stay open independently");

            viewModel.ShowAccountAlert(
                "ALPHA@EXAMPLE.COM",
                "账号【alpha@example.com】的额度已恢复：\n· 周额度：40% → 100%（+60%）",
                "额度已恢复",
                MessageBoxImage.Information);
            FlushUi();
            var alphaSecond = viewModel.TryGetActiveAccountAlert("alpha@example.com");
            Assert(alphaSecond is { IsVisible: true } && !ReferenceEquals(alphaFirst, alphaSecond),
                "a newer alert for the same account must open a replacement popup");
            Assert(!alphaFirst.IsVisible, "the previous popup for the same account must be closed on replacement");
            Assert(betaFirst!.IsVisible && viewModel.ActiveAccountAlertCount == 2,
                "replacing alpha's popup must not close beta's popup or accumulate count");
            Assert(alphaSecond!.MessageText.Text.Contains("周额度：40% → 100%", StringComparison.Ordinal),
                "replacement popup must display the latest message");
            Assert(Math.Abs(alphaSecond.Left - 180) < 1 && Math.Abs(alphaSecond.Top - 160) < 1,
                "replacement popup must preserve the previous popup position when valid");

            viewModel.ShowAccountAlert(
                "alpha@example.com",
                "账号【alpha@example.com】的 5 小时额度已耗尽（剩余 0%）。",
                "5小时额度已耗尽",
                MessageBoxImage.Warning);
            FlushUi();
            var alphaThird = viewModel.TryGetActiveAccountAlert("alpha@example.com");
            Assert(alphaThird is { IsVisible: true } && !alphaSecond.IsVisible && alphaThird.Title == "5小时额度已耗尽",
                "a newer depletion alert must also replace the account's previous recovery popup");

            alphaThird!.Close();
            FlushUi();
            Assert(viewModel.TryGetActiveAccountAlert("alpha@example.com") is null && viewModel.ActiveAccountAlertCount == 1,
                "closing an alert manually must remove it from active tracking");

            viewModel.Dispose();
            FlushUi();
            Assert(!betaFirst.IsVisible && viewModel.ActiveAccountAlertCount == 0,
                "disposing MainViewModel must close all remaining active quota alerts");
            Console.WriteLine("[PASS] per-account quota alert replacement, position preservation, isolation, and cleanup");
        }
        finally
        {
            viewModel.Dispose();
            if (!wasVisible && owner.IsVisible)
            {
                owner.Hide();
                FlushUi();
            }
        }
    }

    private static RateLimitResetCredit Credit(string id, DateTimeOffset expiry, string status = "available") => new()
    {
        Id = id,
        ExpiresAt = expiry,
        ResetType = "codex_rate_limits",
        Status = status,
        Title = "完全重置（每周 + 5 小时）",
    };

    private static RateLimitResetCreditsSummary Summary(params RateLimitResetCredit[] credits) => new()
    {
        AvailableCount = credits.Count(credit => credit.Status == "available"),
        Credits = credits.ToList(),
    };

    private static void FlushUi() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static void PumpTask(Task task)
    {
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
                TaskScheduler.FromCurrentSynchronizationContext());
            Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T matching) yield return matching;
            foreach (var descendant in VisualDescendants<T>(child)) yield return descendant;
        }
    }

    private static void SaveScreenshot(Window window, string path, double scale)
    {
        window.UpdateLayout();
        var surface = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        var image = new RenderTargetBitmap(
            (int)Math.Ceiling(surface.ActualWidth * scale),
            (int)Math.Ceiling(surface.ActualHeight * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
            context.DrawRectangle(new VisualBrush(surface), null, new Rect(0, 0, surface.ActualWidth, surface.ActualHeight));
        image.Render(drawing);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
