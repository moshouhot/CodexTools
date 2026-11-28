using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodexAccountManager.Models;
using CodexAccountManager.Services;

internal static class CredentialRegressionTests
{
    private const string Email = "credentials@example.com";
    private static void Check(bool condition, string reason)
    { if (!condition) throw new InvalidOperationException("Credential regression: " + reason); }
    private static string F(byte[] bytes) => AuthFileParser.ComputeFingerprint(bytes);
    internal static byte[] Auth(string version, string email = Email) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        auth_mode = "chatgpt", email, tokens = new { access_token = "synthetic-" + version, id_token = "synthetic" }, version,
    }));
    private static async Task Throws(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) when (e is AuthDataException or RecoveryBlockedException or CriticalRecoveryException or IOException or InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected an explicit rejected operation.");
    }

    public static async Task RunAsync()
    {
        (string Name, Func<Task> Run)[] cases =
        [
            ("01 same-account apply preserves selected library bytes", ApplyAsync),
            ("02 identical credentials are a zero-write no-op", NoOpAsync),
            ("03 startup preserves pending login credentials", StartupPendingAsync),
            ("04 file watcher preserves divergent library bytes", WatcherAsync),
            ("05 manual sync preserves pending library bytes", ManualSyncAsync),
            ("06 cross-account source conflict preserves both snapshots", SourceConflictAsync),
            ("07 same-email wrong readback never reports success", WrongReadbackAsync),
            ("08 v2 recovery uses exact content on both endpoints", RecoveryEndpointsAsync),
            ("09 legacy transaction is not auto-resolved by email", LegacyAsync),
            ("10 stale query result cannot replace a newer library", StaleQueryAsync),
            ("11 backend rejects foreign accept and stale confirmation", ActionGuardsAsync),
            ("12 real-only refresh is adopted without pending state", RealRefreshAsync),
            ("13 two-sided changes produce a retained conflict", TwoSidesAsync),
            ("14 no-baseline differences do not guess recency", NoBaselineAsync),
            ("15 first-run baseline requires agreed snapshots", BaselineBootstrapAsync),
            ("16 deferred state persists and reopens on new content", DeferredAsync),
            ("17 restart reconciles resolved pending state", RestartReconcileAsync),
            ("18 direct Transfer import shares the commit gate", ImportGateAsync),
            ("19 store CAS permits only one competing writer", CasRaceAsync),
            ("20 abandoning a legacy no-backup transaction unlocks", AbandonAsync),
            ("21 abandonment binds both transaction and observed file", AbandonConfirmationAsync),
            ("22 invalid and other-account observations cannot sync", InvalidAsync),
            ("23 unequal snapshots cannot form a baseline", BaselineInvariantAsync),
            ("24 confirmed target changes are rejected before commit", TargetChangedAsync),
            ("25 conditional write binds normalized account identity", CasIdentityAsync),
            ("26 login CAS conflict retains a selectable candidate", LoginCandidateAsync),
            ("27 temp-home source version is the copied input", TempSourceAsync),
            ("28 every credential persistence checkpoint recovers", PersistenceFaultsAsync),
            ("29 absent previous file differs from unknown legacy", PreviousAbsentAsync),
            ("30 every abandonment move checkpoint survives restart", ArchiveFaultsAsync),
        ];
        foreach (var (name, run) in cases) { await run(); Console.WriteLine("[PASS] credential " + name); }
        Console.WriteLine($"Credential regressions passed: {cases.Length}; synthetic local files only; network calls: 0.");
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "codextools-credentials", Guid.NewGuid().ToString("N"));
        public AppPaths Paths { get; }
        public SafeLogger Logger { get; }
        public Fake Service { get; } = new();
        public AccountManager Manager { get; private set; }
        public string Library => Manager.Accounts.Single(a => a.NormalizedEmail == Email).AuthFilePath;
        public Fixture(ICredentialPersistenceHooks? persistence = null, IAccountSwitchHooks? switching = null)
        {
            Paths = new(Path.Combine(Root, "data"), Path.Combine(Root, "profile")); Paths.EnsureDirectories();
            Directory.CreateDirectory(Paths.CodexHome);
            Logger = new(Paths);
            File.WriteAllBytes(Paths.AuthFile, Auth("A"));
            Manager = new(Paths, Logger, Service, switching, persistenceHooks: persistence);
        }
        public Task Init() => Manager.InitializeAsync(synchronizeStartup: false);
        public async Task Login(string version)
        { Service.LoginBytes = Auth(version); await Manager.LoginAsync(Email); }
        public async Task Restart(ICredentialPersistenceHooks? hooks = null)
        {
            Manager.Dispose(); Manager = new(Paths, Logger, Service, persistenceHooks: hooks); await Init();
        }
        public async Task Same(byte[] expected, string path) => Check((await File.ReadAllBytesAsync(path)).SequenceEqual(expected), path);
        public void Dispose() { Manager.Dispose(); Logger.Dispose(); AtomicFile.TryDeleteDirectory(Root); }
    }

    private sealed class Fake : ICodexService
    {
        public byte[] LoginBytes { get; set; } = Auth("B");
        public Func<Task>? DuringLogin { get; set; }
        public Func<AccountRecord, Task>? DuringQuery { get; set; }
        public byte[]? QueryBytes { get; set; }
        public CodexCliInfo DetectCli(string? configuredPath = null) => new("synthetic-no-process", "test", null);
        public async Task<LoginWorkflowResult> LoginAsync(string path, string? expected,
            IProgress<LoginProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (DuringLogin is not null) await DuringLogin();
            return new(LoginBytes, new AuthFileParser().ParseBytes(LoginBytes), false);
        }
        public async Task<CodexRateLimitQueryResult> QueryRateLimitsAsync(AccountRecord account, string path,
            bool includeResetCredits = false, CancellationToken cancellationToken = default)
        {
            var source = F(await File.ReadAllBytesAsync(account.AuthFilePath, cancellationToken));
            if (DuringQuery is not null) await DuringQuery(account);
            return new(new RateLimitResponse(), QueryBytes, null, source);
        }
        public Task<CodexDetailsQueryResult> QueryDetailsAsync(AccountRecord account, string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CodexDetailsQueryResult(null, new UsageResponse(), null));
        public Task<ResetCreditsQueryResult> QueryResetCreditsAsync(AccountRecord account, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ResetCreditsQueryResult(new() { AvailableCount = 0 }, DateTimeOffset.UtcNow));
        public Task<ResetCreditConsumeResult> ConsumeResetCreditAsync(AccountRecord account, string id, string request,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("No credential regression may consume a credit.");
    }
    private sealed class PersistHook : ICredentialPersistenceHooks
    {
        public string? FailAt { get; set; }
        public Task CheckpointAsync(string checkpoint, CancellationToken cancellationToken)
        {
            if (checkpoint == FailAt) { FailAt = null; throw new IOException("Synthetic disk checkpoint: " + checkpoint); }
            return Task.CompletedTask;
        }
    }
    private sealed class SwitchHook : IAccountSwitchHooks
    {
        public Func<bool, Task>? Action { get; set; }
        public Task AfterAtomicReplaceAsync(string email, bool rollback, CancellationToken ct) => Action?.Invoke(rollback) ?? Task.CompletedTask;
    }

    private static async Task ApplyAsync()
    {
        using var f = new Fixture(); await f.Init(); await f.Login("B");
        Check(f.Manager.GetCredentialState(Email)?.Decision == CredentialDecision.StoredChangedOnly, "login must immediately expose apply state");
        var result = await f.Manager.ApplyStoredCredentialAsync(Email, await f.Manager.ReadCurrentAuthConfirmationAsync(), F(Auth("B")));
        Check(result.Success, "same-email apply"); await f.Same(Auth("B"), f.Paths.AuthFile); await f.Same(Auth("B"), f.Library);
    }
    private static async Task NoOpAsync()
    {
        using var f = new Fixture(); await f.Init(); var real = File.GetLastWriteTimeUtc(f.Paths.AuthFile); var stored = File.GetLastWriteTimeUtc(f.Library);
        Check((await f.Manager.SwitchAccountAsync(Email)).Success, "no-op success");
        Check(real == File.GetLastWriteTimeUtc(f.Paths.AuthFile) && stored == File.GetLastWriteTimeUtc(f.Library), "no credential writes");
    }
    private static async Task StartupPendingAsync()
    { using var f = new Fixture(); await f.Init(); await f.Login("B"); await f.Restart(); await f.Same(Auth("B"), f.Library); Check(f.Manager.GetCredentialState(Email) is not null, "startup pending"); }
    private static async Task WatcherAsync()
    {
        using var f = new Fixture(); await f.Init(); await f.Login("B"); await File.WriteAllBytesAsync(f.Paths.AuthFile, Auth("C"));
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (f.Manager.GetCredentialState(Email)?.RealFingerprint != F(Auth("C")) && DateTime.UtcNow < deadline) await Task.Delay(50);
        Check(f.Manager.GetCredentialState(Email)?.Decision == CredentialDecision.Conflict, "watcher must execute, not merely input sent"); await f.Same(Auth("B"), f.Library);
    }
    private static async Task ManualSyncAsync()
    { using var f = new Fixture(); await f.Init(); await f.Login("B"); await f.Manager.SyncCurrentAuthAsync(); await f.Same(Auth("B"), f.Library); }
    private static async Task SourceConflictAsync()
    {
        using var f = new Fixture(); await f.Init(); await f.Login("B");
        await File.WriteAllBytesAsync(f.Paths.AuthFile, Auth("C"));
        await File.WriteAllBytesAsync(Path.Combine(f.Paths.AccountsDirectory, "auth_other@example.com.json"), Auth("X", "other@example.com"));
        await f.Restart(); Check((await f.Manager.SwitchAccountAsync("other@example.com")).Success, "cross-account switch");
        await f.Same(Auth("B"), f.Library);
        var pending = f.Manager.GetCredentialState(Email)!;
        var directory = Path.Combine(f.Paths.DataRoot, "conflicts", Uri.EscapeDataString(Email));
        await f.Same(Auth("C"), Path.Combine(directory, pending.RealCopy!)); await f.Same(Auth("B"), Path.Combine(directory, pending.StoredCopy!));
    }
    private static async Task WrongReadbackAsync()
    {
        var hook = new SwitchHook(); using var f = new Fixture(switching: hook); await f.Init(); await f.Login("B");
        hook.Action = rollback => rollback ? Task.CompletedTask : File.WriteAllBytesAsync(f.Paths.AuthFile, Auth("C"));
        await Throws(async () => await f.Manager.SwitchAccountAsync(Email));
        Check(f.Manager.RecoveryBlocked, "external third snapshot blocks"); await f.Same(Auth("C"), f.Paths.AuthFile);
    }
    private static async Task WriteMarker(Fixture f, string id, int schema, PreviousExistence existence, byte[]? previous, byte[] target)
    {
        var backup = previous is null ? "" : Path.Combine(f.Paths.RecoveryDirectory, id + ".auth");
        if (previous is not null) await File.WriteAllBytesAsync(backup, previous);
        await JsonStore.WriteAtomicAsync(Path.Combine(f.Paths.RecoveryDirectory, id + ".json"),
            new RecoveryTransaction(id, f.Paths.AuthFile, backup, previous is null ? null : Email, Email,
                DateTimeOffset.UtcNow, schema, existence, previous is null ? null : F(previous), schema == 2 ? F(target) : null));
    }
    private static async Task RecoveryEndpointsAsync()
    {
        foreach (var version in new[] { "A", "B", "C" })
        {
            using var f = new Fixture(); await f.Init(); await WriteMarker(f, "switch-endpoint", 2, PreviousExistence.Present, Auth("A"), Auth("B"));
            await File.WriteAllBytesAsync(f.Paths.AuthFile, Auth(version)); await f.Restart();
            Check(f.Manager.RecoveryBlocked == (version == "C"), "exact endpoint recovery: " + version);
        }
    }
    private static async Task LegacyAsync()
    { using var f = new Fixture(); await WriteMarker(f, "switch-legacy", 1, PreviousExistence.Unknown, Auth("A"), Auth("B")); await f.Init(); Check(f.Manager.RecoveryBlocked && f.Manager.CanAbandonRecovery && f.Manager.CanRestorePreviousRecovery, "legacy must have explicit exits"); }
    private static async Task StaleQueryAsync()
    {
        using var f = new Fixture(); await f.Init(); f.Service.QueryBytes = Auth("query");
        f.Service.DuringQuery = a => File.WriteAllBytesAsync(a.AuthFilePath, Auth("new-login"));
        await f.Manager.RefreshAllRateLimitsAsync(forceRateLimits: true); await f.Same(Auth("new-login"), f.Library);
    }
    private static async Task ActionGuardsAsync()
    {
        using var f = new Fixture(); await f.Init(); await f.Login("B");
        var seen = await f.Manager.ReadCurrentAuthConfirmationAsync();
        await Throws(() => f.Manager.AcceptRealCredentialAsync("other@example.com", seen, F(Auth("B"))));
        await File.WriteAllBytesAsync(f.Paths.AuthFile, Auth("C"));
        await Throws(() => f.Manager.ApplyStoredCredentialAsync(Email, seen, F(Auth("B")))); await f.Same(Auth("B"), f.Library);
    }
    private static async Task RealRefreshAsync()
    { using var f = new Fixture(); await f.Init(); await File.WriteAllBytesAsync(f.Paths.AuthFile, Auth("B")); await f.Manager.SyncCurrentAuthAsync(); await f.Same(Auth("B"), f.Library); Check(f.Manager.GetCredentialState(Email) is null, "normal refresh is not conflict"); }
    private static async Task TwoSidesAsync()
    { using var f = new Fixture(); await f.Init(); await f.Login("B"); await File.WriteAllBytesAsync(f.Paths.AuthFile, Auth("C")); await f.Manager.SyncCurrentAuthAsync(); Check(f.Manager.GetCredentialState(Email)?.Decision == CredentialDecision.Conflict, "two changed sides"); await f.Same(Auth("B"), f.Library); }
    private static async Task NoBaselineAsync()
    {
        using var f = new Fixture(); await File.WriteAllBytesAsync(Path.Combine(f.Paths.AccountsDirectory, "auth_" + Email + ".json"), Auth("B"));
        await f.Init(); Check(f.Manager.GetCredentialState(Email)?.Decision == CredentialDecision.Undecidable, "no baseline"); await f.Same(Auth("B"), f.Library);
    }
    private static async Task BaselineBootstrapAsync()
    {
        using var f = new Fixture(); await f.Init(); Check(Directory.GetFiles(Path.Combine(f.Paths.DataRoot, "state")).Length == 1, "adopt builds agreed baseline");
        var match = SnapshotObservation.Observe(Auth("A"), Email); var absent = SnapshotObservation.Observe(null, Email);
        Check(CredentialDecisions.Decide(absent, match, null) == CredentialDecision.PendingNoBaseline, "stored-only cannot build baseline");
        Check(CredentialDecisions.Decide(match, match, null) == CredentialDecision.NoChange, "equal bootstrap");
    }
    private static async Task DeferredAsync()
    {
        using var f = new Fixture(); await f.Init(); await f.Login("B"); await f.Manager.DismissCredentialAsync(Email); await f.Restart();
        Check(f.Manager.GetCredentialState(Email)?.IsDeferred == true, "deferred survives restart");
        await File.WriteAllBytesAsync(f.Paths.AuthFile, Auth("C")); await f.Manager.SyncCurrentAuthAsync();
        Check(f.Manager.GetCredentialState(Email)?.IsDeferred == false, "new pair reopens");
    }
    private static async Task RestartReconcileAsync()
    {
        using var f = new Fixture(); await f.Init(); await f.Login("B"); await File.WriteAllBytesAsync(f.Paths.AuthFile, Auth("B")); await f.Restart();
        Check(f.Manager.GetCredentialState(Email) is null, "agreed state clears stale pending"); await f.Same(Auth("B"), f.Library);
    }
    private static string CreateZip(Fixture f, byte[] bytes)
    {
        var path = Path.Combine(f.Root, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create); var entry = zip.CreateEntry("accounts/auth_" + Email + ".json");
        using var stream = entry.Open(); stream.Write(bytes); return path;
    }
    private static async Task ImportGateAsync()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new SwitchHook { Action = async rollback => { if (!rollback) { entered.SetResult(); await release.Task; } } };
        using var f = new Fixture(switching: hook); await f.Init(); await f.Login("B");
        var zip = CreateZip(f, Auth("C")); var switching = f.Manager.SwitchAccountAsync(Email); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var importing = f.Manager.Transfer.ImportAsync(zip);
        try { await Task.Delay(100); Check(!importing.IsCompleted, "direct service import must wait for the whole commit"); }
        finally { release.TrySetResult(); }
        Check((await switching).Success, "switch commit completes"); await importing; await f.Same(Auth("B"), f.Paths.AuthFile); await f.Same(Auth("C"), f.Library);
        Check(f.Manager.GetCredentialState(Email)?.Decision == CredentialDecision.StoredChangedOnly, "import recomputes state");
    }
    private static async Task CasRaceAsync()
    {
        using var f = new Fixture(); var store = new AccountStore(f.Paths, new(), f.Logger); await store.LoadAsync();
        var results = await Task.WhenAll(store.UpsertRawIfAsync(Auth("B"), Email, null), store.UpsertRawIfAsync(Auth("C"), Email, null));
        Check(results.Count(r => r.Outcome == UpsertOutcome.Applied) == 1 && results.Count(r => r.Outcome == UpsertOutcome.SkippedStale) == 1, "single winning CAS");
    }
    private static async Task AbandonAsync()
    {
        using var f = new Fixture(); await WriteMarker(f, "switch-empty", 1, PreviousExistence.Unknown, null, Auth("B")); await f.Init();
        await f.Manager.AbandonRecoveryAsync(f.Manager.RecoveryTransactionId!, await f.Manager.ReadCurrentAuthConfirmationAsync());
        Check(!f.Manager.RecoveryBlocked, "abandon unlocks"); await f.Same(Auth("A"), f.Paths.AuthFile);
        Check(Directory.GetFiles(Path.Combine(f.Paths.RecoveryDirectory, "abandoned"), "completed.json", SearchOption.AllDirectories).Length == 1, "durable completed archive");
        await f.Login("B");
        Check((await f.Manager.SwitchAccountAsync(Email)).Success, "subsequent switching is available");
        await File.WriteAllTextAsync(Path.Combine(f.Paths.RecoveryDirectory, "abandon-corrupt.json"), "incomplete local progress");
        await f.Restart();
        Check(f.Manager.RecoveryBlocked, "unreadable archive progress remains locked after restart");
        await f.Manager.AbandonRecoveryAsync(f.Manager.RecoveryTransactionId!, await f.Manager.ReadCurrentAuthConfirmationAsync());
        Check(!f.Manager.RecoveryBlocked, "unreadable progress has an explicit preserve-and-archive exit");
        await f.Same(Auth("B"), f.Paths.AuthFile);
    }
    private static async Task AbandonConfirmationAsync()
    {
        using var f = new Fixture(); await WriteMarker(f, "switch-confirm", 1, PreviousExistence.Unknown, null, Auth("B")); await f.Init();
        await Throws(() => f.Manager.AbandonRecoveryAsync("wrong-transaction", new(false, null)));
        await Throws(() => f.Manager.AbandonRecoveryAsync(f.Manager.RecoveryTransactionId!, new(false, null)));
        Check(f.Manager.RecoveryBlocked, "wrong confirmation never unlocks");
    }
    private static async Task InvalidAsync()
    {
        using var f = new Fixture(); await f.Init(); await File.WriteAllTextAsync(f.Paths.AuthFile, "invalid synthetic file"); await f.Manager.SyncCurrentAuthAsync(); await f.Same(Auth("A"), f.Library);
        var other = SnapshotObservation.Observe(Auth("B", "other@example.com"), Email);
        Check(CredentialDecisions.Decide(other, SnapshotObservation.Observe(Auth("A"), Email), null) == CredentialDecision.Invalid, "other account cannot sync");
    }
    private static Task BaselineInvariantAsync()
    {
        try { _ = new SnapshotBaseline(Email, F(Auth("A")), F(Auth("B"))); }
        catch (ArgumentException) { return Task.CompletedTask; }
        throw new InvalidOperationException("unequal baseline accepted");
    }
    private static async Task TargetChangedAsync()
    {
        using var f = new Fixture(); await f.Init(); await f.Login("B"); var seen = await f.Manager.ReadCurrentAuthConfirmationAsync();
        await f.Login("C"); await Throws(() => f.Manager.ApplyStoredCredentialAsync(Email, seen, F(Auth("B")))); await f.Same(Auth("A"), f.Paths.AuthFile);
    }
    private static async Task CasIdentityAsync()
    {
        using var f = new Fixture(); var store = new AccountStore(f.Paths, new(), f.Logger); await store.LoadAsync();
        Check((await store.UpsertRawIfAsync(Auth("B"), "other@example.com", null)).Outcome == UpsertOutcome.SkippedIdentityMismatch, "identity CAS");
        Check(store.Snapshot().Count == 0, "mismatch causes no writes");
    }
    private static async Task LoginCandidateAsync()
    {
        using var f = new Fixture(); await f.Init(); var library = f.Library;
        f.Service.DuringLogin = () => File.WriteAllBytesAsync(library, Auth("C")); await f.Login("B");
        await f.Same(Auth("C"), f.Library); var candidate = f.Manager.GetCredentialCandidates(Email).Single(); Check(candidate.Fingerprint == F(Auth("B")), "candidate retained");
        await f.Restart(); candidate = f.Manager.GetCredentialCandidates(Email).Single();
        await f.Manager.SaveCredentialCandidateAsync(Email, candidate.Id, candidate.Fingerprint, F(Auth("C")));
        await f.Same(Auth("B"), f.Library); await f.Same(Auth("A"), f.Paths.AuthFile); Check(f.Manager.GetCredentialCandidates(Email).Count == 0, "candidate resolved only after save");
        Check((await f.Manager.SwitchAccountAsync(Email)).Success, "saved candidate can be applied"); await f.Same(Auth("B"), f.Paths.AuthFile);
    }
    private static async Task TempSourceAsync()
    {
        using var f = new Fixture(); var source = Auth("A"); await using var scope = await TempHomeScope.CreateAsync(f.Paths, source);
        await File.WriteAllBytesAsync(scope.AuthFilePath, Auth("B")); Check(scope.SourceFingerprint == F(source), "source version remains input bytes");
    }
    private static async Task PersistenceFaultsAsync()
    {
        foreach (var checkpoint in new[] { "credential-after-write", "credential-after-baseline", "credential-after-state" })
        {
            var hook = new PersistHook(); using var f = new Fixture(persistence: hook); await f.Init(); await f.Login("B"); hook.FailAt = checkpoint;
            var outcome = await f.Manager.SwitchAccountAsync(Email); Check(!outcome.Success, "injected disk failure is reported");
            await f.Restart(); Check(!f.Manager.RecoveryBlocked, "successful rollback is restartable: " + checkpoint);
            await f.Same(Auth("A"), f.Paths.AuthFile); await f.Same(Auth("B"), f.Library);
        }
    }
    private static async Task PreviousAbsentAsync()
    {
        foreach (var schema in new[] { 1, 2 })
        {
            using var f = new Fixture(); File.Delete(f.Paths.AuthFile);
            await WriteMarker(f, "switch-absent", schema, schema == 2 ? PreviousExistence.Absent : PreviousExistence.Unknown, null, Auth("B"));
            await f.Init(); Check(f.Manager.RecoveryBlocked == (schema == 1), "unknown is not absent");
        }
    }
    private static async Task ArchiveFaultsAsync()
    {
        foreach (var checkpoint in new[] { "abandon-after-progress", "abandon-after-backup", "abandon-after-transaction", "abandon-after-completed" })
        {
            var hook = new PersistHook(); using var f = new Fixture(persistence: hook);
            await WriteMarker(f, "switch-archive", 1, PreviousExistence.Unknown, Auth("A"), Auth("B")); await f.Init();
            hook.FailAt = checkpoint;
            await Throws(() => f.Manager.AbandonRecoveryAsync(f.Manager.RecoveryTransactionId!, new(true, F(Auth("A")))));
            await f.Restart(); Check(f.Manager.RecoveryBlocked && f.Manager.CanAbandonRecovery, "durable archive lock after " + checkpoint);
            await f.Manager.AbandonRecoveryAsync(f.Manager.RecoveryTransactionId!, await f.Manager.ReadCurrentAuthConfirmationAsync());
            Check(!f.Manager.RecoveryBlocked, "archive can finish after restart"); await f.Same(Auth("A"), f.Paths.AuthFile);
        }
    }
}
