using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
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
        }
        finally { AtomicFile.TryDeleteDirectory(folder); }
        Console.WriteLine($"Desktop restart tests passed: {checks}; real Codex starts/closes=0.");
        await Task.CompletedTask;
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
