using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CodexAccountManager;
using CodexAccountManager.Models;
using CodexAccountManager.Services;
using CodexAccountManager.ViewModels;
using CodexAccountManager.Views;

internal static partial class Program
{
    private const string CredentialEmail = "credential-ui@example.com";
    private static byte[] CredentialAuth(string version) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    { auth_mode = "chatgpt", email = CredentialEmail, tokens = new { access_token = "synthetic-" + version, id_token = "synthetic" } }));

    private static void RunCredentialSmoke()
    {
        var root = Path.Combine(Path.GetTempPath(), "codextools-credential-ui", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "profile"));
        paths.EnsureDirectories(); Directory.CreateDirectory(paths.CodexHome);
        File.WriteAllBytes(paths.AuthFile, CredentialAuth("A"));
        using var logger = new SafeLogger(paths);
        var service = new CredentialUiService();
        using var manager = new AccountManager(paths, logger, service);
        PumpTask(manager.InitializeAsync(synchronizeStartup: false));
        using var model = new MainViewModel(manager);
        var page = new ModulePage { DataContext = model };
        var window = new Window { Content = page, Width = 1050, Height = 740, Title = "Synthetic credential UI acceptance" };
        model.OwnerWindow = window;
        window.Show();
        try
        {
            PumpTask(manager.LoginAsync(CredentialEmail)); PumpTask(Task.Delay(150)); FlushUi();
            var card = model.Accounts.Single();
            Assert(card.IsCurrent && card.HasPendingCredential && card.ApplyStoredCredentialCommand.CanExecute(null), "same-account apply is reachable in production ModulePage");
            var artifacts = Path.Combine(FindProjectRoot(), "artifacts", "credential-ui"); Directory.CreateDirectory(artifacts);
            SaveCredentialScreenshot(page, Path.Combine(artifacts, "pending-100.png"), 1);
            SaveCredentialScreenshot(page, Path.Combine(artifacts, "pending-150.png"), 1.5);
            RunCredentialButton(window, card.ApplyStoredCredentialCommand, () => File.ReadAllBytes(paths.AuthFile).SequenceEqual(CredentialAuth("B")) && !model.IsBusy);
            card = model.Accounts.Single();
            Assert(!card.HasPendingCredential, "apply clears pending state after readback");

            service.Bytes = CredentialAuth("C"); PumpTask(manager.LoginAsync(CredentialEmail)); FlushUi(); card = model.Accounts.Single();
            RunCredentialButton(window, card.AcceptRealCredentialCommand, () => !model.Accounts.Single().HasPendingCredential && !model.IsBusy);
            Assert(File.ReadAllBytes(manager.Accounts.Single().AuthFilePath).SequenceEqual(CredentialAuth("B")), "accept-current writes current bytes into library");

            service.Bytes = CredentialAuth("D");
            service.DuringLogin = () => File.WriteAllBytes(manager.Accounts.Single().AuthFilePath, CredentialAuth("E"));
            PumpTask(manager.LoginAsync(CredentialEmail)); service.DuringLogin = null; FlushUi(); card = model.Accounts.Single();
            Assert(card.HasCandidates && card.SelectedCandidate is not null && card.CanSaveCandidate, "candidate selector has a reachable default selection");
            SaveCredentialScreenshot(page, Path.Combine(artifacts, "candidate-100.png"), 1);
            RunCredentialButton(window, card.SaveCandidateCommand, () => !model.Accounts.Single().HasCandidates && !model.IsBusy);
            Assert(File.ReadAllBytes(paths.AuthFile).SequenceEqual(CredentialAuth("B")) && File.ReadAllBytes(manager.Accounts.Single().AuthFilePath).SequenceEqual(CredentialAuth("D")), "candidate save changes library only");
            card = model.Accounts.Single(); card.SetRecoveryBlocked(true);
            Assert(!card.ApplyStoredCredentialCommand.CanExecute(null) && !card.AcceptRealCredentialCommand.CanExecute(null) && !card.SaveCandidateCommand.CanExecute(null), "recovery disables all credential-changing buttons");
            card.SetRecoveryBlocked(false); card.SetCredentialOperationsBlocked(true);
            Assert(!card.ApplyStoredCredentialCommand.CanExecute(null), "global busy blocks credential commands");
            card.SetCredentialOperationsBlocked(false);

            // Exercise the production recovery banner and explicit archive action without authenticating.
            var id = "switch-ui-legacy";
            PumpTask(JsonStore.WriteAtomicAsync(Path.Combine(paths.RecoveryDirectory, id + ".json"),
                new RecoveryTransaction(id, paths.AuthFile, "", CredentialEmail, CredentialEmail, DateTimeOffset.UtcNow)));
            PumpTask(manager.RecheckRecoveryAsync()); FlushUi();
            Assert(model.HasRecovery && model.AbandonRecoveryCommand.CanExecute(null), "legacy recovery has a GUI exit");
            SaveCredentialScreenshot(page, Path.Combine(artifacts, "recovery-100.png"), 1);
            RunCredentialButton(window, model.AbandonRecoveryCommand, () => !manager.RecoveryBlocked && !model.IsBusy);
            Assert(File.ReadAllBytes(paths.AuthFile).SequenceEqual(CredentialAuth("B")), "GUI abandon does not change auth bytes");
            Console.WriteLine("[PASS] production credential GUI: apply, accept-current, candidate selection/save, owner-bound default-No confirmation, recovery archive, busy locks, 100%/150% render; synthetic only");
        }
        finally { window.Close(); manager.Dispose(); logger.Dispose(); AtomicFile.TryDeleteDirectory(root); }
    }

    private static void SaveCredentialScreenshot(ModulePage page, string path, double scale)
    {
        page.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(page.ActualWidth * scale),
            (int)Math.Ceiling(page.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        // ModulePage inherits its white background from the host; include it when
        // rendering the actual control without window chrome or desktop DPI transforms.
        var background = new DrawingVisual();
        using (var context = background.RenderOpen())
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, page.ActualWidth, page.ActualHeight));
        bitmap.Render(background);
        bitmap.Render(page);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path); encoder.Save(stream);
    }

    private static void RunCredentialButton(Window owner, AsyncRelayCommand command, Func<bool> finished)
    {
        FlushUi();
        var button = VisualDescendants<Button>(owner).Single(b => ReferenceEquals(b.Command, command));
        Assert(button.IsVisible && button.IsEnabled, "bound credential button is visible and enabled");
        var confirmed = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        var deadline = DateTime.UtcNow.AddSeconds(10);
        timer.Tick += (_, _) =>
        {
            var dialog = owner.OwnedWindows.OfType<StyledDialogWindow>().SingleOrDefault(w => w.IsVisible);
            if (dialog is not null)
            {
                var buttons = VisualDescendants<Button>(dialog).ToArray();
                Assert(buttons.Single(b => Equals(b.Content, "否")).IsDefault, "confirmation defaults to No");
                confirmed = true;
                buttons.Single(b => Equals(b.Content, "是")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            if (DateTime.UtcNow > deadline) foreach (var dialogWindow in owner.OwnedWindows.OfType<Window>().ToArray()) dialogWindow.Close();
        };
        timer.Start();
        try
        {
            command.Execute(button.CommandParameter);
            PumpTask(WaitAsync()); FlushUi();
            Assert(confirmed && finished(), "confirmed GUI action has independent file/state readback");
        }
        finally { timer.Stop(); }
        async Task WaitAsync()
        {
            while ((!confirmed || !finished()) && DateTime.UtcNow <= deadline) await Task.Delay(20);
        }
    }

    private sealed class CredentialUiService : ICodexService
    {
        public byte[] Bytes { get; set; } = CredentialAuth("B");
        public Action? DuringLogin { get; set; }
        public CodexCliInfo DetectCli(string? configuredPath = null) => new("synthetic-no-process", "test", null);
        public Task<LoginWorkflowResult> LoginAsync(string path, string? expected, IProgress<LoginProgress>? progress = null, CancellationToken cancellationToken = default)
        { DuringLogin?.Invoke(); return Task.FromResult(new LoginWorkflowResult(Bytes, new AuthFileParser().ParseBytes(Bytes), false)); }
        public Task<CodexRateLimitQueryResult> QueryRateLimitsAsync(AccountRecord account, string path, bool includeResetCredits = false, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected query in credential UI smoke.");
        public Task<CodexDetailsQueryResult> QueryDetailsAsync(AccountRecord account, string path, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected query.");
        public Task<ResetCreditsQueryResult> QueryResetCreditsAsync(AccountRecord account, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected query.");
        public Task<ResetCreditConsumeResult> ConsumeResetCreditAsync(AccountRecord account, string id, string request, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Real credit use forbidden.");
    }
}
