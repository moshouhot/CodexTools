using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CodexAccountManager.Services;

internal static class DesktopRestartTests
{
    private static readonly CodexDesktopInstallation App = new("OpenAI.Codex_1.0.0.0_x64__2p2nqsd0c76g0", WindowsCodexDesktopRuntime.Family,
        @"C:\fixture\Codex", @"C:\fixture\Codex\app\ChatGPT.exe", WindowsCodexDesktopRuntime.Family + "!App");
    private static readonly long Epoch = new DateTime(2026, 10, 9, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static CodexDesktopProcess ProcessRow(int pid, long ticks, bool window = false) => new(pid, ticks, App.ExecutablePath, window ? 1 : 0, window);
    private static CodexDesktopScan Scan(params CodexDesktopProcess[] rows) => new(rows, []);
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Reject(Action action, string message)
    {
        try { action(); } catch { return; }
        throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        var checks = 0;
        void Test(string name, Action action) { action(); checks++; Console.WriteLine("[PASS] desktop " + name); }
        Test("same package in another user or Windows session is outside the close scope", () =>
        {
            var current = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
            var foreign = new SecurityIdentifier("S-1-5-21-1-2-3-1002");
            Check(WindowsCodexDesktopRuntime.MatchesProcessScope(1, 1, current, current), "Own process incorrectly excluded");
            Check(!WindowsCodexDesktopRuntime.MatchesProcessScope(2, 1, current, current), "Foreign session accepted");
            Check(!WindowsCodexDesktopRuntime.MatchesProcessScope(1, 1, foreign, current), "Foreign user accepted");
            Check(!WindowsCodexDesktopRuntime.MatchesProcessScope(2, 1, foreign, current), "Foreign user/session accepted");
        });
        Test("owner-token access failure cannot become no-process or authorize close", () =>
        {
            var fake = new Runtime { Inventory = _ => new([], ["OpenProcessToken: access denied"]) };
            var result = CodexDesktopRestarter.Restart(fake, () => throw new Exception("Unknown owner must not reach confirmation"));
            Check(!result.Success && result.Message.Contains("无法核实") && fake.Closes == 0 && fake.Kills == 0 && fake.Activations == 0, "Owner failure allowed mutation");
        });
        Test("cold launch discovers installation without a running process or confirmation", () =>
        {
            var fake = new Runtime();
            var logs = new List<string>();
            var result = CodexDesktopRestarter.Restart(fake, () => throw new Exception("Cold launch must not ask to close"), logs.Add);
            Check(result.Success && fake.Activations == 1 && fake.Closes == 0 && fake.Kills == 0, "Cold launch failed");
            Check(logs.Any(x => x.Contains("phase=cold-start")) && logs.Last().Contains("phase=result"), "Cold launch result missing");
            var ids = logs.Select(x => x.Split("operation_id=")[1].Split(';')[0]).Distinct().ToArray();
            Check(ids.Length == 1, "Operation IDs inconsistent");
        });
        Test("no registered package has a specific result and no mutations", () =>
        {
            var fake = new Runtime { Installation = null };
            var logs = new List<string>();
            var result = CodexDesktopRestarter.Restart(fake, () => true, logs.Add);
            Check(!result.Success && result.Message.Contains("未安装") && fake.Activations == 0 && logs.Last().Contains("phase=result"), "No-package result invalid");
        });
        Test("discovery exception is not misreported as not installed or followed by close", () =>
        {
            var fake = new Runtime { DiscoveryError = new IOException("query failed") };
            var result = CodexDesktopRestarter.Restart(fake, () => true);
            Check(!result.Success && !result.Message.Contains("未安装") && fake.Closes == 0 && fake.Activations == 0, "Unknown discovery mutated state");
        });
        Test("denied close confirmation leaves Codex untouched", () =>
        {
            var fake = new Runtime { Running = true };
            var confirmations = 0;
            var result = CodexDesktopRestarter.Restart(fake, () => { confirmations++; return false; });
            Check(result.Cancelled && confirmations == 1 && fake.Closes == 0 && fake.Kills == 0 && fake.Activations == 0, "Cancelled close had effects");
        });
        Test("confirmed restart rescans after confirmation and verifies the new window", () =>
        {
            var fake = new Runtime { Running = true };
            var result = CodexDesktopRestarter.Restart(fake, () => { fake.OldPid = 12; return true; });
            Check(result.Success && fake.ClosedPids.SequenceEqual([12]) && fake.Activations == 1, "Stale confirmation inventory used");
        });
        Test("unknown process identity blocks close and activation", () =>
        {
            var fake = new Runtime { Inventory = _ => new([], ["access denied"]) };
            var result = CodexDesktopRestarter.Restart(fake, () => true);
            Check(!result.Success && result.Message.Contains("无法核实") && fake.Closes == 0 && fake.Activations == 0, "Unknown process ignored");
        });
        Test("already-exited child does not prevent restarting surviving main process", () =>
        {
            var fake = new Runtime { Running = true, Inventory = r => r.Activations > 0 ? Scan(ProcessRow(20, r.ActivatedTicks, true)) : r.Running ? Scan(ProcessRow(10, Epoch - 1)) : Scan() };
            var result = CodexDesktopRestarter.Restart(fake, () => true);
            Check(result.Success && fake.Closes == 1, "Surviving main process lost");
        });
        Test("force-close targets rescanned package processes and no unrelated tree", () =>
        {
            var fake = new Runtime { Running = true, GracefulExit = false };
            var result = CodexDesktopRestarter.Restart(fake, () => true);
            Check(result.Success && fake.Kills == 1 && fake.ElapsedMilliseconds >= 4000, "Force-close path invalid");
        });
        Test("remaining package process prevents activation", () =>
        {
            var fake = new Runtime { Running = true, GracefulExit = false, KillExits = false };
            var result = CodexDesktopRestarter.Restart(fake, () => true);
            Check(!result.Success && result.Message.Contains("尚未完全退出") && fake.Activations == 0, "Activated with residual process");
        });
        Test("changed PID identity before kill stops activation", () =>
        {
            var fake = new Runtime { Running = true, GracefulExit = false, KillError = new InvalidOperationException("identity changed") };
            var result = CodexDesktopRestarter.Restart(fake, () => true);
            Check(!result.Success && fake.Activations == 0, "Activation continued after identity changed");
        });
        Test("changed installation before activation is rejected", () =>
        {
            var fake = new Runtime { ChangeInstallation = true };
            var result = CodexDesktopRestarter.Restart(fake, () => true);
            Check(!result.Success && fake.Activations == 0 && result.Message.Contains("安装信息"), "Changed installation activated");
        });
        Test("Codex appearing during cold launch is left untouched", () =>
        {
            var fake = new Runtime { Inventory = r => r.Scans > 1 ? Scan(ProcessRow(11, Epoch, true)) : Scan() };
            var result = CodexDesktopRestarter.Restart(fake, () => throw new Exception("Must leave a concurrent launch alone"));
            Check(result.OutcomeUnknown && fake.Closes == 0 && fake.Activations == 0, "Concurrent launch disturbed");
        });
        Test("startup delayed thirteen seconds is accepted once its actual window appears", () =>
        {
            var fake = new Runtime { ReadyAfter = 13200 };
            var result = CodexDesktopRestarter.Restart(fake, () => true);
            Check(result.Success && fake.ElapsedMilliseconds >= 13200 && fake.Activations == 1, "Slow startup rejected");
        });
        Test("accepted activation without visible window remains unknown without retry", () =>
        {
            var fake = new Runtime { ReadyAfter = long.MaxValue };
            var result = CodexDesktopRestarter.Restart(fake, () => true);
            Check(!result.Success && result.OutcomeUnknown && fake.Activations == 1 && fake.ElapsedMilliseconds == 30000, "Timeout retried or misclassified");
        });
        Test("unrelated or residual child window cannot confirm the returned main PID", () =>
        {
            var fake = new Runtime { Inventory = r => r.Activations > 0 ? Scan(ProcessRow(21, r.ActivatedTicks, true)) : Scan() };
            Check(CodexDesktopRestarter.Restart(fake, () => true).OutcomeUnknown, "Residual child caused false success");
        });
        Test("old creation time cannot confirm a reused PID", () =>
        {
            var fake = new Runtime { Inventory = r => r.Activations > 0 ? Scan(ProcessRow(20, Epoch - 1, true)) : Scan() };
            Check(CodexDesktopRestarter.Restart(fake, () => true).OutcomeUnknown, "Old PID caused false success");
        });
        Test("explicit activation HRESULT failure is logged and not retried", () =>
        {
            var fake = new Runtime { ActivationHResult = unchecked((int)0x80070005) };
            var logs = new List<string>();
            var result = CodexDesktopRestarter.Restart(fake, () => true, logs.Add);
            Check(!result.Success && !result.OutcomeUnknown && fake.Activations == 1 && logs.Any(x => x.Contains("hresult=0x80070005")), "Activation rejection lost");
        });
        Test("exception after requesting activation remains unknown", () =>
        {
            var fake = new Runtime { ActivationError = new IOException("activation transport") };
            Check(CodexDesktopRestarter.Restart(fake, () => true).OutcomeUnknown && fake.Activations == 1, "Exception became certain failure");
        });
        Test("cancellation before discovery has no side effects", () =>
        {
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            var fake = new Runtime();
            var result = CodexDesktopRestarter.Restart(fake, () => true, cancellationToken: cancel.Token);
            Check(result.Cancelled && fake.Activations == 0 && fake.Closes == 0, "Cancelled startup changed state");
        });
        Test("cancellation after activation retains uncertainty", () =>
        {
            using var cancel = new CancellationTokenSource();
            var fake = new Runtime { AfterActivation = cancel.Cancel };
            var result = CodexDesktopRestarter.Restart(fake, () => true, cancellationToken: cancel.Token);
            Check(result.Cancelled && result.OutcomeUnknown && fake.Activations == 1, "Activation cancellation lost uncertainty");
        });
        var folder = Path.Combine(Path.GetTempPath(), "codex-desktop-restart-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        try
        {
            File.WriteAllText(Path.Combine(folder, "app", "ChatGPT.exe"), "fixture");
            void Manifest(string apps, string name = "OpenAI.Codex") => File.WriteAllText(Path.Combine(folder, "AppxManifest.xml"),
                $"<Package xmlns='urn:fixture'><Identity Name='{name}'/><Applications>{apps}</Applications></Package>");
            string Json(string family = WindowsCodexDesktopRuntime.Family, string state = "Ok", string signature = "Store") => JsonSerializer.Serialize(new
            { Name = "OpenAI.Codex", PackageFamilyName = family, App.PackageFullName, InstallLocation = folder, Status = state, SignatureKind = signature });
            Test("registered manifest selects exact executable rather than first app", () =>
            {
                Manifest("<Application Id='Wrong' Executable='other.exe'/><Application Id='Desktop' Executable='app/ChatGPT.exe'/>");
                Check(WindowsCodexDesktopRuntime.ParseInstallation(Json())!.Aumid.EndsWith("!Desktop"), "First application fallback remains");
            });
            Test("foreign family, invalid installed status and non-Store signature are rejected", () =>
            {
                Reject(() => WindowsCodexDesktopRuntime.ParseInstallation(Json("Foreign")), "Foreign family accepted");
                Reject(() => WindowsCodexDesktopRuntime.ParseInstallation(Json(state: "Servicing")), "Invalid installed status accepted");
                Reject(() => WindowsCodexDesktopRuntime.ParseInstallation(Json(signature: "Developer")), "Non-Store accepted");
            });
            Test("manifest mismatch and ambiguous executable never fall back", () =>
            {
                Manifest("<Application Id='Other' Executable='other.exe'/>"); Reject(() => WindowsCodexDesktopRuntime.ParseInstallation(Json()), "Missing executable accepted");
                Manifest("<Application Id='One' Executable='app/ChatGPT.exe'/><Application Id='Two' Executable='app/ChatGPT.exe'/>");
                Reject(() => WindowsCodexDesktopRuntime.ParseInstallation(Json()), "Ambiguous entry accepted");
                Manifest("<Application Id='App' Executable='app/ChatGPT.exe'/>", "Foreign");
                Reject(() => WindowsCodexDesktopRuntime.ParseInstallation(Json()), "Foreign manifest accepted");
                Check(WindowsCodexDesktopRuntime.ParseInstallation("null") is null, "Empty registration not recognized");
            });
            Test("query stdout/stderr are drained and errors remain discovery errors", () =>
            {
                var text = WindowsCodexDesktopRuntime.QueryInstallation(default, "[Console]::Write('null')");
                Check(text == "null", "Query output missing");
                Reject(() => WindowsCodexDesktopRuntime.QueryInstallation(default, "[Console]::Error.Write('owned query failure');exit 1"), "Query exit error ignored");
            });
            Test("query timeout kills only its owned helper before returning", () =>
            {
                var pidFile = Path.Combine(folder, "query.pid").Replace("'", "''");
                var watch = Stopwatch.StartNew();
                try { WindowsCodexDesktopRuntime.QueryInstallation(default, $"[IO.File]::WriteAllText('{pidFile}', [string]$PID);Start-Sleep -Seconds 20", TimeSpan.FromSeconds(1));
                    throw new InvalidOperationException("Expected timeout"); }
                catch (TimeoutException) { }
                Check(watch.Elapsed < TimeSpan.FromSeconds(5), "Query timeout unbounded");
                if (File.Exists(pidFile))
                {
                    var pid = int.Parse(File.ReadAllText(pidFile));
                    try { using var child = Process.GetProcessById(pid); Check(child.HasExited, "Owned query helper leaked"); } catch (ArgumentException) { }
                }
            });
            Test("native scanner continues past a genuinely exited child", () =>
            {
                using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
                { UseShellExecute = false, CreateNoWindow = true })!;
                Check(child.WaitForExit(3000), "Owned child did not exit");
                var reachedNext = false;
                IEnumerable<Process> Candidates()
                {
                    yield return child;
                    reachedNext = true;
                    yield return Process.GetCurrentProcess();
                }
                var scan = new WindowsCodexDesktopRuntime().ScanCandidates(App, Candidates());
                Check(reachedNext && scan.Errors.Count == 0 && scan.Processes.Count == 0, "Exited candidate stopped native enumeration");
            });
            Test("native close and kill reject an unrelated owned process", () =>
            {
                using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 20")
                { UseShellExecute = false, CreateNoWindow = true })!;
                try
                {
                    Check(!child.WaitForExit(200), "Owned unrelated process ended too early");
                    var foreign = new CodexDesktopProcess(child.Id, child.StartTime.ToUniversalTime().Ticks, child.MainModule!.FileName!, 0, false);
                    var runtime = new WindowsCodexDesktopRuntime();
                    Reject(() => runtime.RequestClose(App, foreign), "Unrelated process close accepted");
                    Reject(() => runtime.Kill(App, foreign), "Unrelated process kill accepted");
                    Check(!child.HasExited, "Unrelated process was terminated");
                }
                finally { if (!child.HasExited) { child.Kill(); child.WaitForExit(3000); } }
            });
            RunT3SessionTests(folder, Test, Check, Reject);
        }
        finally { AtomicFile.TryDeleteDirectory(folder); }
        Console.WriteLine($"Desktop restart tests passed: {checks}; real Codex starts/closes=0.");
        await Task.CompletedTask;
    }

    private static void RunT3SessionTests(string folder, Action<string, Action> Test, Action<bool, string> Check, Action<Action, string> Reject)
    {
        static string EncodeJwt(object payload)
        {
            var json = JsonSerializer.Serialize(payload);
            var seg = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return $"e30.{seg}.sig";
        }

        static byte[] BuildAuthBytes(string email, string userId, string accountId, string accessSuffix)
        {
            var idToken = EncodeJwt(new Dictionary<string, object>
            {
                ["email"] = email,
                ["https://api.openai.com/auth"] = new Dictionary<string, object>
                {
                    ["chatgpt_user_id"] = userId,
                    ["chatgpt_account_id"] = accountId,
                    ["chatgpt_plan_type"] = "team",
                },
            });
            var accessToken = EncodeJwt(new Dictionary<string, object>
            {
                ["jti"] = accessSuffix,
                ["https://api.openai.com/auth"] = new Dictionary<string, object>
                {
                    ["chatgpt_user_id"] = userId,
                    ["chatgpt_account_id"] = accountId,
                },
            });
            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                auth_mode = "chatgpt",
                last_refresh = accessSuffix,
                tokens = new { id_token = idToken, access_token = accessToken, account_id = accountId },
            }));
        }

        Test("auth identity hash stays identical on token refresh and diverges on account switch", () =>
        {
            var parser = new AuthFileParser();
            var a1 = BuildAuthBytes("a@example.com", "user-A", "acct-team", "refresh-1");
            var a2 = BuildAuthBytes("A@example.com", "user-A", "acct-team", "refresh-2");
            var b = BuildAuthBytes("b@example.com", "user-B", "acct-team", "refresh-1");
            var c = BuildAuthBytes("a@example.com", "user-A", "acct-other", "refresh-1");
            var api1 = Encoding.UTF8.GetBytes("{\"auth_mode\":\"api_key\",\"OPENAI_API_KEY\":\"sk-1\"}");
            var api2 = Encoding.UTF8.GetBytes("{\"auth_mode\":\"api_key\",\"OPENAI_API_KEY\":\"sk-2\"}");

            Check(parser.GetUserId(a1) == "user-A", "GetUserId failed");
            Check(parser.ComputeAuthIdentityHash(a1) == parser.ComputeAuthIdentityHash(a2), "Same-account token refresh changed identity hash");
            Check(parser.ComputeAuthIdentityHash(a1) != parser.ComputeAuthIdentityHash(b), "Different user sharing workspace collided");
            Check(parser.ComputeAuthIdentityHash(a1) != parser.ComputeAuthIdentityHash(c), "Workspace change collided");
            Check(parser.ComputeAuthIdentityHash(api1) != parser.ComputeAuthIdentityHash(api2), "API key change collided");
        });

        Test("auth change tracker ignores same-account refresh and advances on switch", () =>
        {
            var dir = Path.Combine(folder, "t3-tracker");
            Directory.CreateDirectory(dir);
            var authPath = Path.Combine(dir, "auth.json");
            var statePath = Path.Combine(dir, "t3-auth-state.json");
            var clock = Epoch;

            var initialMtime = new DateTime(2026, 10, 9, 0, 0, 0, DateTimeKind.Utc).AddMinutes(-30);
            File.WriteAllBytes(authPath, BuildAuthBytes("a@example.com", "user-A", "acct-team", "r1"));
            File.SetLastWriteTimeUtc(authPath, initialMtime);

            var tracker = new T3AuthChangeTracker(authPath, statePath, utcNowTicks: () => clock);
            var t0 = tracker.ObserveCurrentAuth();
            Check(t0 == initialMtime.Ticks, "Bootstrap did not record file mtime");

            clock += TimeSpan.FromMinutes(10).Ticks;
            File.WriteAllBytes(authPath, BuildAuthBytes("a@example.com", "user-A", "acct-team", "r2"));
            File.SetLastWriteTimeUtc(authPath, new DateTime(clock, DateTimeKind.Utc));
            Check(tracker.ObserveCurrentAuth() == t0, "Same-account token refresh falsely advanced auth change timestamp");

            clock += TimeSpan.FromMinutes(10).Ticks;
            File.WriteAllBytes(authPath, BuildAuthBytes("b@example.com", "user-B", "acct-team", "r1"));
            // Simulate copying an older file whose mtime precedes the last change.
            File.SetLastWriteTimeUtc(authPath, initialMtime);
            var t1 = tracker.ObserveCurrentAuth();
            Check(t1 == clock, "External account switch with preserved older mtime did not advance change timestamp");

            clock += TimeSpan.FromMinutes(5).Ticks;
            var t2 = tracker.RecordExplicitAuthReplaced(BuildAuthBytes("a@example.com", "user-A", "acct-team", "r3"));
            Check(t2 == clock, "Explicit replace did not advance change timestamp");

            var reloaded = new T3AuthChangeTracker(authPath, statePath, utcNowTicks: () => clock + 999);
            File.WriteAllBytes(authPath, BuildAuthBytes("a@example.com", "user-A", "acct-team", "r4"));
            Check(reloaded.ObserveCurrentAuth() == t2, "Tracker state did not persist across reload");

            File.WriteAllText(statePath, "{broken");
            var recovered = new T3AuthChangeTracker(authPath, statePath, utcNowTicks: () => clock + 999);
            _ = recovered.ObserveCurrentAuth();
        });

        Test("T3 command line matcher and stale root selection", () =>
        {
            Check(T3CodexSessionRestarter.IsT3CodexAppServer(
                "node.exe",
                @"C:\Program Files\nodejs\node.exe",
                @"""node"" ""C:\Users\u\AppData\Roaming\npm\node_modules\@openai\codex\bin\codex.js"" ""app-server"" ""-c"" ""thread_unload_delay_secs=0"""),
                "Missed npm codex.js T3 server");
            Check(T3CodexSessionRestarter.IsT3CodexAppServer(
                "codex.exe",
                @"C:\Users\u\AppData\Roaming\npm\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\codex.exe",
                @"C:\...\codex.exe app-server --config=thread_unload_delay_secs=0"),
                "Missed direct codex.exe T3 server");

            Check(!T3CodexSessionRestarter.IsT3CodexAppServer(
                "codex.exe",
                @"C:\Users\u\AppData\Local\OpenAI\Codex\bin\45e749ac\codex.exe",
                @"C:\...\codex.exe -c features.code_mode_host=true app-server --analytics-default-enabled"),
                "Matched Codex Desktop app-server");
            Check(!T3CodexSessionRestarter.IsT3CodexAppServer(
                "codex.exe",
                @"C:\Users\u\AppData\Local\OpenAI\Codex\bin\45e749ac\codex.exe",
                @"C:\...\codex.exe exec-server --remote https://example.com"),
                "Matched Codex exec-server");
            Check(!T3CodexSessionRestarter.IsT3CodexAppServer(
                "node.exe",
                @"C:\Program Files\nodejs\node.exe",
                @"""node"" ""C:\Users\u\AppData\Roaming\npm\node_modules\@openai\codex\bin\codex.js"" ""app-server"" ""--stdio"""),
                "Matched CodexTools app-server --stdio");
            Check(!T3CodexSessionRestarter.IsT3CodexAppServer(
                "node.exe",
                @"C:\Program Files\nodejs\node.exe",
                @"node ./server.mjs app-server -c thread_unload_delay_secs=0"),
                "Matched unrelated node script");
            Check(!T3CodexSessionRestarter.IsT3CodexAppServer(
                "T3 Code (Nightly).exe",
                @"C:\Users\u\AppData\Local\Programs\t3code\T3 Code (Nightly).exe",
                @"T3.exe codex.js app-server -c thread_unload_delay_secs=0"),
                "Matched T3 GUI executable");
            Check(!T3CodexSessionRestarter.IsT3CodexAppServer(
                "codex.exe",
                @"C:\codex.exe",
                @"codex.exe app-server -c thread_unload_delay_secs=10"),
                "Matched non-zero thread_unload_delay_secs");

            var authChanged = Epoch;
            var staleNode = new T3CodexProcess(100, 10, authChanged - 500, "node.exe", @"C:\node.exe", "codex.js app-server -c thread_unload_delay_secs=0");
            var staleChildCodex = new T3CodexProcess(101, 100, authChanged - 400, "codex.exe", @"C:\codex.exe", "codex.exe app-server -c thread_unload_delay_secs=0");
            var freshCodex = new T3CodexProcess(102, 10, authChanged + 1, "codex.exe", @"C:\codex.exe", "codex.exe app-server -c thread_unload_delay_secs=0");
            var roots = T3CodexSessionRestarter.SelectStaleRoots([staleNode, staleChildCodex, freshCodex], authChanged);
            Check(roots.Count == 1 && roots[0].Id == 100, "Did not reduce child codex.exe to parent node.exe or skip fresh process");
        });

        Test("desktop restart skips T3 reset when auth has not changed after T3 start", () =>
        {
            var fakeDesktop = new Runtime { Running = true };
            var fakeT3 = new FakeT3Runtime
            {
                Processes = [new(300, 1, Epoch + 100, "node.exe", @"C:\node.exe", "codex.js app-server -c thread_unload_delay_secs=0")],
            };
            var restarter = new T3CodexSessionRestarter(fakeT3, () => Epoch);
            CodexRestartConfirmationContext? seenContext = null;
            var result = CodexDesktopRestarter.Restart(fakeDesktop, ctx => { seenContext = ctx; return true; }, restarter);
            Check(result.Success && seenContext == new CodexRestartConfirmationContext(true, 0) && fakeT3.KilledRoots.Count == 0 && result.T3SessionsReset == 0,
                "T3 was reset even though auth did not change after T3 started");

            var coldDesktop = new Runtime { Running = false };
            var coldResult = CodexDesktopRestarter.Restart(coldDesktop, _ => throw new Exception("Cold start with fresh T3 must not prompt"), restarter);
            Check(coldResult.Success && fakeT3.KilledRoots.Count == 0, "Cold start unexpectedly prompted or killed fresh T3");
        });

        Test("desktop restart resets stale T3 in single confirmation flow", () =>
        {
            var fakeDesktop = new Runtime { Running = true };
            var fakeT3 = new FakeT3Runtime
            {
                Processes = [new(301, 1, Epoch - 100, "node.exe", @"C:\node.exe", "codex.js app-server -c thread_unload_delay_secs=0")],
            };
            var restarter = new T3CodexSessionRestarter(fakeT3, () => Epoch);
            CodexRestartConfirmationContext? seenContext = null;
            var result = CodexDesktopRestarter.Restart(fakeDesktop, ctx => { seenContext = ctx; return true; }, restarter);
            Check(result.Success && seenContext == new CodexRestartConfirmationContext(true, 1) &&
                fakeT3.KilledRoots.SequenceEqual([301]) && result.T3SessionsReset == 1 && result.T3Warning is null,
                "Stale T3 was not reset alongside running Desktop");
        });

        Test("stale T3 when desktop not running prompts once and respects cancellation", () =>
        {
            var fakeDesktop = new Runtime { Running = false };
            var fakeT3 = new FakeT3Runtime
            {
                Processes = [new(302, 1, Epoch - 100, "codex.exe", @"C:\codex.exe", "codex.exe app-server -c thread_unload_delay_secs=0")],
            };
            var restarter = new T3CodexSessionRestarter(fakeT3, () => Epoch);
            CodexRestartConfirmationContext? seenContext = null;
            var cancelled = CodexDesktopRestarter.Restart(fakeDesktop, ctx => { seenContext = ctx; return false; }, restarter);
            Check(cancelled.Cancelled && seenContext == new CodexRestartConfirmationContext(false, 1) && fakeT3.KilledRoots.Count == 0 && fakeDesktop.Activations == 0,
                "Refusal mutated T3 or launched Desktop");

            var approved = CodexDesktopRestarter.Restart(fakeDesktop, ctx => { seenContext = ctx; return true; }, restarter);
            Check(approved.Success && fakeT3.KilledRoots.SequenceEqual([302]) && approved.T3SessionsReset == 1 && fakeDesktop.Activations == 1,
                "Approved T3-only reset did not recycle T3 and launch Desktop");
        });

        Test("T3 failure warns without leaving Codex Desktop unstarted", () =>
        {
            var fakeDesktop = new Runtime { Running = true };
            var fakeT3 = new FakeT3Runtime
            {
                Processes = [new(303, 1, Epoch - 100, "codex.exe", @"C:\codex.exe", "codex.exe app-server -c thread_unload_delay_secs=0")],
                KillError = new InvalidOperationException("fixture T3 kill error"),
            };
            var restarter = new T3CodexSessionRestarter(fakeT3, () => Epoch);
            var result = CodexDesktopRestarter.Restart(fakeDesktop, _ => true, restarter);
            Check(result.Success && fakeDesktop.Activations == 1 && result.T3Warning is not null && result.T3Warning.Contains("fixture T3 kill error"),
                "T3 reset error aborted Desktop activation or hid warning");
        });

        Test("T3 restarter kills surviving detached stale child on retry pass", () =>
        {
            var fakeT3 = new FakeT3Runtime
            {
                Processes =
                [
                    new(310, 1, Epoch - 200, "node.exe", @"C:\node.exe", "codex.js app-server -c thread_unload_delay_secs=0"),
                    new(311, 310, Epoch - 100, "codex.exe", @"C:\codex.exe", "codex.exe app-server -c thread_unload_delay_secs=0"),
                ],
            };
            fakeT3.OnKillTree = root =>
            {
                // Simulate pass 1 terminating only parent node.exe (310), leaving detached codex.exe (311).
                fakeT3.Processes.RemoveAll(p => p.Id == root.Id);
                return [root.Id];
            };
            var restarter = new T3CodexSessionRestarter(fakeT3, () => Epoch);
            var result = restarter.ResetStale();
            Check(result.Success && result.MatchedCount == 1 &&
                fakeT3.KilledRoots.SequenceEqual([310, 311]) &&
                result.TerminatedPids.SequenceEqual([310, 311]),
                "Retry pass did not terminate surviving detached stale child");
        });

        Test("native Win32 command line inspection and verified process tree cleanup", () =>
        {
            var nativeRuntime = new WindowsT3CodexSessionRuntime();
            var liveScan = nativeRuntime.Scan();
            Check(liveScan is not null, "Live scan failed");

            var readyFile = Path.Combine(folder, "native-grandchild.pid").Replace("'", "''");
            var marker = "codex-tools-native-tree-probe-" + Guid.NewGuid().ToString("N");
            var childPs = $"powershell -NoProfile -NonInteractive -Command \"[IO.File]::WriteAllText('{readyFile}', [string]$PID); Start-Sleep -Seconds 30 # {marker}\"";
            using var parent = Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                $"/d /c \"{childPs}\"")
            { UseShellExecute = false, CreateNoWindow = true })!;
            int? grandchildPid = null;
            try
            {
                var waitDeadline = Stopwatch.StartNew();
                while (waitDeadline.Elapsed < TimeSpan.FromSeconds(5))
                {
                    if (File.Exists(readyFile))
                    {
                        try
                        {
                            if (int.TryParse(File.ReadAllText(readyFile).Trim(), out var parsedPid))
                            {
                                grandchildPid = parsedPid;
                                break;
                            }
                        }
                        catch (IOException) { }
                    }
                    Thread.Sleep(50);
                }
                Check(grandchildPid.HasValue, "Owned grandchild probe did not start");
                using var grandchild = Process.GetProcessById(grandchildPid!.Value);
                Check(WindowsT3CodexSessionRuntime.TryReadProcessSnapshotForTesting(parent.Id, out var path, out var cmdLine, out var startedTicks),
                    "Failed to read owned process command line via NtQueryInformationProcess");
                Check(cmdLine.Contains(marker, StringComparison.Ordinal), "Read command line missed unique marker");

                var mismatched = new T3CodexProcess(parent.Id, 0, startedTicks, "cmd.exe", path, cmdLine);
                Reject(() => nativeRuntime.KillTree(mismatched), "T3 KillTree accepted non-matching cmd.exe");
                Check(!parent.HasExited, "Rejected KillTree terminated unrelated owned process");

                var killed = nativeRuntime.KillVerifiedTree(mismatched, (_, _, cmd) => cmd?.Contains(marker, StringComparison.Ordinal) == true);
                Check(killed.Contains(parent.Id) && killed.Contains(grandchildPid.Value), "Verified tree kill missed parent or grandchild");
                Check(parent.WaitForExit(3000), "Owned parent did not exit");
                Check(grandchild.WaitForExit(3000), "Owned grandchild did not exit");
            }
            finally
            {
                if (!parent.HasExited) { try { parent.Kill(entireProcessTree: true); parent.WaitForExit(2000); } catch { } }
                if (grandchildPid is int gpid)
                {
                    try { using var gc = Process.GetProcessById(gpid); if (!gc.HasExited) gc.Kill(); } catch { }
                }
            }
        });
    }

    private sealed class FakeT3Runtime : IT3CodexSessionRuntime
    {
        public long ElapsedMilliseconds { get; private set; }
        public List<T3CodexProcess> Processes = [];
        public List<int> KilledRoots = [];
        public Exception? KillError;
        public Func<T3CodexProcess, IReadOnlyList<int>>? OnKillTree;

        public T3CodexScan Scan() => new(Processes.ToList(), [], []);

        public IReadOnlyList<int> KillTree(T3CodexProcess root)
        {
            if (KillError is not null) throw KillError;
            KilledRoots.Add(root.Id);
            if (OnKillTree is not null) return OnKillTree(root);
            Processes.RemoveAll(p => p.Id == root.Id || p.ParentId == root.Id);
            return [root.Id];
        }

        public void Delay(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ElapsedMilliseconds += 150;
        }
    }

    internal static void ReadOnlyProbe(string output)
    {
        var runtime = new WindowsCodexDesktopRuntime();
        var app = runtime.FindInstallation(default) ?? throw new InvalidOperationException("No installed Codex for read-only probe");
        var scan = runtime.Scan(app);
        Check(scan.Errors.Count == 0 && scan.Processes.Count > 0, "Live process readback failed");
        var activationType = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!;
        var activator = Activator.CreateInstance(activationType)!;
        try
        {
            var contract = typeof(WindowsCodexDesktopRuntime).GetNestedType("IApplicationActivationManager", BindingFlags.NonPublic)!;
            Check(contract.IsInstanceOfType(activator), "Native activation COM interface unavailable");
        }
        finally { Marshal.FinalReleaseComObject(activator); }
        var evidence = new { passed = true, app, scan = new { scan.Errors,
            Processes = scan.Processes.Select(p => new { p.Id, p.StartedTicks, p.Path, Window = p.Window.ToInt64(), p.HasVisibleWindow }) },
            activation_com_interface_available = true, real_codex_starts = 0, real_codex_closes = 0, appx_writes = 0 };
        File.WriteAllText(output, JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Read-only installed/process probe passed: {scan.Processes.Count} processes; mutations=0.");
    }

    private sealed class Runtime : ICodexDesktopRuntime
    {
        public long ElapsedMilliseconds { get; private set; }
        public long UtcTicks => Epoch + ElapsedMilliseconds * TimeSpan.TicksPerMillisecond;
        public CodexDesktopInstallation? Installation = App;
        public Exception? DiscoveryError, KillError, ActivationError;
        public bool Running, GracefulExit = true, KillExits = true, ChangeInstallation;
        public int OldPid = 10, Activations, Closes, Kills, Scans, Finds, ActivationHResult;
        public long ReadyAfter, ActivatedTicks;
        public Action? AfterActivation;
        public Func<Runtime, CodexDesktopScan>? Inventory;
        public List<int> ClosedPids = [];
        public CodexDesktopInstallation? FindInstallation(CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Finds++;
            if (DiscoveryError is not null) throw DiscoveryError;
            return ChangeInstallation && Finds > 1 ? App with { PackageFullName = "changed" } : Installation;
        }
        public CodexDesktopScan Scan(CodexDesktopInstallation app)
        {
            Scans++;
            if (Inventory is not null) return Inventory(this);
            if (Activations > 0) return DesktopRestartTests.Scan(ProcessRow(20, ActivatedTicks, ElapsedMilliseconds >= ReadyAfter));
            return Running ? DesktopRestartTests.Scan(ProcessRow(OldPid, Epoch - 1, true)) : DesktopRestartTests.Scan();
        }
        public void RequestClose(CodexDesktopInstallation app, CodexDesktopProcess process)
        { Closes++; ClosedPids.Add(process.Id); if (GracefulExit) Running = false; }
        public void Kill(CodexDesktopInstallation app, CodexDesktopProcess process)
        { Kills++; if (KillError is not null) throw KillError; if (KillExits) Running = false; }
        public CodexDesktopActivation Activate(CodexDesktopInstallation app)
        { Activations++; ActivatedTicks = UtcTicks; AfterActivation?.Invoke(); if (ActivationError is not null) throw ActivationError; return new(20, ActivationHResult); }
        public void Delay(CancellationToken token) { token.ThrowIfCancellationRequested(); ElapsedMilliseconds += 200; }
    }
}
