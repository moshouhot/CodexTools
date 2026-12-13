using System.Text;
using System.Text.Json;
using System.Net;
using System.Net.Http;

using CodexAccountManager.Models;
using CodexAccountManager.Services;
using CodexAccountManager.ViewModels;

if (args.Contains("--desktop-readonly"))
{
    var index = Array.IndexOf(args, "--output");
    DesktopRestartTests.ReadOnlyProbe(index >= 0 ? args[index + 1] : "desktop-readonly.json");
    return;
}

if (args.Contains("--credentials-only"))
{
    await CredentialRegressionTests.RunAsync();
    return;
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
}

static string Base64Url(string value)
{
    return Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');
}

static string ChatGptAuth(string email, string plan)
{
    var idToken = string.Join('.',
        Base64Url("{\"alg\":\"none\"}"),
        Base64Url(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["email"] = email,
            ["https://api.openai.com/auth"] = new { chatgpt_plan_type = plan },
        })), 
        "signature");
    return JsonSerializer.Serialize(new
    {
        auth_mode = "chatgpt",
        tokens = new { id_token = idToken },
    });
}

await QuotaEstimateTests.RunAsync();
var parser = new AuthFileParser();
var authJson = ChatGptAuth(" Test@Example.com ", "plus");
var parsed = parser.ParseBytes(Encoding.UTF8.GetBytes(authJson));
Assert(parsed.IsChatGpt, "ChatGPT auth should be recognized");
Assert(parsed.NormalizedEmail == "test@example.com", "Email should be normalized for identity");
Assert(parsed.PlanType == "plus", "Plan should be read from JWT claims");

var unsupported = parser.ParseBytes(Encoding.UTF8.GetBytes("{\"auth_mode\":\"apikey\"}"));
Assert(unsupported.Kind == AuthParseKind.Unsupported, "API key auth should remain unsupported in V1");
var malformed = parser.ParseBytes(Encoding.UTF8.GetBytes("not json"));
Assert(malformed.Kind == AuthParseKind.Unrecognized, "Malformed auth should be rejected");

var response = JsonSerializer.Deserialize<RateLimitResponse>(
    "{\"rateLimits\":{\"limitId\":\"codex\",\"primary\":{\"usedPercent\":18,\"windowDurationMins\":10080,\"resetsAt\":2000000000}},\"rateLimitsByLimitId\":{\"codex\":{\"limitId\":\"codex\",\"primary\":{\"usedPercent\":18}}}}",
    JsonStore.Options)!;
Assert(response.EffectiveSnapshots.Count == 1, "Multi-limit response should prefer keyed snapshots");
Assert(response.PrimarySnapshot?.Primary?.RemainingPercent == 82, "Remaining percentage should be derived from used percentage");

var redact = SafeLogger.Redact("access_token=aaa.bbb.ccc Authorization=secret");
Assert(!redact.Contains("access_token", StringComparison.OrdinalIgnoreCase), "Logs must redact credential field names");
Assert(!redact.Contains("Authorization", StringComparison.OrdinalIgnoreCase), "Logs must redact authorization field names");

var temp = Path.Combine(Path.GetTempPath(), "codex-account-manager-smoke", Guid.NewGuid().ToString("N"));
var file = Path.Combine(temp, "nested", "value.bin");
try
{
    var original = Encoding.UTF8.GetBytes("byte-preserving\n{\"x\":1}");
    await AtomicFile.WriteAllBytesAtomicAsync(file, original);
    var readBack = await File.ReadAllBytesAsync(file);
    Assert(original.SequenceEqual(readBack), "Atomic file write should preserve bytes");

    var dataRoot = Path.Combine(temp, "data");
    var profileRoot = Path.Combine(temp, "profile");
    var testPaths = new AppPaths(dataRoot, profileRoot);
    testPaths.EnsureDirectories();
    using (var testLogger = new SafeLogger(testPaths))
    {
        var testStore = new AccountStore(testPaths, parser, testLogger);
        await testStore.LoadAsync();
        var first = Encoding.UTF8.GetBytes(authJson + "\n");
        var second = Encoding.UTF8.GetBytes(authJson.Replace("plus", "team", StringComparison.Ordinal) + "  \n");
        var firstAccount = await testStore.UpsertRawAsync(first);
        await testStore.UpsertRawAsync(second);
        Assert(testStore.Snapshot().Count == 1, "Same email should update instead of creating a duplicate account");
        Assert((await File.ReadAllBytesAsync(firstAccount.AuthFilePath)).SequenceEqual(second), "Account files should preserve original bytes");
    }

    var switchRoot = Path.Combine(temp, "switch");
    var switchPaths = new AppPaths(Path.Combine(switchRoot, "data"), Path.Combine(switchRoot, "profile"));
    switchPaths.EnsureDirectories();
    Directory.CreateDirectory(switchPaths.CodexHome);
    var currentBytes = Encoding.UTF8.GetBytes(ChatGptAuth("current@example.com", "plus"));
    var targetBytes = Encoding.UTF8.GetBytes(ChatGptAuth("target@example.com", "team"));
    await File.WriteAllBytesAsync(switchPaths.AuthFile, currentBytes);
    await AtomicFile.WriteAllBytesAtomicAsync(
        Path.Combine(switchPaths.AccountsDirectory, "auth_target@example.com.json"),
        targetBytes);
    using (var switchLogger = new SafeLogger(switchPaths))
    using (var manager = new AccountManager(switchPaths, switchLogger))
    {
        await manager.InitializeAsync();
        Assert(manager.Accounts.Count == 2, "Startup should discover current and stored accounts");
        Assert(manager.CurrentDefaultEmail == "current@example.com", "Current default should come from the real auth file");
        var outcome = await manager.SwitchAccountAsync("target@example.com");
        Assert(outcome.Success, "Safe account switch should succeed");
        var switchedBytes = await File.ReadAllBytesAsync(switchPaths.AuthFile);
        Assert(targetBytes.SequenceEqual(switchedBytes), "Switch should preserve target auth bytes");
        Assert(manager.CurrentDefaultEmail == "target@example.com", "Switch should update current default identity");
    }
}
finally
{
    AtomicFile.TryDeleteDirectory(temp);
}

if (string.Equals(Environment.GetEnvironmentVariable("CAM_RESET_CREDITS_SMOKE"), "1", StringComparison.Ordinal) &&
    File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json")))
{
    var resetPaths = new AppPaths();
    resetPaths.EnsureDirectories();
    using var resetLogger = new SafeLogger(resetPaths);
    var resetParser = new AuthFileParser();
    var resetBytes = await File.ReadAllBytesAsync(resetPaths.AuthFile);
    var resetClient = new ResetCreditsClient(resetParser, resetLogger);
    var resetCredits = await resetClient.QueryAsync(resetBytes);
    Console.WriteLine($"Reset-credit smoke passed: {(resetCredits?.AvailableCount ?? 0)} available, {resetCredits?.Credits?.Count ?? 0} credit record(s), expiry={(resetCredits?.Credits?.Any(credit => credit.ExpiresAt.HasValue) == true ? "yes" : "no")}.");
}

if (string.Equals(Environment.GetEnvironmentVariable("CAM_PROTOCOL_SMOKE"), "1", StringComparison.Ordinal) &&
    File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json")))
{
    var paths = new AppPaths();
    paths.EnsureDirectories();
    using var logger = new SafeLogger(paths);
    var cli = new CodexCliLocator(logger).Detect();
    if (cli.IsAvailable)
    {
        var authBytes = await File.ReadAllBytesAsync(paths.AuthFile);
        await using var scope = await TempHomeScope.CreateAsync(paths, authBytes);
        await using var client = await CodexAppServerClient.StartAsync(cli.Path!, scope.Directory, logger);
        var account = await client.ReadAccountAsync();
        Assert(string.Equals(account.Type, "chatgpt", StringComparison.OrdinalIgnoreCase), "app-server should report ChatGPT auth");
        Assert(!string.IsNullOrWhiteSpace(account.Email), "app-server should report the account email");
        Console.WriteLine($"Protocol smoke passed for {account.Email}.");
        if (string.Equals(Environment.GetEnvironmentVariable("CAM_RATE_SMOKE"), "1", StringComparison.Ordinal))
        {
            var rates = await client.ReadRateLimitsAsync();
            var usage = await client.ReadUsageAsync();
            Assert(rates is not null, "rate limit response should deserialize");
            Assert(usage is not null, "usage response should deserialize");
            Console.WriteLine($"Rate/usage smoke passed: {rates?.EffectiveSnapshots.Count ?? 0} window group(s), {usage?.DailyUsageBuckets?.Count ?? 0} day bucket(s).");
        }
    }
    else
    {
        Console.WriteLine("Protocol smoke skipped: codex CLI not found.");
    }
}

await CredentialRegressionTests.RunAsync();
await RegressionTests.RunAsync();
await DesktopRestartTests.RunAsync();
Console.WriteLine("Smoke tests passed.");

static class RegressionTests
{
    private static void TestAssert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
    }

    public static async Task RunAsync()
    {
        var cases = new (string Name, Func<Task> Test)[]
        {
            ("safe A→B switch and corrupt/mismatched target rejection", TestSwitchAndTargetValidationAsync),
            ("failed switch rolls back and allows a later switch", TestRollbackAsync),
            ("rollback failure enters severe recovery fail-close", TestRollbackFailureFailCloseAsync),
            ("startup auto-resolves a transaction already rolled back", TestStartupAutoResolveRollbackAsync),
            ("startup auto-resolves a transaction already committed", TestStartupAutoResolveCommitAsync),
            ("unresolved recovery blocks switching and safe restore entry resolves it", TestUnresolvedRecoveryAsync),
            ("orphan recovery backup without marker is fail-closed", TestOrphanRecoveryBackupAsync),
            ("account quota exhaustion continues with the next account", TestAccountQuotaDoesNotStopRoundAsync),
            ("request-level rate limit stops the round", TestRequestRateLimitStopsRoundAsync),
            ("ordinary and request-level cooldowns remain distinct", TestCooldownKindsAsync),
            ("fresh rate-limit cache skips repeated full query", TestFreshRateLimitCacheSkipsQueryAsync),
            ("rate limits and reset credits refresh independently", TestIndependentRateAndResetRefreshAsync),
            ("quota recovery refreshes reset expiry details in the same round", TestResetCreditsAfterQuotaRecoveryAsync),
            ("reset-count changes refresh details while ordinary usage keeps the cache", TestResetCreditsCountChangesAsync),
            ("partial reset-credit responses preserve only matching-count expiry details", TestPartialResetCreditsPreserveCacheAsync),
            ("failed reset-credit refresh keeps its previous successful timestamp", TestFailedResetCreditsRefreshKeepsCacheAsync),
            ("failed changed-count refresh clears obsolete details and remains retryable", TestFailedResetCreditsCountRefreshClearsDetailsAsync),
            ("failed refresh of fresh reset details remains eligible for background retry", TestFailedFreshResetRefreshIsRetryableAsync),
            ("reset-credit expiry schedules an automatic detail refresh before cache lifetime", TestResetCreditsExpirySchedulingAsync),
            ("same-email login overwrites; other-email login does not overwrite", TestLoginIdentityRulesAsync),
            ("rate-limit protocol classification honors retry-after", TestRateLimitClassificationAsync),
            ("logger redacts credentials, emails, and email-bearing paths", TestLoggerRedactionAsync),
            ("main account card renders 5h, week, and month windows", TestRateLimitWindowRowsAsync),
            ("main account card exposes reset count and earliest expiry", TestResetCreditsPresentationAsync),
            ("reset-credit API snake_case payload maps expiry timestamps", TestResetCreditsApiMappingAsync),
            ("consume protocol posts the selected credit once and classifies business results", TestResetCreditConsumeProtocolAsync),
            ("consume protocol keeps unknown HTTP, malformed payload, and timeout outcomes uncertain", TestResetCreditConsumeUncertaintyAsync),
            ("using reset credits updates card, tooltip, and independently reloaded disk cache 3→2→1", TestResetCreditUseUpdatesCacheAsync),
            ("reset use rejects foreign, expired, changed, and unavailable credit identities before posting", TestResetCreditUsePreflightAsync),
            ("uncertain reset retry preserves the redemption UUID and confirms only its own completion", TestResetCreditUseIdempotencyAsync),
            ("pending reset use persists invalidated cache and prevents queued duplicate submission", TestResetCreditUsePendingCacheAsync),
            ("reset query and consume bind stored account auth without changing current auth", TestResetCreditServiceAccountBindingAsync),
            ("reset popup orders earliest expiry and cancellation never invokes use", TestResetCreditsViewModelOrderingAndCancelAsync),
            ("reset popup confirms exact selected expiry, blocks repeated clicks, and refreshes after success", TestResetCreditsViewModelUseAsync),
            ("reset popup clears unusable stale details after uncertain use or failed refresh", TestResetCreditsViewModelUncertaintyAsync),
            ("automatic reset uses fresh weekly quota and strict 89/90/91 percent boundaries", TestAutomaticResetThresholdAsync),
            ("automatic reset respects lead, deadline, expiry changes and weekly natural reset", TestAutomaticResetTimeAsync),
            ("automatic reset defaults off, discovers in tray and catches up after resume", TestAutomaticResetSchedulerAsync),
            ("automatic reset unknown survives restart and manual retry retains UUID", TestAutomaticResetRestartAsync),
            ("pending operation on restart cannot be resent automatically", TestAutomaticResetPendingRestartAsync),
            ("automatic and manual races submit one credit and exit waits for completion", TestAutomaticResetConcurrencyAsync),
            ("automatic reset pauses after failed readback and resumes only after fresh recovery", TestAutomaticResetReadbackAsync),
            ("automatic reset respects query failure, throttle and corrupt journal", TestAutomaticResetFailureAsync),
            ("operation journal must be written before any consume", TestResetOperationPersistenceFailureAsync),
            ("recovery state locks and then restores account-card switching", TestRecoveryCardLockAsync),
            ("export and import transfer accounts and caches round-trip", TestAccountTransferAsync),
            ("account list keeps fixed order after switching", TestAccountOrderingStableAsync),
            ("expected rate-limit reset point acts as refresh trigger before cache lifetime", TestRateLimitResetPointSchedulingAsync),
            ("5h quota transition from >0 to 0 triggers alert and does not repeat", Test5HourQuotaDepletionAlertTrackerAsync),
            ("5h and weekly quota increases trigger recovery alert", TestQuotaIncreaseAlertAsync),
        };

        foreach (var (name, test) in cases)
        {
            await test();
            Console.WriteLine($"[PASS] {name}");
        }
        Console.WriteLine($"Regression tests passed: {cases.Length}.");
    }

    private static Task TestQuotaIncreaseAlertAsync()
    {
        // 1. RateLimitResponse.FindWeeklyWindow finds weekly window by name or duration.
        var namedWeekly = new RateLimitResponse
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitSnapshot>
            {
                ["5h"] = new() { LimitName = "5-hour limit", Primary = new RateLimitWindow { UsedPercent = 50, WindowDurationMins = 300 } },
                ["week"] = new() { LimitName = "weekly limit", Primary = new RateLimitWindow { UsedPercent = 30, WindowDurationMins = 10080 } },
            },
        };
        var foundWeekly = namedWeekly.FindWeeklyWindow();
        TestAssert(foundWeekly is not null, "FindWeeklyWindow should find the weekly window");
        TestAssert(foundWeekly!.RemainingPercent == 70, "weekly window remaining should be 70%");

        var durationWeekly = new RateLimitResponse
        {
            RateLimits = new RateLimitSnapshot
            {
                LimitName = "limit-7d",
                Primary = new RateLimitWindow { UsedPercent = 10, WindowDurationMins = 10080 },
            },
        };
        TestAssert(durationWeekly.FindWeeklyWindow() is not null, "FindWeeklyWindow should find by duration");

        // 2. RateLimitQuotaAlertTracker detects increases for 5h and weekly windows.
        var tracker = new RateLimitQuotaAlertTracker();

        // Seed account baseline: 5h = 0%, 周 = 10%.
        tracker.SeedBaseline("user@example.com", "5h", 0);
        tracker.SeedBaseline("user@example.com", "周", 10);

        // Same value -> no increase alert.
        TestAssert(tracker.CheckAndRecord("user@example.com", "5h", 0) is null, "no change should return null");

        // 5h recovery from 0% to 100% -> alertable increase!
        var increase5h = tracker.CheckAndRecord("user@example.com", "5h", 100);
        TestAssert(increase5h is not null && increase5h.IsIncreased, "0% to 100% must trigger increase alert");
        TestAssert(increase5h!.PreviousRemaining == 0 && increase5h.CurrentRemaining == 100, "change should report 0 -> 100");

        // Subsequent query at 100% -> no repeated alert.
        TestAssert(tracker.CheckAndRecord("user@example.com", "5h", 100) is null, "staying at 100% must not repeat alert");

        // Decrease from 100% to 80% -> no alert.
        TestAssert(tracker.CheckAndRecord("user@example.com", "5h", 80) is null, "usage decrease must not trigger increase alert");

        // Weekly recovery from 10% to 100% -> alertable increase!
        var increaseWeek = tracker.CheckAndRecord("user@example.com", "周", 100);
        TestAssert(increaseWeek is not null && increaseWeek.IsIncreased, "weekly 10% to 100% must trigger increase alert");
        TestAssert(increaseWeek!.PreviousRemaining == 10 && increaseWeek.CurrentRemaining == 100, "change should report 10 -> 100");

        // Cold start account without baseline -> first observation establishes baseline silently.
        TestAssert(tracker.CheckAndRecord("fresh@example.com", "5h", 100) is null, "fresh observation without prior baseline must be silent");
        TestAssert(tracker.CheckAndRecord("fresh@example.com", "5h", 50) is null, "usage drop must be silent");
        var freshIncrease = tracker.CheckAndRecord("fresh@example.com", "5h", 90);
        TestAssert(freshIncrease is not null && freshIncrease.IsIncreased, "recovery from 50% to 90% must trigger increase alert");
        TestAssert(freshIncrease!.PreviousRemaining == 50 && freshIncrease.CurrentRemaining == 90, "change should report 50 -> 90");

        return Task.CompletedTask;
    }

    private static Task Test5HourQuotaDepletionAlertTrackerAsync()
    {
        // 1. RateLimitResponse.Find5HourWindow accurately identifies the 5h window.
        var namedResponse = new RateLimitResponse
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitSnapshot>
            {
                ["week"] = new() { LimitName = "weekly", Primary = new RateLimitWindow { UsedPercent = 10, WindowDurationMins = 10080 } },
                ["5h"] = new() { LimitName = "5-hour limit", Primary = new RateLimitWindow { UsedPercent = 80, WindowDurationMins = 300 } },
            },
        };
        var foundNamed = namedResponse.Find5HourWindow();
        TestAssert(foundNamed is not null, "Find5HourWindow should find the 5h window by name");
        TestAssert(foundNamed!.RemainingPercent == 20, "5h window remaining should be 20%");

        var durationOnlyResponse = new RateLimitResponse
        {
            RateLimits = new RateLimitSnapshot
            {
                LimitName = "generic",
                Primary = new RateLimitWindow { UsedPercent = 100, WindowDurationMins = 300 },
            },
        };
        var foundDuration = durationOnlyResponse.Find5HourWindow();
        TestAssert(foundDuration is not null, "Find5HourWindow should find the 5h window by duration");
        TestAssert(foundDuration!.RemainingPercent == 0, "5h window remaining should be 0%");

        var no5hResponse = new RateLimitResponse
        {
            RateLimits = new RateLimitSnapshot
            {
                LimitName = "monthly",
                Primary = new RateLimitWindow { UsedPercent = 10, WindowDurationMins = 43200 },
            },
        };
        TestAssert(no5hResponse.Find5HourWindow() is null, "Find5HourWindow should return null when no 5h window exists");

        // 2. RateLimitQuotaAlertTracker transition detection.
        var tracker = new RateLimitQuotaAlertTracker();

        // Account A: seeded at startup with 50% remaining.
        tracker.SeedBaseline("user-a@example.com", 50);

        // Transition from 50% to 20% -> no alert (not 0).
        TestAssert(!tracker.CheckAndRecordTransition("user-a@example.com", 20), "transition to 20% should not trigger alert");

        // Transition from 20% to 0% -> ALERT!
        TestAssert(tracker.CheckAndRecordTransition("user-a@example.com", 0), "transition from >0 to 0 MUST trigger alert");

        // Subsequent queries while still at 0% -> MUST NOT repeat alert.
        TestAssert(!tracker.CheckAndRecordTransition("user-a@example.com", 0), "subsequent 0% must not repeat alert");
        TestAssert(!tracker.CheckAndRecordTransition("user-a@example.com", 0), "repeated 0% must remain suppressed");

        // Account recovers (e.g. quota reset) to 100% -> no alert, re-arms tracker.
        TestAssert(!tracker.CheckAndRecordTransition("user-a@example.com", 100), "recovery to 100% should not trigger alert");

        // Drops back to 0% -> ALERT triggers again!
        TestAssert(tracker.CheckAndRecordTransition("user-a@example.com", 0), "dropping to 0 again after recovery MUST trigger alert");
        TestAssert(!tracker.CheckAndRecordTransition("user-a@example.com", 0), "subsequent 0% suppressed again");

        // Account B: cold startup with 0% already exhausted.
        tracker.SeedBaseline("user-b@example.com", 0);
        TestAssert(!tracker.CheckAndRecordTransition("user-b@example.com", 0), "already-exhausted baseline at startup must NOT trigger alert");

        // Account C: fresh account without initial baseline (null).
        TestAssert(!tracker.CheckAndRecordTransition("user-c@example.com", 0), "first observation of 0% without prior >0 baseline must NOT trigger alert");
        TestAssert(!tracker.CheckAndRecordTransition("user-c@example.com", 0), "subsequent 0% remains suppressed");
        TestAssert(!tracker.CheckAndRecordTransition("user-c@example.com", 30), "learning 30% baseline does not alert");
        TestAssert(tracker.CheckAndRecordTransition("user-c@example.com", 0), "dropping from 30% to 0% MUST trigger alert");

        // Multi-account case-insensitivity.
        TestAssert(!tracker.CheckAndRecordTransition("USER-C@EXAMPLE.COM", 0), "case-insensitive lookup should suppress repeat alert");

        return Task.CompletedTask;
    }

    private static async Task TestAccountTransferAsync()
    {
        var (sourceRoot, sourcePaths) = CreatePaths();
        var (targetRoot, targetPaths) = CreatePaths();
        try
        {
            var parser = new AuthFileParser();
            using var logger = new SafeLogger(sourcePaths);
            var sourceStore = new AccountStore(sourcePaths, parser, logger);
            await sourceStore.LoadAsync();

            var firstBytes = Encoding.UTF8.GetBytes(ChatGptAuth("export-a@example.com", "plus"));
            var secondBytes = Encoding.UTF8.GetBytes(ChatGptAuth("export-b@example.com", "team"));
            await sourceStore.UpsertRawAsync(firstBytes);
            await sourceStore.UpsertRawAsync(secondBytes);

            var cacheKey = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("export-a@example.com"))).ToLowerInvariant();
            var cacheBytes = Encoding.UTF8.GetBytes("{\"rateLimits\":{\"probe\":true}}");
            Directory.CreateDirectory(sourcePaths.CacheDirectory);
            await File.WriteAllBytesAsync(Path.Combine(sourcePaths.CacheDirectory, $"{cacheKey}.json"), cacheBytes);

            var transfer = new AccountTransferService(sourcePaths, sourceStore, parser, logger);
            var zipPath = Path.Combine(sourceRoot, "bundle.zip");
            var export = await transfer.ExportAsync(zipPath);
            TestAssert(export.AccountCount == 2, "export should report two accounts");
            TestAssert(export.CacheCount == 1, "export should report one cache file");

            var targetLogger = new SafeLogger(targetPaths);
            try
            {
                var targetStore = new AccountStore(targetPaths, parser, targetLogger);
                await targetStore.LoadAsync();
                var targetTransfer = new AccountTransferService(targetPaths, targetStore, parser, targetLogger);

            var import = await targetTransfer.ImportAsync(zipPath);
            TestAssert(import.Added == 2 && import.Updated == 0, "fresh import should add both accounts");
            TestAssert(import.CacheCount == 1, "import should restore the cache file");
            TestAssert(targetStore.Snapshot().Count == 2, "target store should hold two accounts after import");

            var imported = targetStore.Find("export-a@example.com");
            TestAssert(imported is not null, "imported account should be findable");
            TestAssert(
                (await File.ReadAllBytesAsync(imported!.AuthFilePath)).SequenceEqual(firstBytes),
                "imported auth bytes should match the export");
            TestAssert(
                (await File.ReadAllBytesAsync(Path.Combine(targetPaths.CacheDirectory, $"{cacheKey}.json"))).SequenceEqual(cacheBytes),
                "imported cache bytes should match the export");

            var again = await targetTransfer.ImportAsync(zipPath);
            TestAssert(again.Added == 0 && again.Updated == 2, "re-import should update existing accounts");

            using (var hostileStream = new FileStream(
                Path.Combine(sourceRoot, "hostile.zip"),
                FileMode.Create,
                FileAccess.Write))
            using (var archive = new System.IO.Compression.ZipArchive(hostileStream, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("accounts/auth_../evil.json");
                await using var writer = entry.Open();
                writer.Write(firstBytes);
            }

            await TestAssertThrowsAsync<AccountTransferException>(
                () => targetTransfer.ImportAsync(Path.Combine(sourceRoot, "hostile.zip")),
                "zip entries with path traversal must be rejected");
            }
            finally
            {
                targetLogger.Dispose();
            }
        }
        finally
        {
            AtomicFile.TryDeleteDirectory(sourceRoot);
            AtomicFile.TryDeleteDirectory(targetRoot);
        }
    }

    private static async Task TestAccountOrderingStableAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            // Realistic flow: the app first imports the current auth.json
            // (A) at startup, then B and C arrive via archive import. The
            // list must follow first-seen order and never reorder on switch.
            await SeedScenarioAsync(paths, "a@example.com");
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, new FakeCodexService());
            await manager.InitializeAsync();

            var bBytes = Encoding.UTF8.GetBytes(ChatGptAuth("b@example.com", "team"));
            var cBytes = Encoding.UTF8.GetBytes(ChatGptAuth("c@example.com", "team"));
            var bundlePath = Path.Combine(root, "bundle.zip");
            var bKey = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("b@example.com"))).ToLowerInvariant();
            Directory.CreateDirectory(paths.AccountsDirectory);
            await using (var stream = new FileStream(bundlePath, FileMode.Create, FileAccess.Write))
            using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create))
            {
                AddArchiveEntry(archive, "manifest.json", Encoding.UTF8.GetBytes(
                    "{\"version\":1,\"accountCount\":2}"));
                AddArchiveEntry(archive, "accounts/auth_b@example.com.json", bBytes);
                AddArchiveEntry(archive, "accounts/auth_c@example.com.json", cBytes);
                AddArchiveEntry(archive, $"cache/{bKey}.json", Encoding.UTF8.GetBytes("{}"));
            }

            var import = await manager.Transfer.ImportAsync(bundlePath);
            TestAssert(import.Added == 2, "import should add B and C");

            var orderBefore = manager.Accounts.Select(account => account.Email).ToList();
            TestAssert(
                orderBefore.SequenceEqual(["a@example.com", "b@example.com", "c@example.com"]),
                "list should follow first-seen order A, B, C");

            var outcome = await manager.SwitchAccountAsync("c@example.com");
            TestAssert(outcome.Success, "switching to C should succeed");

            var orderAfter = manager.Accounts.Select(account => account.Email).ToList();
            TestAssert(
                orderAfter.SequenceEqual(["a@example.com", "b@example.com", "c@example.com"]),
                "switching to C must not reorder the list");
            TestAssert(manager.CurrentDefaultEmail == "c@example.com", "current default should be C after switching");

            var ordered = AccountOrdering.OrderFixed(manager.Accounts).ToList();
            TestAssert(
                ordered[0].NormalizedEmail != "c@example.com",
                "fixed ordering must not put the current account first");
        }
        finally
        {
            AtomicFile.TryDeleteDirectory(root);
        }
    }

    private static void AddArchiveEntry(
        System.IO.Compression.ZipArchive archive,
        string entryName,
        byte[] bytes)
    {
        var entry = archive.CreateEntry(entryName, System.IO.Compression.CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static async Task TestRateLimitResetPointSchedulingAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var updated = now - TimeSpan.FromMinutes(1);
        var upcomingReset = now + TimeSpan.FromMinutes(3);
        var distantReset = now + TimeSpan.FromMinutes(25);
        var pastReset = updated - TimeSpan.FromMinutes(2);

        // 1. HasFreshRateLimits should honor upcoming reset points.
        var cache = new AccountCache
        {
            RateLimitsUpdatedUtc = updated,
            ResetCreditsUpdatedUtc = updated,
            RateLimits = new RateLimitResponse
            {
                RateLimits = new RateLimitSnapshot
                {
                    Primary = new RateLimitWindow
                    {
                        UsedPercent = 80,
                        ResetsAt = upcomingReset.ToUnixTimeSeconds(),
                    },
                },
            },
        };

        TestAssert(
            cache.HasFreshRateLimits(AccountManager.RateLimitCacheLifetime, now),
            "cache should be fresh before the expected reset point arrives");

        TestAssert(
            !cache.HasFreshRateLimits(AccountManager.RateLimitCacheLifetime, upcomingReset + AccountManager.RateLimitResetBuffer + TimeSpan.FromSeconds(1)),
            "cache should expire once the expected reset point plus buffer is reached");

        // Stale/historical ResetsAt (<= lastUpdatedUtc) should not invalidate fresh cache.
        var staleResetCache = new AccountCache
        {
            RateLimitsUpdatedUtc = updated,
            RateLimits = new RateLimitResponse
            {
                RateLimits = new RateLimitSnapshot
                {
                    Primary = new RateLimitWindow
                    {
                        UsedPercent = 0,
                        ResetsAt = pastReset.ToUnixTimeSeconds(),
                    },
                },
            },
        };
        TestAssert(
            staleResetCache.HasFreshRateLimits(AccountManager.RateLimitCacheLifetime, now),
            "historical reset timestamp must not expire a fresh cache");

        // 2. AccountManager.GetRateLimitsDueUtc selects the earlier of 15-min lifetime or reset point.
        var dueUpcoming = AccountManager.GetRateLimitsDueUtc(cache.RateLimits!, updated);
        var expectedDue = DateTimeOffset.FromUnixTimeSeconds(upcomingReset.ToUnixTimeSeconds()) + AccountManager.RateLimitResetBuffer;
        TestAssert(
            Math.Abs((dueUpcoming - expectedDue).TotalSeconds) < 1,
            "scheduling should choose upcoming reset point plus buffer when earlier than 15-minute cache");

        var distantCache = new AccountCache
        {
            RateLimitsUpdatedUtc = updated,
            RateLimits = new RateLimitResponse
            {
                RateLimits = new RateLimitSnapshot
                {
                    Primary = new RateLimitWindow
                    {
                        UsedPercent = 50,
                        ResetsAt = distantReset.ToUnixTimeSeconds(),
                    },
                },
            },
        };
        var dueDistant = AccountManager.GetRateLimitsDueUtc(distantCache.RateLimits!, updated);
        TestAssert(
            dueDistant == updated + AccountManager.RateLimitCacheLifetime,
            "scheduling should fall back to 15-minute cache when reset point is further in the future");

        // 3. Card view model countdown aligns to the upcoming reset point.
        var cardAccount = new AccountRecord("sched@example.com", "sched.auth")
        {
            Cache = cache,
        };
        var card = new AccountCardViewModel(cardAccount);
        TestAssert(
            card.LastUpdatedText.StartsWith("额度更新于01:", StringComparison.Ordinal),
            "card last updated should show elapsed time MM:SS");
        TestAssert(
            card.LastUpdatedText.Contains("距下次更新02:", StringComparison.Ordinal) ||
            card.LastUpdatedText.Contains("距下次更新03:", StringComparison.Ordinal),
            "card next refresh countdown should align to the 3-minute reset point, not 14-minute cache");

        // 4. Manager.GetNextRateLimitRefreshUtc reflects the reset point across accounts.
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "sched@example.com");
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, new FakeCodexService());
            await manager.InitializeAsync();
            manager.Accounts.Single().Cache = cache;

            var managerNext = manager.GetNextRateLimitRefreshUtc();
            TestAssert(managerNext.HasValue, "manager should calculate a refresh due timestamp");
            TestAssert(
                Math.Abs((managerNext!.Value - expectedDue).TotalSeconds) < 1,
                "manager should schedule next refresh at the earliest pending reset point plus buffer");
        }
        finally
        {
            AtomicFile.TryDeleteDirectory(root);
        }
    }

    private static async Task TestSwitchAndTargetValidationAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("b@example.com", "team"));
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, new FakeCodexService());
            await manager.InitializeAsync();

            var switched = await manager.SwitchAccountAsync("b@example.com");
            TestAssert(switched.Success, "A→B should succeed");
            TestAssert(new AuthFileParser().ParseFile(paths.AuthFile).NormalizedEmail == "b@example.com", "real auth should be B");

            var aAccount = manager.Accounts.Single(account => account.NormalizedEmail == "a@example.com");
            await File.WriteAllBytesAsync(aAccount.AuthFilePath, Encoding.UTF8.GetBytes(ChatGptAuth("other@example.com", "plus")));
            await TestAssertThrowsAsync<AuthDataException>(
                () => manager.SwitchAccountAsync("a@example.com"),
                "email mismatch must reject switching");
            await File.WriteAllTextAsync(aAccount.AuthFilePath, "{broken");
            await TestAssertThrowsAsync<AuthDataException>(
                () => manager.SwitchAccountAsync("a@example.com"),
                "damaged target must reject switching");
            TestAssert(new AuthFileParser().ParseFile(paths.AuthFile).NormalizedEmail == "b@example.com", "rejected target must not change real auth");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestRollbackAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("b@example.com", "team"));
            var hooks = new FaultSwitchHooks { ThrowAfterPrimaryOnce = true };
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, new FakeCodexService(), hooks);
            await manager.InitializeAsync();
            var result = await manager.SwitchAccountAsync("b@example.com");
            TestAssert(!result.Success && result.RollbackSucceeded, "failed replacement should report rollback success");
            TestAssert(new AuthFileParser().ParseFile(paths.AuthFile).NormalizedEmail == "a@example.com", "rollback should restore A");
            TestAssert(!manager.RecoveryBlocked, "successful rollback should clear recovery state");
            var second = await manager.SwitchAccountAsync("b@example.com");
            TestAssert(second.Success, "later switch should be allowed after cleanup");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestRollbackFailureFailCloseAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("b@example.com", "team"));
            var hooks = new FaultSwitchHooks { ThrowAfterPrimaryOnce = true, ThrowAfterRollback = true };
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, new FakeCodexService(), hooks);
            await manager.InitializeAsync();
            await TestAssertThrowsAsync<CriticalRecoveryException>(
                () => manager.SwitchAccountAsync("b@example.com"),
                "rollback failure must be severe");
            TestAssert(manager.RecoveryBlocked && manager.RecoveryNotice!.IsSevere, "severe recovery must block the service");
            await TestAssertThrowsAsync<RecoveryBlockedException>(
                () => manager.SwitchAccountAsync("b@example.com"),
                "new switch must be rejected at the service layer");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestStartupAutoResolveRollbackAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            var previous = Encoding.UTF8.GetBytes(ChatGptAuth("a@example.com", "plus"));
            await SeedScenarioAsync(paths, "a@example.com", ("b@example.com", "team"));
            await WriteRecoveryMarkerAsync(paths, previous, "a@example.com", "b@example.com");
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, new FakeCodexService());
            await manager.InitializeAsync();
            TestAssert(!manager.RecoveryBlocked, "current previous account plus valid backup is safe to auto-resolve");
            TestAssert(!Directory.EnumerateFiles(paths.RecoveryDirectory, "switch-*.json").Any(), "resolved marker should be cleaned");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestStartupAutoResolveCommitAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            var previous = Encoding.UTF8.GetBytes(ChatGptAuth("a@example.com", "plus"));
            await SeedScenarioAsync(paths, "b@example.com", ("b@example.com", "team"));
            // A committed v2 transaction proves the exact target snapshot, not merely its email.
            await File.WriteAllBytesAsync(paths.AuthFile, await File.ReadAllBytesAsync(
                Path.Combine(paths.AccountsDirectory, "auth_b@example.com.json")));
            await WriteRecoveryMarkerAsync(paths, previous, "a@example.com", "b@example.com");
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, new FakeCodexService());
            await manager.InitializeAsync();
            TestAssert(!manager.RecoveryBlocked, "exact current target snapshot is safe to auto-resolve");
            TestAssert(!Directory.EnumerateFiles(paths.RecoveryDirectory, "switch-*.json").Any(), "committed marker should be cleaned");
            TestAssert(manager.CurrentDefaultEmail == "b@example.com", "auto-resolved commit should keep B current");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestUnresolvedRecoveryAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            var previous = Encoding.UTF8.GetBytes(ChatGptAuth("a@example.com", "plus"));
            var unknown = Encoding.UTF8.GetBytes(ChatGptAuth("c@example.com", "plus"));
            await SeedScenarioAsync(paths, "c@example.com", ("b@example.com", "team"));
            await WriteRecoveryMarkerAsync(paths, previous, "a@example.com", "b@example.com");
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, new FakeCodexService());
            await manager.InitializeAsync();
            TestAssert(manager.RecoveryBlocked && manager.CanRestorePreviousRecovery, "ambiguous current auth must block but expose a validated restore");
            TestAssert((await File.ReadAllBytesAsync(paths.AuthFile)).SequenceEqual(unknown), "startup must not overwrite ambiguous auth");
            await TestAssertThrowsAsync<RecoveryBlockedException>(
                () => manager.SwitchAccountAsync("b@example.com"),
                "ambiguous recovery must block switching");
            var message = await manager.RestorePreviousRecoveryAsync();
            TestAssert(message.Contains("a@example.com", StringComparison.Ordinal), "restore should report previous account");
            TestAssert(!manager.RecoveryBlocked, "validated restore should clear recovery state");
            TestAssert(new AuthFileParser().ParseFile(paths.AuthFile).NormalizedEmail == "a@example.com", "restore should write A");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestOrphanRecoveryBackupAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com");
            await AtomicFile.WriteAllBytesAtomicAsync(
                Path.Combine(paths.RecoveryDirectory, "switch-orphan.auth"),
                Encoding.UTF8.GetBytes(ChatGptAuth("a@example.com", "plus")));
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, new FakeCodexService());
            await manager.InitializeAsync();
            TestAssert(manager.RecoveryBlocked && manager.RecoveryNotice!.IsSevere, "orphan recovery backup must block switching");
            await TestAssertThrowsAsync<RecoveryBlockedException>(
                () => manager.SwitchAccountAsync("a@example.com"),
                "orphan backup must block service-layer switching");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestAccountQuotaDoesNotStopRoundAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"), ("b@example.com", "team"));
            var fake = new FakeCodexService();
            fake.Responses["a@example.com"] = RateResponse(100, "workspace_owner_credits_depleted");
            fake.Responses["b@example.com"] = RateResponse(80, null);
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.QueriedEmails.SequenceEqual(new[] { "a@example.com", "b@example.com" }), "quota exhaustion must continue to B");
            TestAssert(manager.Accounts.Single(a => a.NormalizedEmail == "a@example.com").Cache!.RateLimits!.HasAccountQuotaExhaustion, "quota state must be retained");
            var queryCount = fake.QueriedEmails.Count;
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.QueriedEmails.Count == queryCount, "fresh caches should return without starting the 60-second cooldown");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestRequestRateLimitStopsRoundAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"), ("b@example.com", "team"));
            var fake = new FakeCodexService { RetryAfter = TimeSpan.FromMinutes(7) };
            fake.RequestRateLimitedEmails.Add("a@example.com");
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.QueriedEmails.SequenceEqual(new[] { "a@example.com" }), "request-level rate limit must stop before B");
            TestAssert(manager.Settings.RateLimitBlockedUntilUtc > DateTimeOffset.UtcNow.AddMinutes(6), "server retry-after should drive global cooldown");
            var count = fake.QueriedEmails.Count;
            await TestAssertCooldownAsync(() => manager.RefreshAllRateLimitsAsync(), CooldownKind.RequestRateLimit);
            TestAssert(fake.QueriedEmails.Count == count, "cooldown click must not send another request");

            manager.Dispose();
            logger.Dispose();
            var fakeAfterRestart = new FakeCodexService();
            using var loggerAfterRestart = new SafeLogger(paths);
            using var managerAfterRestart = new AccountManager(paths, loggerAfterRestart, fakeAfterRestart);
            await managerAfterRestart.InitializeAsync();
            await TestAssertCooldownAsync(() => managerAfterRestart.RefreshAllRateLimitsAsync(), CooldownKind.RequestRateLimit);
            TestAssert(fakeAfterRestart.QueriedEmails.Count == 0, "persisted request cooldown must survive restart without querying");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestCooldownKindsAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"));
            var fake = new FakeCodexService();
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshAllRateLimitsAsync();
            var firstCount = fake.QueriedEmails.Count;
            manager.Accounts.Single().Cache!.RateLimitsUpdatedUtc = DateTimeOffset.UtcNow - AccountManager.RateLimitCacheLifetime - TimeSpan.FromSeconds(1);
            await TestAssertCooldownAsync(() => manager.RefreshAllRateLimitsAsync(), CooldownKind.FullRefresh);
            TestAssert(fake.QueriedEmails.Count == firstCount, "ordinary cooldown must not query when expired work exists");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestFreshRateLimitCacheSkipsQueryAsync()
    {
        TestAssert(AccountManager.RateLimitCacheLifetime == TimeSpan.FromMinutes(15), "rate-limit cache lifetime should be 15 minutes");
        TestAssert(AccountManager.UsageCacheLifetime == TimeSpan.FromHours(6), "usage cache lifetime should be 6 hours");
        TestAssert(AccountManager.ResetCreditsCacheLifetime == TimeSpan.FromHours(6), "reset-credit cache lifetime should be 6 hours");
        var cacheTime = DateTimeOffset.UtcNow;
        var cacheProbe = new AccountCache
        {
            RateLimits = new RateLimitResponse
            {
                RateLimitResetCredits = new RateLimitResetCreditsSummary { AvailableCount = 1 },
            },
            RateLimitsUpdatedUtc = cacheTime,
            Usage = new UsageResponse(),
            UsageUpdatedUtc = cacheTime - TimeSpan.FromHours(7),
            ResetCreditsUpdatedUtc = cacheTime - TimeSpan.FromHours(7),
        };
        TestAssert(cacheProbe.HasFreshRateLimits(AccountManager.RateLimitCacheLifetime, cacheTime), "15-minute rate cache should be fresh at its timestamp");
        TestAssert(!cacheProbe.HasFreshUsage(AccountManager.UsageCacheLifetime, cacheTime), "6-hour usage cache should expire after 7 hours");
        TestAssert(!cacheProbe.HasFreshResetCredits(AccountManager.ResetCreditsCacheLifetime, cacheTime), "6-hour reset-credit cache should expire after 7 hours");
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"), ("b@example.com", "team"));
            var fake = new FakeCodexService();
            fake.Responses["a@example.com"] = RateResponse(10, null);
            fake.Responses["b@example.com"] = RateResponse(20, null);
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshAllRateLimitsAsync();

            foreach (var account in manager.Accounts)
            {
                account.Cache!.RateLimits!.RateLimitResetCredits = new RateLimitResetCreditsSummary { AvailableCount = 0 };
            }
            fake.QueriedEmails.Clear();
            manager.Settings.LastFullRateLimitRefreshUtc = DateTimeOffset.UtcNow - AccountManager.FullRefreshCooldown - TimeSpan.FromSeconds(1);
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.QueriedEmails.Count == 0, "fresh per-account rate-limit cache should skip an automatic query");

            fake.RateQueriesIncludingResetCredits.Clear();
            await manager.RefreshAllRateLimitsAsync(forceRateLimits: true);
            TestAssert(
                fake.QueriedEmails.OrderBy(email => email).SequenceEqual(["a@example.com", "b@example.com"]),
                "manual forced refresh should query every account even when rate-limit caches are fresh");
            TestAssert(
                fake.RateQueriesIncludingResetCredits.OrderBy(email => email).SequenceEqual(["a@example.com", "b@example.com"]),
                "manual forced refresh should fetch Reset Credits even when their caches are fresh");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestIndependentRateAndResetRefreshAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"));
            var fake = new FakeCodexService();
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.RateQueriesIncludingResetCredits.SequenceEqual(["a@example.com"]), "first query should fetch rate limits and reset credits together");

            var account = manager.Accounts.Single();
            fake.QueriedEmails.Clear();
            fake.RateQueriesIncludingResetCredits.Clear();
            manager.Settings.LastFullRateLimitRefreshUtc = DateTimeOffset.UtcNow - AccountManager.FullRefreshCooldown - TimeSpan.FromSeconds(1);
            account.Cache!.RateLimitsUpdatedUtc = DateTimeOffset.UtcNow - AccountManager.RateLimitCacheLifetime - TimeSpan.FromSeconds(1);
            account.Cache.ResetCreditsUpdatedUtc = DateTimeOffset.UtcNow;
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.QueriedEmails.SequenceEqual(["a@example.com"]), "expired rate limits should query app-server");
            TestAssert(fake.RateQueriesIncludingResetCredits.Count == 0, "fresh reset credits must not be requested with a 15-minute rate refresh");

            fake.QueriedEmails.Clear();
            fake.ResetCreditsQueriedEmails.Clear();
            manager.Settings.LastFullRateLimitRefreshUtc = DateTimeOffset.UtcNow - AccountManager.FullRefreshCooldown - TimeSpan.FromSeconds(1);
            account.Cache.RateLimitsUpdatedUtc = DateTimeOffset.UtcNow;
            account.Cache.ResetCreditsUpdatedUtc = DateTimeOffset.UtcNow - AccountManager.ResetCreditsCacheLifetime - TimeSpan.FromSeconds(1);
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.QueriedEmails.Count == 0, "fresh rate limits must not be queried when only reset credits expired");
            TestAssert(fake.ResetCreditsQueriedEmails.SequenceEqual(["a@example.com"]), "expired reset credits should use the separate endpoint");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestPartialResetCreditsPreserveCacheAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            var expiry = DateTimeOffset.UtcNow.AddDays(10);
            var account = new AccountRecord("partial-reset@example.com", "partial-reset.auth")
            {
                Cache = new AccountCache
                {
                    RateLimits = new RateLimitResponse
                    {
                        RateLimitResetCredits = new RateLimitResetCreditsSummary
                        {
                            AvailableCount = 2,
                            Credits = [new RateLimitResetCredit { Id = "cached-credit", ExpiresAt = expiry }],
                        },
                    },
                },
            };
            using var logger = new SafeLogger(paths);
            var store = new CacheStore(paths, logger);
            await store.SaveResetCreditsAsync(
                account,
                new RateLimitResetCreditsSummary { AvailableCount = 2 },
                DateTimeOffset.UtcNow);

            var summary = account.Cache.RateLimits!.RateLimitResetCredits!;
            TestAssert(summary.AvailableCount == 2, "partial reset response should preserve a matching available count");
            TestAssert(summary.Credits?.Single().ExpiresAt == expiry, "matching-count partial reset response should preserve cached expiry details");

            await store.SaveResetCreditsAsync(
                account,
                new RateLimitResetCreditsSummary { AvailableCount = 1 },
                DateTimeOffset.UtcNow);
            summary = account.Cache.RateLimits.RateLimitResetCredits!;
            TestAssert(summary.AvailableCount == 1, "changed-count partial reset response should update the available count");
            TestAssert(summary.Credits is null || summary.Credits.Count == 0, "changed-count partial reset response must discard stale expiry details");
            var partialCard = new AccountCardViewModel(account);
            TestAssert(partialCard.ResetCreditsText.Contains("过期时间未提供", StringComparison.Ordinal), "partial reset response with unknown credit identity should show no expiry");
            TestAssert(!partialCard.ResetCreditsToolTip.Contains(expiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal), "partial reset tooltip must not show the old credit expiry");

            await store.SaveResetCreditsAsync(
                account,
                new RateLimitResetCreditsSummary { AvailableCount = 0 },
                DateTimeOffset.UtcNow);
            TestAssert(account.Cache.RateLimits.RateLimitResetCredits!.AvailableCount == 0, "zero reset response should update the count");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestResetCreditsAfterQuotaRecoveryAsync()
    {
        foreach (var (label, next5HourUsed, nextWeeklyUsed) in new[] { ("5h", 10, 80), ("weekly", 90, 10) })
        {
            var (root, paths) = CreatePaths();
            try
            {
                await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"));
                var firstExpiry = DateTimeOffset.UtcNow.AddDays(1);
                var nextExpiry = firstExpiry.AddDays(3);
                var lastExpiry = firstExpiry.AddDays(8);
                var fake = new FakeCodexService();
                fake.Responses["a@example.com"] = QuotaRateResponse(90, 80);
                fake.ResetCreditsResponses["a@example.com"] = ResetSummary(firstExpiry, nextExpiry, lastExpiry);
                using var logger = new SafeLogger(paths);
                using var manager = new AccountManager(paths, logger, fake);
                await manager.InitializeAsync();
                await manager.RefreshAllRateLimitsAsync();
                var account = manager.Accounts.Single();
                var card = new AccountCardViewModel(account);
                var firstExpiryText = firstExpiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                TestAssert(card.ResetCreditsToolTip.Contains(firstExpiryText, StringComparison.Ordinal), "initial tooltip should include all three reset credits");

                fake.Requests.Clear();
                fake.ResetCreditsQueriedEmails.Clear();
                fake.Responses["a@example.com"] = QuotaRateResponse(next5HourUsed, nextWeeklyUsed);
                fake.ResetCreditsResponses["a@example.com"] = ResetSummary(nextExpiry, lastExpiry);
                ExpireRateCache(manager, account);
                await manager.RefreshAllRateLimitsAsync();

                TestAssert(fake.Requests.SequenceEqual(["rate:a@example.com", "reset:a@example.com"]), $"{label} quota recovery should query reset details in the same refresh round");
                TestAssert(fake.ResetCreditsQueriedEmails.SequenceEqual(["a@example.com"]), $"{label} quota recovery should bypass the fresh reset cache");
                card.RefreshFrom(account, false);
                TestAssert(card.ResetCreditsText.Contains("重置次数 2", StringComparison.Ordinal), "using a complete reset should update the available count from three to two");
                TestAssert(card.ResetCreditsText.Contains(nextExpiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal), "nearest expiry should advance to the next remaining credit");
                TestAssert(!card.ResetCreditsText.Contains(firstExpiryText, StringComparison.Ordinal), "nearest expiry must remove the consumed first credit");
                TestAssert(!card.ResetCreditsToolTip.Contains(firstExpiryText, StringComparison.Ordinal), "tooltip must remove the consumed first credit");
                TestAssert(card.ResetCreditsToolTip.Contains(lastExpiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal), "tooltip should retain every still-available credit");

                var persisted = await new CacheStore(paths, logger).ReadAsync(account.Email);
                var persistedSummary = persisted.RateLimits!.RateLimitResetCredits!;
                TestAssert(persistedSummary.AvailableCount == 2 && persistedSummary.Credits?.Count == 2, "independent disk readback should contain exactly two remaining reset credits");
                TestAssert(persistedSummary.Credits!.All(credit => credit.ExpiresAt != firstExpiry), "independent disk readback must remove the consumed expiry");
                var reloadedCard = new AccountCardViewModel(new AccountRecord(account.Email, account.AuthFilePath) { Cache = persisted });
                TestAssert(!reloadedCard.ResetCreditsToolTip.Contains(firstExpiryText, StringComparison.Ordinal), "card recreated from disk cache must not restore the consumed expiry in its tooltip");
                TestAssert(reloadedCard.ResetCreditsToolTip.Contains(nextExpiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal), "card recreated from disk cache should retain the next available expiry");
                TestAssert(reloadedCard.ResetCreditsToolTip.Contains(lastExpiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal), "card recreated from disk cache should retain the final available expiry");

                TestAssert(account.Cache!.HasFreshRateLimits(AccountManager.RateLimitCacheLifetime, DateTimeOffset.UtcNow), "second reset scenario should begin with fresh rate data");
                TestAssert(account.Cache.HasFreshResetCredits(AccountManager.ResetCreditsCacheLifetime, DateTimeOffset.UtcNow), "second reset scenario should begin with fresh reset details");
                fake.Requests.Clear();
                fake.RateQueriesIncludingResetCredits.Clear();
                fake.ResetCreditsQueriedEmails.Clear();
                fake.Responses["a@example.com"] = QuotaRateResponse(next5HourUsed, nextWeeklyUsed, 1);
                fake.ResetCreditsResponses["a@example.com"] = ResetSummary(lastExpiry);
                await manager.RefreshAllRateLimitsAsync(forceRateLimits: true);
                TestAssert(fake.RateQueriesIncludingResetCredits.SequenceEqual(["a@example.com"]), "manual refresh should include reset details even when both caches are fresh");
                TestAssert(fake.Requests.SequenceEqual(["rate:a@example.com"]) && fake.ResetCreditsQueriedEmails.Count == 0, "successful combined manual refresh must not send a duplicate direct reset query");
                card.RefreshFrom(account, false);
                var nextExpiryText = nextExpiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                var lastExpiryText = lastExpiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                TestAssert(card.ResetCreditsText.Contains("重置次数 1", StringComparison.Ordinal) && card.ResetCreditsText.Contains(lastExpiryText, StringComparison.Ordinal), "second complete reset should advance nearest expiry to the sole remaining credit");
                TestAssert(!card.ResetCreditsText.Contains(nextExpiryText, StringComparison.Ordinal), "second complete reset must remove the newly consumed nearest expiry");
                TestAssert(card.ResetCreditsToolTip.Contains(lastExpiryText, StringComparison.Ordinal) && !card.ResetCreditsToolTip.Contains(nextExpiryText, StringComparison.Ordinal) && !card.ResetCreditsToolTip.Contains(firstExpiryText, StringComparison.Ordinal), "second complete reset tooltip should list only the final available credit");
            }
            finally { AtomicFile.TryDeleteDirectory(root); }
        }
    }

    private static async Task TestResetCreditsCountChangesAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"));
            var firstExpiry = DateTimeOffset.UtcNow.AddDays(1);
            var nextExpiry = firstExpiry.AddDays(3);
            var lastExpiry = firstExpiry.AddDays(8);
            var fake = new FakeCodexService();
            fake.Responses["a@example.com"] = QuotaRateResponse(10, 20, 3);
            fake.ResetCreditsResponses["a@example.com"] = ResetSummary(firstExpiry, nextExpiry, lastExpiry);
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshAllRateLimitsAsync();
            var account = manager.Accounts.Single();

            fake.Requests.Clear();
            fake.ResetCreditsQueriedEmails.Clear();
            fake.Responses["a@example.com"] = QuotaRateResponse(20, 30, 3);
            ExpireRateCache(manager, account);
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.Requests.SequenceEqual(["rate:a@example.com"]), "ordinary quota consumption should use the fresh reset-credit cache");
            TestAssert(fake.ResetCreditsQueriedEmails.Count == 0, "ordinary quota consumption must not add a reset-credit query");
            TestAssert(account.Cache!.RateLimits!.RateLimitResetCredits!.Credits?.Count == 3, "unchanged count-only app-server data should preserve all cached credit details");

            fake.Requests.Clear();
            fake.Responses["a@example.com"] = QuotaRateResponse(30, 40, 2);
            fake.ResetCreditsResponses["a@example.com"] = ResetSummary(nextExpiry, lastExpiry);
            ExpireRateCache(manager, account);
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.Requests.SequenceEqual(["rate:a@example.com", "reset:a@example.com"]), "changed app-server reset count should query reset details in the same refresh round");
            TestAssert(account.Cache!.RateLimits!.RateLimitResetCredits!.Credits?.Count == 2, "changed reset count should replace cached details with the returned two-credit list");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestFailedResetCreditsRefreshKeepsCacheAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"));
            var expiry = DateTimeOffset.UtcNow.AddDays(2);
            var fake = new FakeCodexService();
            fake.ResetCreditsResponses["a@example.com"] = ResetSummary(expiry);
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshAllRateLimitsAsync();
            var account = manager.Accounts.Single();
            var oldTimestamp = DateTimeOffset.UtcNow - AccountManager.ResetCreditsCacheLifetime - TimeSpan.FromSeconds(1);
            account.Cache!.ResetCreditsUpdatedUtc = oldTimestamp;
            fake.ResetCreditsResponses["a@example.com"] = null;
            manager.Settings.LastFullRateLimitRefreshUtc = DateTimeOffset.UtcNow - AccountManager.FullRefreshCooldown - TimeSpan.FromSeconds(1);
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(account.Cache.ResetCreditsUpdatedUtc == oldTimestamp, "null reset-credit response must not extend the successful cache timestamp by six hours");
            TestAssert(account.Cache.RateLimits!.RateLimitResetCredits!.Credits?.Single().ExpiresAt == expiry, "failed reset refresh should preserve the previous known credit details");
            TestAssert(!account.Cache.HasFreshResetCredits(AccountManager.ResetCreditsCacheLifetime, DateTimeOffset.UtcNow), "failed reset refresh must remain eligible for retry");
            TestAssert(account.Health == AccountHealth.QueryFailed, "failed reset refresh should use the existing query-failure retry path");

            var store = new CacheStore(paths, logger);
            await store.SaveResetCreditsAsync(account, null, DateTimeOffset.UtcNow);
            TestAssert(account.Cache.ResetCreditsUpdatedUtc == oldTimestamp, "direct null reset-credit cache save must preserve the successful timestamp");

            fake.Responses["a@example.com"] = QuotaRateResponse(70, 80);
            await manager.RefreshAllRateLimitsAsync(forceRateLimits: true);
            TestAssert(account.Cache.ResetCreditsUpdatedUtc == oldTimestamp, "null combined reset-credit response must not update the successful timestamp");
            TestAssert(account.Cache.RateLimits!.Find5HourWindow()?.UsedPercent == 70, "successful rate data should still be retained when the combined reset query fails");
            TestAssert(account.Health == AccountHealth.QueryFailed, "failed combined reset query should remain retryable");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestFailedResetCreditsCountRefreshClearsDetailsAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"));
            var firstExpiry = DateTimeOffset.UtcNow.AddDays(1);
            var nextExpiry = firstExpiry.AddDays(3);
            var lastExpiry = firstExpiry.AddDays(8);
            var fake = new FakeCodexService();
            fake.Responses["a@example.com"] = QuotaRateResponse(10, 20, 3);
            fake.ResetCreditsResponses["a@example.com"] = ResetSummary(firstExpiry, nextExpiry, lastExpiry);
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshAllRateLimitsAsync();
            var account = manager.Accounts.Single();

            fake.Responses["a@example.com"] = QuotaRateResponse(20, 30, 2);
            fake.ResetCreditsResponses["a@example.com"] = null;
            ExpireRateCache(manager, account);
            await manager.RefreshAllRateLimitsAsync();
            var summary = account.Cache!.RateLimits!.RateLimitResetCredits!;
            TestAssert(summary.AvailableCount == 2, "failed detail refresh should retain the app-server's current count");
            TestAssert(summary.Credits is null || summary.Credits.Count == 0, "changed count with failed detail refresh must clear every obsolete expiry");
            TestAssert(account.Cache.ResetCreditsUpdatedUtc is null, "changed count with unknown details must invalidate the successful reset-cache timestamp");
            TestAssert(account.Health == AccountHealth.QueryFailed, "failed detail refresh after count change must use the query-failure retry path");
            var card = new AccountCardViewModel(account);
            TestAssert(card.ResetCreditsText == "重置次数 2 · 过期时间未提供", "failed changed-count refresh must display unknown expiry instead of stale dates");
            TestAssert(!card.ResetCreditsToolTip.Contains(firstExpiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal), "failed changed-count tooltip must remove the consumed expiry");

            fake.Requests.Clear();
            fake.ResetCreditsResponses["a@example.com"] = ResetSummary(nextExpiry, lastExpiry);
            manager.Settings.LastFullRateLimitRefreshUtc = DateTimeOffset.UtcNow - AccountManager.FullRefreshCooldown - TimeSpan.FromSeconds(1);
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.Requests.SequenceEqual(["reset:a@example.com"]), "retry should fetch only missing reset details while successful rate data remains fresh");
            TestAssert(account.Cache.RateLimits.RateLimitResetCredits!.Credits?.Count == 2, "retry should restore the returned current detail list");
            TestAssert(account.Health == AccountHealth.Ready, "successful reset-detail retry should clear the query-failure state");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestFailedFreshResetRefreshIsRetryableAsync()
    {
        foreach (var forceRateLimits in new[] { false, true })
        {
            var (root, paths) = CreatePaths();
            try
            {
                await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"));
                var expiry = DateTimeOffset.UtcNow.AddDays(2);
                var fake = new FakeCodexService();
                fake.Responses["a@example.com"] = QuotaRateResponse(90, 80);
                fake.ResetCreditsResponses["a@example.com"] = ResetSummary(expiry);
                using var logger = new SafeLogger(paths);
                using var manager = new AccountManager(paths, logger, fake);
                await manager.InitializeAsync();
                await manager.RefreshAllRateLimitsAsync();
                var account = manager.Accounts.Single();
                TestAssert(account.Cache!.HasFreshResetCredits(AccountManager.ResetCreditsCacheLifetime, DateTimeOffset.UtcNow), "scenario should start with fresh reset details");

                fake.Responses["a@example.com"] = QuotaRateResponse(10, 80);
                fake.ResetCreditsResponses["a@example.com"] = null;
                if (!forceRateLimits) ExpireRateCache(manager, account);
                await manager.RefreshAllRateLimitsAsync(forceRateLimits: forceRateLimits);
                TestAssert(account.Cache.ResetCreditsUpdatedUtc is null, "failed forced or quota-recovery reset refresh must invalidate the formerly fresh cache");
                TestAssert(account.Cache.RateLimits!.Find5HourWindow()?.UsedPercent == 10, "new rate data must remain available after fresh reset details fail to refresh");
                TestAssert(account.Cache.RateLimits.RateLimitResetCredits!.Credits?.Single().ExpiresAt == expiry, "same-count failed reset refresh should retain the last known expiry details");
                TestAssert(account.Health == AccountHealth.QueryFailed, "failed fresh reset-detail refresh should record a retryable failure");
                TestAssert(manager.HasExpiredRateLimitQueryFailures(), "failed fresh reset-detail refresh should be eligible for the existing background retry path");

                fake.Requests.Clear();
                fake.ResetCreditsResponses["a@example.com"] = ResetSummary(expiry.AddDays(1));
                manager.Settings.LastFullRateLimitRefreshUtc = DateTimeOffset.UtcNow - AccountManager.FullRefreshCooldown - TimeSpan.FromSeconds(1);
                await manager.RefreshAllRateLimitsAsync();
                TestAssert(fake.Requests.SequenceEqual(["reset:a@example.com"]), "fresh-detail failure retry should fetch only reset details");
                TestAssert(account.Health == AccountHealth.Ready, "successful fresh-detail failure retry should restore ready state");
            }
            finally { AtomicFile.TryDeleteDirectory(root); }
        }
    }

    private static async Task TestResetCreditsExpirySchedulingAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var updated = now.AddMinutes(-1);
        var expiry = now.AddMinutes(2);
        var expiryDue = expiry + RateLimitTimeUtils.ResetBuffer;
        var cache = new AccountCache
        {
            RateLimitsUpdatedUtc = now,
            RateLimits = QuotaRateResponse(10, 20),
            ResetCreditsUpdatedUtc = updated,
        };
        cache.RateLimits.RateLimitResetCredits = new RateLimitResetCreditsSummary
        {
            AvailableCount = 2,
            Credits =
            [
                new RateLimitResetCredit { ExpiresAt = updated.AddMinutes(-1), Status = "available" },
                new RateLimitResetCredit { ExpiresAt = updated, Status = "available" },
                new RateLimitResetCredit { ExpiresAt = now.AddSeconds(10), Status = "used" },
                new RateLimitResetCredit { ExpiresAt = expiry, Status = "AVAILABLE" },
                new RateLimitResetCredit { ExpiresAt = expiry.AddHours(1) },
            ],
        };
        TestAssert(new AccountCache().GetResetCreditsDueUtc(AccountManager.ResetCreditsCacheLifetime) == DateTimeOffset.MinValue, "never-queried reset cache should be due immediately");
        TestAssert(cache.GetResetCreditsDueUtc(AccountManager.ResetCreditsCacheLifetime) == expiryDue, "reset scheduling should use the earliest future available expiry plus two seconds");
        TestAssert(cache.HasFreshResetCredits(AccountManager.ResetCreditsCacheLifetime, expiry), "reset details should stay fresh during the expiry buffer");
        TestAssert(!cache.HasFreshResetCredits(AccountManager.ResetCreditsCacheLifetime, expiryDue), "reset details should become due exactly when the expiry buffer ends");

        var distantCache = new AccountCache
        {
            ResetCreditsUpdatedUtc = updated,
            RateLimits = new RateLimitResponse { RateLimitResetCredits = ResetSummary(updated.AddHours(10)) },
        };
        TestAssert(distantCache.GetResetCreditsDueUtc(AccountManager.ResetCreditsCacheLifetime) == updated + AccountManager.ResetCreditsCacheLifetime, "six-hour lifetime should win when all credit expiries are more distant");
        distantCache.RateLimits.RateLimitResetCredits = ResetSummary(updated.AddMinutes(-1), updated);
        TestAssert(distantCache.HasFreshResetCredits(AccountManager.ResetCreditsCacheLifetime, now), "historical expiries at or before the successful query must not continuously invalidate its cache");
        TestAssert(distantCache.GetResetCreditsDueUtc(AccountManager.ResetCreditsCacheLifetime) == updated + AccountManager.ResetCreditsCacheLifetime, "historical expiries must preserve the ordinary cache schedule");

        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com", ("a@example.com", "plus"));
            var fake = new FakeCodexService();
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            var account = manager.Accounts.Single();
            account.Cache = cache;
            TestAssert(manager.GetNextRateLimitRefreshUtc() == expiryDue, "manager automatic refresh schedule should include upcoming reset-credit expiry");

            cache.ResetCreditsUpdatedUtc = now.AddMinutes(-2);
            cache.RateLimits.RateLimitResetCredits = ResetSummary(now.AddSeconds(-10));
            TestAssert(manager.HasExpiredRateLimitCache(), "crossed reset-credit expiry should make automatic refresh due before the six-hour lifetime");
            await manager.RefreshAllRateLimitsAsync();
            TestAssert(fake.Requests.SequenceEqual(["reset:a@example.com"]), "expired reset credit should refresh details without querying still-fresh rate limits");
            TestAssert(account.Cache.RateLimits.RateLimitResetCredits!.AvailableCount == 0, "automatic expiry refresh should accept the latest available reset count");
            TestAssert(account.Health == AccountHealth.Ready, "successful automatic expiry refresh should keep the account ready");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static void ExpireRateCache(AccountManager manager, AccountRecord account)
    {
        account.Cache!.RateLimitsUpdatedUtc = DateTimeOffset.UtcNow - AccountManager.RateLimitCacheLifetime - TimeSpan.FromSeconds(1);
        manager.Settings.LastFullRateLimitRefreshUtc = DateTimeOffset.UtcNow - AccountManager.FullRefreshCooldown - TimeSpan.FromSeconds(1);
    }

    private static async Task TestLoginIdentityRulesAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            var initial = Encoding.UTF8.GetBytes(ChatGptAuth("a@example.com", "plus"));
            var refreshed = Encoding.UTF8.GetBytes(ChatGptAuth("a@example.com", "team") + "\n");
            var other = Encoding.UTF8.GetBytes(ChatGptAuth("c@example.com", "pro"));
            await SeedScenarioAsync(paths, "a@example.com");
            var fake = new FakeCodexService { LoginBytes = refreshed };
            using var logger = new SafeLogger(paths);
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.LoginAsync("a@example.com");
            TestAssert(manager.Accounts.Count == 1, "same-email login must not duplicate");
            var a = manager.Accounts.Single(a => a.NormalizedEmail == "a@example.com");
            TestAssert((await File.ReadAllBytesAsync(a.AuthFilePath)).SequenceEqual(refreshed), "same-email login must overwrite stored bytes");
            TestAssert(new AuthFileParser().ParseFile(paths.AuthFile).NormalizedEmail == "a@example.com", "login must not change real auth");
            fake.LoginBytes = other;
            await manager.LoginAsync("a@example.com");
            TestAssert(manager.Accounts.Count == 2, "other-email login must add a new account");
            TestAssert((await File.ReadAllBytesAsync(paths.AuthFile)).SequenceEqual(initial), "other-email login must not overwrite real auth");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static Task TestRateLimitClassificationAsync()
    {
        using var document = JsonDocument.Parse("{\"retryAfterSeconds\":420}");
        var info = RateLimitClassifier.Classify(-32001, "Server overloaded; retry later.", document.RootElement.Clone());
        TestAssert(info.IsRequestRateLimited, "-32001 overloaded must be request-level rate limit");
        TestAssert(info.RetryAfter == TimeSpan.FromSeconds(420), "retryAfterSeconds should be parsed");
        using var millisecondsDocument = JsonDocument.Parse("{\"retryAfterMs\":\"420000\"}");
        var millisecondsInfo = RateLimitClassifier.Classify(-32001, "Server overloaded; retry later.", millisecondsDocument.RootElement.Clone());
        TestAssert(millisecondsInfo.RetryAfter == TimeSpan.FromSeconds(420), "retryAfterMs string should be parsed as milliseconds");
        var quota = RateLimitClassifier.Classify(null, "workspace_owner_credits_depleted", null);
        TestAssert(!quota.IsRequestRateLimited, "workspace credit depletion must not be request-level throttling");
        var accountRateLimit = RateLimitClassifier.Classify(null, "rate_limit_reached", null);
        TestAssert(!accountRateLimit.IsRequestRateLimited, "rate_limit_reached snapshot state must not be treated as request throttling");
        return Task.CompletedTask;
    }

    private static Task TestRecoveryCardLockAsync()
    {
        var account = new AccountRecord("switch@example.com", "switch.auth");
        var card = new AccountCardViewModel(account);
        card.RefreshFrom(account, isCurrent: false);
        TestAssert(card.CanSwitch && card.SwitchCommand.CanExecute(null), "non-current card should switch when recovery is clear");

        card.SetRecoveryBlocked(true);
        TestAssert(!card.CanSwitch && !card.SwitchCommand.CanExecute(null), "recovery lock should hide/disable non-current card switching");

        card.SetRecoveryBlocked(false);
        TestAssert(card.CanSwitch && card.SwitchCommand.CanExecute(null), "cleared recovery should restore non-current card switching");
        return Task.CompletedTask;
    }

    private static Task TestResetCreditsApiMappingAsync()
    {
        var summary = ResetCreditsClient.ParsePayload(Encoding.UTF8.GetBytes(
            "{\"available_count\":2,\"credits\":[{\"id\":\"credit-1\",\"expires_at\":\"2026-09-01T00:00:00Z\",\"status\":\"available\"}]}"));
        var mapped = summary ?? throw new InvalidOperationException("FAIL: snake_case payload should map");
        TestAssert(mapped.AvailableCount == 2, "snake_case available_count should map");
        TestAssert(mapped.Credits?.Single().ExpiresAt == DateTimeOffset.Parse("2026-09-01T00:00:00Z"), "ISO expires_at should map to DateTimeOffset");
        return Task.CompletedTask;
    }

    private static Task TestRateLimitWindowRowsAsync()
    {
        var resetAt = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        var response = new RateLimitResponse
        {
            RateLimitsByLimitId = new Dictionary<string, RateLimitSnapshot>(StringComparer.OrdinalIgnoreCase)
            {
                ["monthly"] = new RateLimitSnapshot
                {
                    LimitId = "monthly",
                    Primary = new RateLimitWindow { UsedPercent = 20, WindowDurationMins = 43_200, ResetsAt = resetAt },
                },
                ["weekly"] = new RateLimitSnapshot
                {
                    LimitId = "weekly",
                    Primary = new RateLimitWindow { UsedPercent = 40, WindowDurationMins = 10_080, ResetsAt = resetAt },
                },
                ["five-hour"] = new RateLimitSnapshot
                {
                    LimitId = "five-hour",
                    Primary = new RateLimitWindow { UsedPercent = 60, WindowDurationMins = 300, ResetsAt = resetAt },
                },
            },
        };
        var account = new AccountRecord("windows@example.com", "windows.auth")
        {
            Cache = new AccountCache { RateLimits = response },
        };
        var card = new AccountCardViewModel(account);
        TestAssert(card.RateLimitWindows.Select(window => window.Label).SequenceEqual(["5h", "周", "月"]), "rate-limit rows should use the fixed 5h/week/month order");
        TestAssert(card.RateLimitWindows[0].RemainingPercent == 40, "5h row should expose its own remaining percentage");
        TestAssert(card.RateLimitWindows[1].RemainingPercent == 60, "week row should expose its own remaining percentage");
        TestAssert(card.RateLimitWindows[2].RemainingPercent == 80, "month row should expose its own remaining percentage");

        response.RateLimitsByLimitId!["five-hour"].RateLimitReachedType = "workspace_member_credits_depleted";
        var restrictedCard = new AccountCardViewModel(account);
        TestAssert(restrictedCard.StatusText == "账号/工作区额度受限", "snapshot-level restriction should appear once in the account status");
        TestAssert(restrictedCard.RemainingText == "最低剩余 40%", "account restriction should not replace per-window percentages");

        var onlyWeek = new AccountRecord("week@example.com", "week.auth")
        {
            Cache = new AccountCache
            {
                RateLimits = new RateLimitResponse
                {
                    RateLimits = new RateLimitSnapshot
                    {
                        Primary = new RateLimitWindow { WindowDurationMins = 10_080, ResetsAt = resetAt },
                    },
                },
            },
        };
        var onlyWeekCard = new AccountCardViewModel(onlyWeek);
        TestAssert(onlyWeekCard.RateLimitWindows.Select(window => window.Label).SequenceEqual(["周"]), "missing 5h/month data should not create empty rows");

        var unknown = new AccountRecord("unknown@example.com", "unknown.auth")
        {
            Cache = new AccountCache
            {
                RateLimits = new RateLimitResponse
                {
                    RateLimits = new RateLimitSnapshot
                    {
                        Primary = new RateLimitWindow { WindowDurationMins = 60, ResetsAt = resetAt },
                    },
                },
            },
        };
        TestAssert(!new AccountCardViewModel(unknown).HasRateData, "unrecognized windows should not be displayed as a 5h/week/month row");
        return Task.CompletedTask;
    }

    private static Task TestResetCreditsPresentationAsync()
    {
        var expiry = DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeSeconds();
        var resetAt = DateTimeOffset.Now.AddDays(2).AddHours(3).AddMinutes(4).ToUnixTimeSeconds();
        var account = new AccountRecord("reset@example.com", "reset.auth")
        {
            Cache = new AccountCache
            {
                RateLimitsUpdatedUtc = DateTimeOffset.Now.AddSeconds(-68),
                RateLimits = new RateLimitResponse
                {
                    RateLimits = new RateLimitSnapshot
                    {
                        Primary = new RateLimitWindow { ResetsAt = resetAt, WindowDurationMins = 300 },
                    },
                    RateLimitResetCredits = new RateLimitResetCreditsSummary
                    {
                        AvailableCount = 3,
                        Credits =
                        [
                            new RateLimitResetCredit { ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(expiry) },
                            new RateLimitResetCredit { ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(expiry + 86400) },
                        ],
                    },
                },
            },
        };
        var card = new AccountCardViewModel(account);
        TestAssert(card.HasResetCredits, "reset credits should be visible when returned by the server");
        TestAssert(card.LastUpdatedText.StartsWith("额度更新于01:", StringComparison.Ordinal), "last updated should omit the hour field and use MM:SS");
        TestAssert(card.LastUpdatedText.Contains("距下次更新13:", StringComparison.Ordinal), "last updated should include the remaining 15-minute cache lifetime");
        TestAssert(card.ResetText.Contains("分后重置", StringComparison.Ordinal), "main card reset countdown should include minutes");
        var expectedResetAt = DateTimeOffset.FromUnixTimeSeconds(resetAt).ToLocalTime().ToString("M'月'd'日' HH:mm");
        TestAssert(card.ResetText.Contains(expectedResetAt, StringComparison.Ordinal), "main card should show the exact reset timestamp");
        TestAssert(card.ResetCreditsText.StartsWith("重置次数 3 · 最近 ", StringComparison.Ordinal), "main card should show available reset count and nearest expiry");
        TestAssert(card.ResetCreditsToolTip.Contains("过期时间：", StringComparison.Ordinal), "main card tooltip should list reset expiry times");

        var zeroAccount = new AccountRecord("zero-reset@example.com", "zero-reset.auth")
        {
            Cache = new AccountCache
            {
                RateLimits = new RateLimitResponse
                {
                    RateLimitResetCredits = new RateLimitResetCreditsSummary
                    {
                        AvailableCount = 0,
                        Credits = [new RateLimitResetCredit { ExpiresAt = DateTimeOffset.MinValue }],
                    },
                },
            },
        };
        var zeroCard = new AccountCardViewModel(zeroAccount);
        TestAssert(zeroCard.ResetCreditsText == "重置次数 0", "zero reset credits must not show a sentinel expiry");
        TestAssert(!zeroCard.ResetCreditsText.Contains("0001-01-01", StringComparison.Ordinal), "zero reset credits must not display year-one expiry");
        TestAssert(zeroCard.ResetCreditsToolTip.Contains("没有可用重置额度", StringComparison.Ordinal), "zero reset credits tooltip should explain no usable credits");

        zeroAccount.Cache.RateLimits.RateLimitResetCredits!.Credits = [new RateLimitResetCredit { ExpiresAt = DateTimeOffset.UtcNow.AddDays(5) }];
        zeroCard.RefreshFrom(zeroAccount, false);
        TestAssert(zeroCard.ResetCreditsText == "重置次数 0", "zero reset credits must not display any cached future expiry");
        TestAssert(!zeroCard.ResetCreditsToolTip.Contains("过期时间：", StringComparison.Ordinal), "zero reset tooltip must not list cached future expiries");

        foreach (var credits in new List<RateLimitResetCredit>?[] { null, [], [new RateLimitResetCredit { ExpiresAt = DateTimeOffset.MinValue }] })
        {
            zeroAccount.Cache.RateLimits.RateLimitResetCredits = new RateLimitResetCreditsSummary { AvailableCount = 1, Credits = credits };
            zeroCard.RefreshFrom(zeroAccount, false);
            TestAssert(zeroCard.ResetCreditsText == "重置次数 1 · 过期时间未提供", "positive reset count without usable details must display unknown expiry");
            TestAssert(!zeroCard.ResetCreditsText.Contains("0001-01-01", StringComparison.Ordinal), "empty or invalid reset details must not display year-one expiry");
        }
        return Task.CompletedTask;
    }

    private static async Task TestLoggerRedactionAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            using (var logger = new SafeLogger(paths))
            {
                logger.Info("access_token=abcdefghijklmnopqrstuvwxyz.abcdefghijklmnopqrstuvwxyz.abcdefghijklmnop Authorization=secret user@example.com C:\\vault\\auth_user@example.com.json");
            }
            var log = await File.ReadAllTextAsync(paths.LogsDirectory + Path.DirectorySeparatorChar + Directory.EnumerateFiles(paths.LogsDirectory).Select(Path.GetFileName).Single());
            TestAssert(!log.Contains("access_token", StringComparison.OrdinalIgnoreCase), "access_token field must not be logged");
            TestAssert(!log.Contains("abcdefghijklmnopqrstuvwxyz.abcdefghijklmnopqrstuvwxyz.abcdefghijklmnop", StringComparison.Ordinal), "JWT-like token must not be logged");
            TestAssert(!log.Contains("authorization", StringComparison.OrdinalIgnoreCase), "Authorization must not be logged");
            TestAssert(!log.Contains("user@example.com", StringComparison.OrdinalIgnoreCase), "full email must not be logged");
            TestAssert(!log.Contains("auth_user@example.com", StringComparison.OrdinalIgnoreCase), "email-bearing path must be redacted");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestAssertCooldownAsync(Func<Task> action, CooldownKind kind)
    {
        var exception = await TestAssertThrowsAsync<CooldownException>(action, $"expected {kind} cooldown");
        TestAssert(exception.Kind == kind, $"expected cooldown kind {kind}, got {exception.Kind}");
        TestAssert(exception.Remaining > TimeSpan.Zero, "cooldown should report remaining time");
    }

    private static async Task<T> TestAssertThrowsAsync<T>(Func<Task> action, string message) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T exception)
        {
            return exception;
        }
        throw new InvalidOperationException("FAIL: " + message);
    }

    private static (string Root, AppPaths Paths) CreatePaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-account-manager-regression", Guid.NewGuid().ToString("N"));
        return (root, new AppPaths(Path.Combine(root, "data"), Path.Combine(root, "profile")));
    }

    private static async Task SeedScenarioAsync(AppPaths paths, string currentEmail, params (string Email, string Plan)[] accounts)
    {
        paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CodexHome);
        await File.WriteAllBytesAsync(paths.AuthFile, Encoding.UTF8.GetBytes(ChatGptAuth(currentEmail, "plus")));
        foreach (var (email, plan) in accounts)
        {
            await AtomicFile.WriteAllBytesAtomicAsync(
                Path.Combine(paths.AccountsDirectory, $"auth_{email}.json"),
                Encoding.UTF8.GetBytes(ChatGptAuth(email, plan)));
        }
    }

    private static async Task WriteRecoveryMarkerAsync(AppPaths paths, byte[] previousBytes, string previousEmail, string targetEmail)
    {
        var backupPath = Path.Combine(paths.RecoveryDirectory, "switch-regression.auth");
        var markerPath = Path.Combine(paths.RecoveryDirectory, "switch-regression.json");
        await AtomicFile.WriteAllBytesAtomicAsync(backupPath, previousBytes);
        var transaction = new RecoveryTransaction(
            "switch-regression",
            paths.AuthFile,
            backupPath,
            previousEmail,
            targetEmail,
            DateTimeOffset.UtcNow, 2, PreviousExistence.Present,
            AuthFileParser.ComputeFingerprint(previousBytes),
            AuthFileParser.ComputeFingerprint(await File.ReadAllBytesAsync(
                Path.Combine(paths.AccountsDirectory, $"auth_{targetEmail}.json"))));
        await JsonStore.WriteAtomicAsync(markerPath, transaction);
    }

    private static string ChatGptAuth(string email, string plan)
    {
        static string Base64Url(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = string.Join('.',
            Base64Url("{\"alg\":\"none\"}"),
            Base64Url(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["email"] = email,
                ["https://api.openai.com/auth"] = new { chatgpt_plan_type = plan },
            })),
            "signature");
        return JsonSerializer.Serialize(new { auth_mode = "chatgpt", tokens = new { id_token = token } });
    }

    private static RateLimitResponse RateResponse(int usedPercent, string? reachedType) => new()
    {
        RateLimits = new RateLimitSnapshot
        {
            LimitId = "codex",
            RateLimitReachedType = reachedType,
            Primary = new RateLimitWindow { UsedPercent = usedPercent, WindowDurationMins = 60 },
        },
    };

    private static RateLimitResponse QuotaRateResponse(int used5HourPercent, int usedWeeklyPercent, int? resetCount = null) => new()
    {
        RateLimits = new RateLimitSnapshot
        {
            LimitId = "codex",
            Primary = new RateLimitWindow { UsedPercent = used5HourPercent, WindowDurationMins = 300 },
            Secondary = new RateLimitWindow { UsedPercent = usedWeeklyPercent, WindowDurationMins = 10080 },
        },
        RateLimitResetCredits = resetCount.HasValue ? new RateLimitResetCreditsSummary { AvailableCount = resetCount.Value } : null,
    };

    private static RateLimitResetCreditsSummary ResetSummary(params DateTimeOffset[] expiries) => new()
    {
        AvailableCount = expiries.Length,
        Credits = expiries.Select((expiry, index) => new RateLimitResetCredit { Id = $"credit-{index}", Status = "available", ExpiresAt = expiry }).ToList(),
    };

    private static RateLimitResetCredit CompleteCredit(string id, DateTimeOffset? expiresAt, string? status = "available") => new()
    {
        Id = id,
        Title = "完全重置（每周 + 5 小时）",
        ResetType = "codex_rate_limits",
        Status = status,
        ExpiresAt = expiresAt,
    };

    private static RateLimitResetCreditsSummary CompleteSummary(params RateLimitResetCredit[] credits) => new()
    {
        AvailableCount = credits.Count(credit => credit.Status == "available"),
        Credits = credits.ToList(),
    };

    private static byte[] SyntheticConsumeAuth() => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        auth_mode = "chatgpt",
        email = "synthetic@example.com",
        tokens = new { access_token = "test-token", account_id = "test-account" },
    }));

    private static async Task TestResetCreditConsumeProtocolAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            paths.EnsureDirectories();
            using var logger = new SafeLogger(paths);
            foreach (var (code, expected) in new[]
            {
                ("reset", ResetCreditConsumeCode.Reset),
                ("already_redeemed", ResetCreditConsumeCode.AlreadyRedeemed),
                ("no_credit", ResetCreditConsumeCode.NoCredit),
                ("nothing_to_reset", ResetCreditConsumeCode.NothingToReset),
            })
            {
                using var handler = new SyntheticHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { code, credit = new { id = "selected-credit", reset_type = "codex_rate_limits" } })),
                }));
                using var http = new HttpClient(handler);
                var client = new ResetCreditsClient(new AuthFileParser(), logger, http);
                var requestId = Guid.NewGuid().ToString();
                var result = await client.ConsumeAsync(SyntheticConsumeAuth(), "selected-credit", requestId);
                TestAssert(result.Code == expected, $"{code} must map to its explicit business result");
                TestAssert(handler.Requests.Count == 1, "consume must send exactly one request per explicit call");
                var request = handler.Requests.Single();
                TestAssert(request.Method == "POST" && request.Uri == "https://chatgpt.com/backend-api/wham/rate-limit-reset-credits/consume", "consume must use the verified POST endpoint");
                TestAssert(request.Authorization == "Bearer test-token", "consume should use only the supplied synthetic bearer auth");
                TestAssert(request.AccountId == "test-account", "consume must bind the selected account header");
                using var body = JsonDocument.Parse(request.Body);
                TestAssert(body.RootElement.GetProperty("credit_id").GetString() == "selected-credit", "POST must submit the exact selected credit ID");
                TestAssert(body.RootElement.GetProperty("redeem_request_id").GetString() == requestId, "POST must preserve the caller's idempotency UUID");
            }
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestResetCreditConsumeUncertaintyAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            paths.EnsureDirectories();
            using var logger = new SafeLogger(paths);
            var scenarios = new (string Name, Func<HttpRequestMessage, Task<HttpResponseMessage>> Respond)[]
            {
                ("unknown 2xx code", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":\"future_code\"}") })),
                ("missing code", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })),
                ("missing credited identity", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":\"reset\"}") })),
                ("wrong credited identity", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":\"reset\",\"credit\":{\"id\":\"foreign\",\"reset_type\":\"codex_rate_limits\"}}") })),
                ("wrong credited type", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":\"already_redeemed\",\"credit\":{\"id\":\"credit-uncertain\",\"reset_type\":\"different\"}}") })),
                ("malformed payload", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") })),
                ("HTTP 500", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"code\":\"reset\"}") })),
                ("timeout", _ => Task.FromException<HttpResponseMessage>(new TaskCanceledException("synthetic timeout"))),
                ("network loss", _ => Task.FromException<HttpResponseMessage>(new HttpRequestException("synthetic network failure"))),
            };
            foreach (var (name, respond) in scenarios)
            {
                using var handler = new SyntheticHttpHandler(respond);
                using var http = new HttpClient(handler);
                var client = new ResetCreditsClient(new AuthFileParser(), logger, http);
                var result = await client.ConsumeAsync(SyntheticConsumeAuth(), "credit-uncertain", Guid.NewGuid().ToString());
                TestAssert(result.Code == ResetCreditConsumeCode.Unknown, $"{name} must stay uncertain instead of reporting success");
                TestAssert(handler.Requests.Count == 1, $"{name} must not automatically retry a potentially accepted POST");
            }
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestResetCreditUseUpdatesCacheAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com");
            using var logger = new SafeLogger(paths);
            var fake = new FakeCodexService();
            var expires = new[] { DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddDays(10), DateTimeOffset.UtcNow.AddDays(20) };
            fake.ResetCreditsResponses["a@example.com"] = CompleteSummary(expires.Select((expiry, index) => CompleteCredit($"use-{index}", expiry)).ToArray());
            fake.Responses["a@example.com"] = QuotaRateResponse(80, 90, 3);
            fake.OnConsume = (email, id, _) =>
            {
                var remaining = fake.ResetCreditsResponses[email]!.Credits!.Where(credit => credit.Id != id).ToArray();
                fake.ResetCreditsResponses[email] = CompleteSummary(remaining);
                fake.Responses[email] = QuotaRateResponse(0, 0, remaining.Length);
                return Task.FromResult(new ResetCreditConsumeResult(ResetCreditConsumeCode.Reset));
            };
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshResetCreditsAsync("a@example.com");
            var account = manager.Accounts.Single();
            var card = new AccountCardViewModel(account);
            var initial = card.ResetCreditsToolTip;
            TestAssert(initial.Contains(expires[0].ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal), "initial reset tooltip should include the first credit");
            for (var index = 0; index < 2; index++)
            {
                var outcome = await manager.UseResetCreditAsync("a@example.com", $"use-{index}", expires[index]);
                TestAssert(outcome.IsSuccess && !outcome.IsUnknown, "confirmed reset and successful readback should complete successfully");
                card.RefreshFrom(account, false);
                var summary = account.Cache!.RateLimits!.RateLimitResetCredits!;
                TestAssert(summary.AvailableCount == 2 - index && summary.Credits!.All(credit => credit.Id != $"use-{index}"), "use must update reset count and remove the selected credit");
                TestAssert(card.ResetCreditsText.Contains(expires[index + 1].ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal), "nearest expiry must advance immediately");
                TestAssert(!card.ResetCreditsToolTip.Contains(expires[index].ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal), "tooltip must remove the consumed expiry");
                TestAssert(account.Cache.RateLimits.Find5HourWindow()?.RemainingPercent == 100 && account.Cache.RateLimits.FindWeeklyWindow()?.RemainingPercent == 100, "quota readback must refresh both complete-reset windows");
                var independent = await new CacheStore(paths, logger).ReadAsync("a@example.com");
                TestAssert(independent!.RateLimits!.RateLimitResetCredits!.AvailableCount == 2 - index, "disk cache independent readback must agree with the new reset count");
                TestAssert(independent.RateLimits.RateLimitResetCredits.Credits!.All(credit => credit.Id != $"use-{index}"), "disk cache must not reintroduce the consumed expiry");
            }
            TestAssert(fake.ConsumedCredits.Select(call => call.CreditId).SequenceEqual(["use-0", "use-1"]), "only explicitly selected credits may be consumed");
            TestAssert(fake.ConsumedCredits.All(call => Guid.TryParse(call.RequestId, out _)), "each consume must carry an idempotency UUID");
            TestAssert(fake.ConsumedCredits[0].RequestId != fake.ConsumedCredits[1].RequestId, "different explicit redemptions need separate UUIDs");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestResetCreditUsePreflightAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com");
            using var logger = new SafeLogger(paths);
            var fake = new FakeCodexService();
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            var future = DateTimeOffset.UtcNow.AddDays(2);
            foreach (var (name, summary, id, expectedExpiry) in new[]
            {
                ("foreign identity", CompleteSummary(CompleteCredit("owned", future)), "foreign", future),
                ("expired credit", CompleteSummary(CompleteCredit("expired", future.AddDays(-3))), "expired", future.AddDays(-3)),
                ("changed expiry", CompleteSummary(CompleteCredit("changed", future.AddHours(1))), "changed", future),
                ("already redeemed", CompleteSummary(CompleteCredit("used", future, "redeemed")), "used", future),
                ("unknown expiry", CompleteSummary(CompleteCredit("unknown", null)), "unknown", future),
            })
            {
                fake.ResetCreditsResponses["a@example.com"] = summary;
                var outcome = await manager.UseResetCreditAsync("a@example.com", id, expectedExpiry);
                TestAssert(!outcome.IsSuccess && !outcome.IsUnknown, $"{name} must fail live verification before consumption");
                TestAssert(fake.ConsumedCredits.Count == 0, $"{name} must never reach the consume endpoint");
            }
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestResetCreditUseIdempotencyAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com");
            using var logger = new SafeLogger(paths);
            var fake = new FakeCodexService();
            var expiry = DateTimeOffset.UtcNow.AddDays(5);
            fake.ResetCreditsResponses["a@example.com"] = CompleteSummary(CompleteCredit("retry", expiry));
            fake.ConsumeResults.Enqueue(new(ResetCreditConsumeCode.Unknown));
            fake.ConsumeResults.Enqueue(new(ResetCreditConsumeCode.AlreadyRedeemed));
            fake.ConsumeResults.Enqueue(new(ResetCreditConsumeCode.AlreadyRedeemed));
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            var first = await manager.UseResetCreditAsync("a@example.com", "retry", expiry);
            TestAssert(!first.IsSuccess && first.IsUnknown, "transport ambiguity must stay unknown");
            TestAssert(fake.ConsumedCredits.Count == 1, "unknown outcome must not automatically resend");
            var retry = await manager.UseResetCreditAsync("a@example.com", "retry", expiry);
            TestAssert(retry.IsSuccess && !retry.IsUnknown, "already-redeemed can confirm the same uncertain attempt");
            TestAssert(fake.ConsumedCredits.Count == 2 && fake.ConsumedCredits[0].RequestId == fake.ConsumedCredits[1].RequestId, "explicit uncertain retry must retain the first UUID");
            var unrelated = await manager.UseResetCreditAsync("a@example.com", "retry", expiry);
            TestAssert(!unrelated.IsSuccess && !unrelated.IsUnknown, "first already-redeemed response of a fresh attempt must not claim this use succeeded");
            TestAssert(fake.ConsumedCredits.Count == 2, "a completed redemption must be blocked before another POST");
            fake.ResetCreditsResponses["a@example.com"] = CompleteSummary(CompleteCredit("already-used", expiry));
            var firstAlreadyRedeemed = await manager.UseResetCreditAsync("a@example.com", "already-used", expiry);
            TestAssert(!firstAlreadyRedeemed.IsSuccess && !firstAlreadyRedeemed.IsUnknown, "a first already-redeemed response must never claim a new successful use");
            TestAssert(fake.ConsumedCredits[2].RequestId != fake.ConsumedCredits[1].RequestId, "an independent credit must not reuse another credit's UUID");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestResetCreditUsePendingCacheAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com");
            using var logger = new SafeLogger(paths);
            var fake = new FakeCodexService();
            var expiry = DateTimeOffset.UtcNow.AddDays(3);
            fake.ResetCreditsResponses["a@example.com"] = CompleteSummary(CompleteCredit("pending", expiry));
            fake.Responses["a@example.com"] = QuotaRateResponse(90, 80, 1);
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource<ResetCreditConsumeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.OnConsume = (_, _, _) => { submitted.SetResult(); return completed.Task; };
            using var manager = new AccountManager(paths, logger, fake);
            await manager.InitializeAsync();
            await manager.RefreshAllRateLimitsAsync();
            var consuming = manager.UseResetCreditAsync("a@example.com", "pending", expiry);
            await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var independent = await new CacheStore(paths, logger).ReadAsync("a@example.com");
            TestAssert(independent.ResetCreditsUpdatedUtc is null && independent.RateLimitsUpdatedUtc is null, "before POST finishes both successful cache timestamps must already be invalidated on disk");
            TestAssert(independent.RateLimits!.RateLimitResetCredits!.Credits is null, "a restarting process must not trust the pre-consume expiry details");
            var duplicate = manager.UseResetCreditAsync("a@example.com", "pending", expiry);
            TestAssert(fake.ConsumedCredits.Count == 1, "queued duplicate must not submit while an earlier use is pending");
            fake.ResetCreditsResponses["a@example.com"] = CompleteSummary();
            fake.Responses["a@example.com"] = QuotaRateResponse(0, 0, 0);
            completed.SetResult(new(ResetCreditConsumeCode.Reset));
            TestAssert((await consuming).IsSuccess, "original pending use should finish after confirmed readback");
            TestAssert(!(await duplicate).IsSuccess && fake.ConsumedCredits.Count == 1, "queued duplicate should be refused after the original redemption completes");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestResetCreditServiceAccountBindingAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            paths.EnsureDirectories();
            Directory.CreateDirectory(paths.CodexHome);
            using var logger = new SafeLogger(paths);
            var currentAuth = Encoding.UTF8.GetBytes(ChatGptAuth("current@example.com", "plus"));
            await File.WriteAllBytesAsync(paths.AuthFile, currentAuth);
            var storedPath = Path.Combine(paths.AccountsDirectory, "auth_synthetic@example.com.json");
            await File.WriteAllBytesAsync(storedPath, SyntheticConsumeAuth());
            var selected = new AccountRecord("synthetic@example.com", storedPath);
            using var handler = new SyntheticHttpHandler(request => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.Method == HttpMethod.Post
                    ? "{\"code\":\"reset\",\"credit\":{\"id\":\"bound-credit\",\"reset_type\":\"codex_rate_limits\"}}"
                    : "{\"available_count\":1,\"credits\":[]}"),
            }));
            using var http = new HttpClient(handler);
            var parser = new AuthFileParser();
            var resetClient = new ResetCreditsClient(parser, logger, http);
            var service = new CodexService(paths, parser, new CodexCliLocator(logger), logger, resetClient);
            var query = await service.QueryResetCreditsAsync(selected);
            var result = await service.ConsumeResetCreditAsync(selected, "bound-credit", Guid.NewGuid().ToString());
            TestAssert(query.Summary?.AvailableCount == 1 && result.Code == ResetCreditConsumeCode.Reset, "the service must support a selected stored account for both query and consume");
            TestAssert(handler.Requests.Count == 2 && handler.Requests.All(request => request.Authorization == "Bearer test-token" && request.AccountId == "test-account"), "stored account query and consume must use its own bearer token and account ID");
            var afterConsume = await File.ReadAllBytesAsync(paths.AuthFile);
            TestAssert(currentAuth.SequenceEqual(afterConsume), "consuming another stored account must preserve current Codex auth bytes");
            handler.Requests.Clear();
            var mismatched = new AccountRecord("different@example.com", storedPath);
            await TestAssertThrowsAsync<AuthDataException>(() => service.QueryResetCreditsAsync(mismatched), "mismatched stored query auth must be rejected");
            await TestAssertThrowsAsync<AuthDataException>(() => service.ConsumeResetCreditAsync(mismatched, "bound-credit", Guid.NewGuid().ToString()), "mismatched stored consume auth must be rejected");
            TestAssert(handler.Requests.Count == 0, "auth identity mismatch must be rejected before any HTTP query or consume");
            var afterReject = await File.ReadAllBytesAsync(paths.AuthFile);
            TestAssert(currentAuth.SequenceEqual(afterReject), "rejected account identity mismatch must preserve current auth bytes");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestResetCreditsViewModelOrderingAndCancelAsync()
    {
        var early = DateTimeOffset.UtcNow.AddDays(1);
        var later = early.AddDays(5);
        var useCalls = 0;
        var confirmations = 0;
        using var viewModel = new ResetCreditsViewModel("test@example.com",
            _ => Task.FromResult(CompleteSummary(CompleteCredit("later", later), CompleteCredit("early", early))),
            (_, _, _) => { useCalls++; return Task.FromResult(new ResetCreditUseOutcome(true, false, "done")); },
            item => { confirmations++; TestAssert(item.CreditId == "early" && item.ExpiresAt == early, "confirmation must receive the actual earliest-expiry row"); return false; });
        await viewModel.LoadAsync();
        TestAssert(viewModel.Credits.Select(item => item.CreditId).SequenceEqual(["early", "later"]), "popup must sort available credits by ascending expiry");
        TestAssert(viewModel.Credits.First().IsPreferred && !viewModel.Credits.Last().IsPreferred, "only the earliest expiry should be marked preferred");
        TestAssert(viewModel.Credits.First().ExpiryText == early.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss") + " GMT+8", "popup expiry must show exact seconds and explicit GMT+8");
        await viewModel.UseAsync(viewModel.Credits.First());
        TestAssert(confirmations == 1 && useCalls == 0, "secondary-confirmation cancellation must never invoke consume");
    }

    private static async Task TestResetCreditsViewModelUseAsync()
    {
        var early = DateTimeOffset.UtcNow.AddDays(1);
        var later = early.AddDays(5);
        var current = CompleteSummary(CompleteCredit("later", later), CompleteCredit("early", early));
        var pending = new TaskCompletionSource<ResetCreditUseOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var useCalls = 0;
        ResetCreditItemViewModel? confirmed = null;
        using var viewModel = new ResetCreditsViewModel("test@example.com",
            _ => Task.FromResult(current),
            (id, expiry, _) =>
            {
                useCalls++;
                TestAssert(id == "early" && expiry == early, "use must receive the exact earliest-expiry row and expiry");
                return pending.Task;
            },
            item => { confirmed = item; return true; },
            () => current);
        await viewModel.LoadAsync();
        var selected = viewModel.Credits.Single(item => item.CreditId == "early");
        TestAssert(viewModel.BuildConfirmationText(selected).Contains(selected.ExpiryText, StringComparison.Ordinal) &&
                   !viewModel.BuildConfirmationText(selected).Contains(viewModel.Credits.Last().ExpiryText, StringComparison.Ordinal),
            "secondary confirmation must display only the selected credit's exact expiration");
        var running = viewModel.UseAsync(selected);
        TestAssert(viewModel.IsUsing && !viewModel.CanClose && !viewModel.UseCommand.CanExecute(selected), "in-flight use must lock window closing and consume buttons");
        await viewModel.UseAsync(selected);
        TestAssert(useCalls == 1 && confirmed == selected && confirmed.ExpiresAt == early, "duplicate click must not reconfirm or consume twice");
        current = CompleteSummary(CompleteCredit("later", later));
        pending.SetResult(new(true, false, "已完成"));
        await running;
        TestAssert(!viewModel.IsUsing && viewModel.CanClose && viewModel.AvailableCount == 1, "finished reset should unlock and update count from the refreshed summary");
        TestAssert(viewModel.Credits.Select(item => item.CreditId).SequenceEqual(["later"]), "success must remove the consumed credit from the popup");
    }

    private static async Task TestResetCreditsViewModelUncertaintyAsync()
    {
        var expiry = DateTimeOffset.UtcNow.AddDays(2);
        var failRefresh = false;
        using var viewModel = new ResetCreditsViewModel("test@example.com",
            _ => failRefresh ? Task.FromException<RateLimitResetCreditsSummary>(new HttpRequestException("synthetic")) : Task.FromResult(CompleteSummary(CompleteCredit("uncertain", expiry))),
            (_, _, _) => Task.FromResult(new ResetCreditUseOutcome(false, true, "结果未知")),
            _ => true);
        await viewModel.LoadAsync();
        await viewModel.UseAsync(viewModel.Credits.Single());
        TestAssert(viewModel.HasError && viewModel.Credits.All(item => !item.CanUse), "unknown use must clear or disable every previously usable row");
        failRefresh = true;
        await viewModel.LoadAsync();
        TestAssert(viewModel.HasError && viewModel.Credits.All(item => !item.CanUse), "failed live refresh must not restore stale usable credits");
    }

    private sealed class ResetClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void ConfigureAutoFake(FakeCodexService fake, ResetClock clock, int weeklyRemaining = 89, double minutes = 5)
    {
        fake.ResetCreditsResponses["a@example.com"] = CompleteSummary(
            CompleteCredit("late", clock.Now.AddDays(1)), CompleteCredit("earliest", clock.Now.AddMinutes(minutes)));
        fake.Responses["a@example.com"] = QuotaRateResponse(0, 100 - weeklyRemaining, 2);
        fake.OnConsume = (email, id, _) =>
        {
            var remaining = fake.ResetCreditsResponses[email]!.Credits!.Where(credit => credit.Id != id).ToArray();
            fake.ResetCreditsResponses[email] = CompleteSummary(remaining);
            fake.Responses[email] = QuotaRateResponse(0, 0, remaining.Length);
            return Task.FromResult(new ResetCreditConsumeResult(ResetCreditConsumeCode.Reset));
        };
    }

    private static async Task TestAutomaticResetThresholdAsync()
    {
        foreach (var remaining in new[] { 89, 90, 91 })
        {
            var (root, paths) = CreatePaths();
            try
            {
                await SeedScenarioAsync(paths, "a@example.com");
                using var logger = new SafeLogger(paths);
                var clock = new ResetClock(); var fake = new FakeCodexService(); ConfigureAutoFake(fake, clock, remaining);
                using var manager = new AccountManager(paths, logger, fake, resetTimeProvider: clock);
                await manager.InitializeAsync(); await manager.SetAutoResetCreditsAsync(true, 10);
                // Deliberately seed a conflicting cached weekly quota: fresh service response must decide.
                manager.Accounts.Single().Cache!.RateLimits = QuotaRateResponse(0, remaining == 89 ? 0 : 99, 2);
                var outcome = await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
                TestAssert(fake.ConsumedCredits.Count == (remaining < 90 ? 1 : 0), "only fresh weekly remaining below 90 may consume");
                if (remaining < 90)
                {
                    TestAssert(outcome?.IsSuccess == true && fake.ConsumedCredits.Single().CreditId == "earliest", "must use exactly earliest credit");
                    var disk = await new CacheStore(paths, logger).ReadAsync("a@example.com");
                    TestAssert(disk.RateLimits!.FindWeeklyWindow()!.RemainingPercent == 100 && disk.RateLimits.RateLimitResetCredits!.AvailableCount == 1,
                        "automatic use must independently persist refreshed quota and count");
                }
            }
            finally { AtomicFile.TryDeleteDirectory(root); }
        }
    }

    private static async Task TestAutomaticResetTimeAsync()
    {
        foreach (var scenario in new[] { "outside", "exact", "expired", "too late", "expiry crossed", "natural reset", "missing week", "invalid quota", "expiry changed", "earliest changed", "stopped" })
        {
            var (root, paths) = CreatePaths();
            try
            {
                await SeedScenarioAsync(paths, "a@example.com"); using var logger = new SafeLogger(paths);
                var clock = new ResetClock(); var fake = new FakeCodexService(); ConfigureAutoFake(fake, clock, 89, scenario switch { "outside" => 5.01, "expired" => -1, "too late" => .25, _ => 5 });
                if (scenario == "expiry crossed") fake.BeforeRateQuery = _ => clock.Now = clock.Now.AddMinutes(6);
                if (scenario == "natural reset") fake.Responses["a@example.com"].FindWeeklyWindow()!.ResetsAt = clock.Now.AddSeconds(-1).ToUnixTimeSeconds();
                if (scenario == "missing week") fake.Responses["a@example.com"] = RateResponse(20, null);
                if (scenario == "invalid quota") fake.Responses["a@example.com"].FindWeeklyWindow()!.UsedPercent = 150;
                if (scenario == "expiry changed") fake.BeforeRateQuery = _ => fake.ResetCreditsResponses["a@example.com"]!.Credits!.Single(credit => credit.Id == "earliest").ExpiresAt = clock.Now.AddDays(1);
                using var manager = new AccountManager(paths, logger, fake, resetTimeProvider: clock);
                await manager.InitializeAsync(); await manager.SetAutoResetCreditsAsync(true, 5);
                if (scenario is "earliest changed" or "stopped") fake.BeforeResetQuery = _ =>
                {
                    if (fake.ResetCreditsQueriedEmails.Count != 3) return;
                    if (scenario == "stopped") manager.StopAutomaticResetCredits();
                    else
                    {
                        fake.ResetCreditsResponses["a@example.com"]!.Credits!.Add(CompleteCredit("new-earliest", clock.Now.AddMinutes(4)));
                        fake.ResetCreditsResponses["a@example.com"]!.AvailableCount++;
                    }
                };
                await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
                TestAssert(fake.ConsumedCredits.Count == (scenario == "exact" ? 1 : 0), scenario + " must satisfy live time and weekly window checks");
            }
            finally { AtomicFile.TryDeleteDirectory(root); }
        }
    }

    private static async Task TestAutomaticResetSchedulerAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com"); using var logger = new SafeLogger(paths);
            var clock = new ResetClock(); var fake = new FakeCodexService(); ConfigureAutoFake(fake, clock, 89, 11);
            using var manager = new AccountManager(paths, logger, fake, resetTimeProvider: clock);
            await manager.InitializeAsync(); using var scheduler = new AutoResetCreditsScheduler(manager);
            await scheduler.RunOnceAsync();
            TestAssert(fake.Requests.Count == 0 && !manager.Settings.AutoResetCreditsEnabled, "default disabled scheduler may not query or consume");
            await manager.SetAutoResetCreditsAsync(true, 10); await scheduler.RunOnceAsync();
            TestAssert(fake.ConsumedCredits.Count == 0, "not yet in expiry window");
            clock.Now = clock.Now.AddMinutes(3); // Resume/catch-up without any main window or UI visibility.
            await scheduler.RunOnceAsync();
            TestAssert(fake.ConsumedCredits.Count == 1, "headless/tray scheduler must discover and catch up within expiry window");
            clock.Now = clock.Now.AddMinutes(1); await scheduler.RunOnceAsync();
            TestAssert(fake.ConsumedCredits.Count == 1, "one cycle may not consume a second future credit");
            await scheduler.StopAsync();
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestAutomaticResetRestartAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com"); using var logger = new SafeLogger(paths);
            var clock = new ResetClock(); var fake = new FakeCodexService(); ConfigureAutoFake(fake, clock);
            fake.OnConsume = null; fake.ConsumeResults.Enqueue(new(ResetCreditConsumeCode.Unknown));
            string requestId;
            using (var manager = new AccountManager(paths, logger, fake, resetTimeProvider: clock))
            {
                await manager.InitializeAsync(); await manager.SetAutoResetCreditsAsync(true, 10);
                var outcome = await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
                TestAssert(outcome?.IsUnknown == true && manager.AutoResetPausedAccountCount == 1, "uncertain use must pause account");
                requestId = fake.ConsumedCredits.Single().RequestId;
            }
            using var restarted = new AccountManager(paths, logger, fake, resetTimeProvider: clock);
            await restarted.InitializeAsync();
            TestAssert(restarted.AutoResetPausedAccountCount == 1, "unknown pause must survive restart");
            await restarted.TryAutoUseExpiringResetCreditAsync("a@example.com");
            TestAssert(fake.ConsumedCredits.Count == 1, "restart must not automatically resend uncertain UUID");
            fake.ConsumeResults.Enqueue(new(ResetCreditConsumeCode.AlreadyRedeemed));
            var retried = await restarted.UseResetCreditAsync("a@example.com", "earliest", clock.Now.AddMinutes(5));
            TestAssert(retried.IsSuccess && fake.ConsumedCredits.Last().RequestId == requestId, "explicit manual retry after restart must reuse persisted UUID");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestAutomaticResetPendingRestartAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com"); paths.EnsureDirectories(); using var logger = new SafeLogger(paths);
            var clock = new ResetClock(); var fake = new FakeCodexService(); ConfigureAutoFake(fake, clock);
            var requestId = Guid.NewGuid().ToString();
            await JsonStore.WriteAtomicAsync(paths.ResetCreditOperationsFile, new[] { new ResetCreditOperation
                { Email = "a@example.com", CreditId = "earliest", RequestId = requestId, ExpiresAt = clock.Now.AddMinutes(5), Status = ResetCreditOperationStatus.Pending } });
            using var manager = new AccountManager(paths, logger, fake, resetTimeProvider: clock);
            await manager.InitializeAsync(); await manager.SetAutoResetCreditsAsync(true, 10);
            await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
            TestAssert(fake.ConsumedCredits.Count == 0 && manager.AutoResetPausedAccountCount == 1, "crash pending record must remain read-only after restart");
            await manager.AcknowledgeAutoResetPauseAsync(); clock.Now = clock.Now.AddMinutes(1);
            await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
            TestAssert(fake.ConsumedCredits.Count == 0, "acknowledgment must not resend the original unknown credit");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestAutomaticResetConcurrencyAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com"); using var logger = new SafeLogger(paths);
            var clock = new ResetClock(); var fake = new FakeCodexService(); ConfigureAutoFake(fake, clock);
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completion = new TaskCompletionSource<ResetCreditConsumeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.OnConsume = (_, _, _) => { submitted.SetResult(); return completion.Task; };
            using var manager = new AccountManager(paths, logger, fake, resetTimeProvider: clock);
            await manager.InitializeAsync(); await manager.SetAutoResetCreditsAsync(true, 10);
            using var scheduler = new AutoResetCreditsScheduler(manager);
            var running = scheduler.RunOnceAsync(); await submitted.Task;
            var disk = await JsonStore.ReadAsync<List<ResetCreditOperation>>(paths.ResetCreditOperationsFile);
            TestAssert(disk is { Count: 1 } && disk.Single().Status == ResetCreditOperationStatus.Pending && disk.Single().RequestId == fake.ConsumedCredits.Single().RequestId,
                "request UUID must already be independently readable from disk before POST completes");
            var manual = manager.UseResetCreditAsync("a@example.com", "earliest", clock.Now.AddMinutes(5));
            var stopping = scheduler.StopAsync(); var waiting = manager.WaitForResetCreditOperationAsync();
            TestAssert(!stopping.IsCompleted && !waiting.IsCompleted && manager.IsUsingResetCredit, "normal exit must wait for in-flight consumption");
            fake.ResetCreditsResponses["a@example.com"] = CompleteSummary(); fake.Responses["a@example.com"] = QuotaRateResponse(0, 0, 0);
            completion.SetResult(new(ResetCreditConsumeCode.Reset));
            try { await running; } catch (OperationCanceledException) { }
            await stopping; await waiting; var duplicate = await manual;
            TestAssert(!duplicate.IsSuccess && fake.ConsumedCredits.Count == 1, "manual/automatic race and shutdown must never duplicate POST");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestAutomaticResetReadbackAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com"); using var logger = new SafeLogger(paths);
            var clock = new ResetClock(); var fake = new FakeCodexService(); ConfigureAutoFake(fake, clock);
            fake.ResetCreditsResponses["a@example.com"]!.Credits!.Add(CompleteCredit("also-near", clock.Now.AddMinutes(7)));
            fake.ResetCreditsResponses["a@example.com"]!.AvailableCount++;
            fake.OnConsume = (_, _, _) => { fake.ResetCreditsResponses["a@example.com"] = null; return Task.FromResult(new ResetCreditConsumeResult(ResetCreditConsumeCode.Reset)); };
            using var manager = new AccountManager(paths, logger, fake, resetTimeProvider: clock);
            await manager.InitializeAsync(); await manager.SetAutoResetCreditsAsync(true, 10);
            var outcome = await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
            TestAssert(outcome?.IsSuccess == true && manager.AutoResetPausedAccountCount == 1, "known use with incomplete readback must remain completed and pause further auto use");
            fake.ResetCreditsResponses["a@example.com"] = CompleteSummary(CompleteCredit("also-near", clock.Now.AddMinutes(7)));
            clock.Now = clock.Now.AddMinutes(1); await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
            TestAssert(fake.ConsumedCredits.Count == 1, "stale weekly quota must not cause automatic use of a second credit");
            fake.Responses["a@example.com"] = QuotaRateResponse(0, 0, 1); clock.Now = clock.Now.AddMinutes(1);
            await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
            TestAssert(manager.AutoResetPausedAccountCount == 0 && fake.ConsumedCredits.Count == 1, "fresh weekly recovery rearms without consuming during the recovery check");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private static async Task TestAutomaticResetFailureAsync()
    {
        foreach (var scenario in new[] { "missing credits", "query failure", "throttle", "corrupt journal" })
        {
            var (root, paths) = CreatePaths();
            try
            {
                await SeedScenarioAsync(paths, "a@example.com"); using var logger = new SafeLogger(paths);
                var clock = new ResetClock(); var fake = new FakeCodexService(); ConfigureAutoFake(fake, clock);
                if (scenario == "missing credits") fake.ResetCreditsResponses["a@example.com"] = null;
                if (scenario == "query failure") fake.BeforeRateQuery = _ => throw new HttpRequestException("synthetic");
                if (scenario == "throttle") fake.RequestRateLimitedEmails.Add("a@example.com");
                if (scenario == "corrupt journal") await File.WriteAllTextAsync(paths.ResetCreditOperationsFile, "not json");
                using var manager = new AccountManager(paths, logger, fake, resetTimeProvider: clock);
                await manager.InitializeAsync(); await manager.SetAutoResetCreditsAsync(true, 10);
                await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
                var requests = fake.Requests.Count; await manager.TryAutoUseExpiringResetCreditAsync("a@example.com");
                TestAssert(fake.ConsumedCredits.Count == 0 && fake.Requests.Count == requests, "failure must not consume or immediately hammer requests");
                if (scenario == "throttle") TestAssert(manager.Settings.RateLimitBlockedUntilUtc > clock.Now, "throttle must persist global cooldown");
                if (scenario == "corrupt journal") TestAssert((await File.ReadAllTextAsync(paths.ResetCreditOperationsFile)) == "not json", "corrupt unknown records must not be overwritten");
            }
            finally { AtomicFile.TryDeleteDirectory(root); }
        }
    }

    private static async Task TestResetOperationPersistenceFailureAsync()
    {
        var (root, paths) = CreatePaths();
        try
        {
            await SeedScenarioAsync(paths, "a@example.com"); using var logger = new SafeLogger(paths);
            var clock = new ResetClock(); var fake = new FakeCodexService(); ConfigureAutoFake(fake, clock);
            using var manager = new AccountManager(paths, logger, fake, resetTimeProvider: clock); await manager.InitializeAsync();
            Directory.CreateDirectory(paths.ResetCreditOperationsFile); // Block the operation file, leaving cache writes functional.
            try { await manager.UseResetCreditAsync("a@example.com", "earliest", clock.Now.AddMinutes(5)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            TestAssert(fake.ConsumedCredits.Count == 0, "failed operation journal persistence must prevent every actual POST");
        }
        finally { AtomicFile.TryDeleteDirectory(root); }
    }

    private sealed record CapturedHttpRequest(string Method, string Uri, string? Authorization, string? AccountId, string Body);

    private sealed class SyntheticHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<CapturedHttpRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(
                request.Method.Method,
                request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("ChatGPT-Account-Id", out var values) ? values.Single() : null,
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return await respond(request);
        }
    }

    private sealed class FakeCodexService : ICodexService
    {
        public Dictionary<string, RateLimitResponse> Responses { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, RateLimitResetCreditsSummary?> ResetCreditsResponses { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> RequestRateLimitedEmails { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> QueriedEmails { get; } = [];
        public List<string> RateQueriesIncludingResetCredits { get; } = [];
        public List<string> ResetCreditsQueriedEmails { get; } = [];
        public List<string> Requests { get; } = [];
        public List<(string Email, string CreditId, string RequestId)> ConsumedCredits { get; } = [];
        public Queue<ResetCreditConsumeResult> ConsumeResults { get; } = new();
        public Func<string, string, string, Task<ResetCreditConsumeResult>>? OnConsume { get; set; }
        public Action<string>? BeforeRateQuery { get; set; }
        public Action<string>? BeforeResetQuery { get; set; }
        public TimeSpan? RetryAfter { get; set; }
        public byte[]? LoginBytes { get; set; }

        public CodexCliInfo DetectCli(string? configuredPath = null) => new("fake-codex", "fake", null);

        public Task<CodexRateLimitQueryResult> QueryRateLimitsAsync(
            AccountRecord account,
            string codexPath,
            bool includeResetCredits = false,
            CancellationToken cancellationToken = default)
        {
            var email = account.NormalizedEmail;
            QueriedEmails.Add(email);
            Requests.Add("rate:" + email);
            BeforeRateQuery?.Invoke(email);
            if (includeResetCredits) RateQueriesIncludingResetCredits.Add(email);
            if (RequestRateLimitedEmails.Contains(email))
                throw new CodexProtocolException("Server overloaded; retry later.", -32001, true, RetryAfter);
            var response = Responses.TryGetValue(email, out var configuredResponse) ? configuredResponse : RateResponse(20, null);
            response = JsonSerializer.Deserialize<RateLimitResponse>(JsonSerializer.Serialize(response, JsonStore.Options), JsonStore.Options)!;
            if (includeResetCredits)
                response.RateLimitResetCredits = GetResetCreditsResponse(email);
            return Task.FromResult(new CodexRateLimitQueryResult(
                response,
                null,
                includeResetCredits && response.RateLimitResetCredits is not null ? DateTimeOffset.UtcNow : null));
        }

        public Task<ResetCreditsQueryResult> QueryResetCreditsAsync(AccountRecord account, CancellationToken cancellationToken = default)
        {
            ResetCreditsQueriedEmails.Add(account.NormalizedEmail);
            Requests.Add("reset:" + account.NormalizedEmail);
            BeforeResetQuery?.Invoke(account.NormalizedEmail);
            return Task.FromResult(new ResetCreditsQueryResult(GetResetCreditsResponse(account.NormalizedEmail), DateTimeOffset.UtcNow));
        }

        public Task<ResetCreditConsumeResult> ConsumeResetCreditAsync(AccountRecord account, string creditId, string redeemRequestId, CancellationToken cancellationToken = default)
        {
            ConsumedCredits.Add((account.NormalizedEmail, creditId, redeemRequestId));
            Requests.Add("consume:" + account.NormalizedEmail);
            return OnConsume is not null
                ? OnConsume(account.NormalizedEmail, creditId, redeemRequestId)
                : Task.FromResult(ConsumeResults.Count > 0 ? ConsumeResults.Dequeue() : new ResetCreditConsumeResult(ResetCreditConsumeCode.Reset));
        }

        private RateLimitResetCreditsSummary? GetResetCreditsResponse(string email)
        {
            var summary = ResetCreditsResponses.TryGetValue(email, out var configured) ? configured : new RateLimitResetCreditsSummary { AvailableCount = 0 };
            return summary is null ? null : JsonSerializer.Deserialize<RateLimitResetCreditsSummary>(JsonSerializer.Serialize(summary, JsonStore.Options), JsonStore.Options);
        }

        public Task<CodexDetailsQueryResult> QueryDetailsAsync(AccountRecord account, string codexPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CodexDetailsQueryResult(RateResponse(20, null), new UsageResponse(), null));

        public Task<LoginWorkflowResult> LoginAsync(string codexPath, string? expectedEmail, IProgress<LoginProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (LoginBytes is null) throw new InvalidOperationException("fake login result not configured");
            var parser = new AuthFileParser();
            var info = parser.ParseBytes(LoginBytes);
            return Task.FromResult(new LoginWorkflowResult(LoginBytes, info, false));
        }
    }

    private sealed class FaultSwitchHooks : IAccountSwitchHooks
    {
        public bool ThrowAfterPrimaryOnce { get; set; }
        public bool ThrowAfterRollback { get; set; }

        public Task AfterAtomicReplaceAsync(string targetEmail, bool isRollback, CancellationToken cancellationToken)
        {
            if (!isRollback && ThrowAfterPrimaryOnce)
            {
                ThrowAfterPrimaryOnce = false;
                throw new IOException("synthetic post-replace failure");
            }
            if (isRollback && ThrowAfterRollback)
                throw new IOException("synthetic rollback failure");
            return Task.CompletedTask;
        }
    }
}
