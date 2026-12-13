using System.IO;
using System.Text;
using System.Text.Json;
using CodexUpdateManager.Core.Models;
using CodexUpdateManager.Core.Services;
using CodexUpdateManager.Services;
using CodexUpdateManager.ViewModels;

internal static class Program
{
    private static int passed;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-08T12:00:00Z");
    private static CodexPackageInfo Package(string version, string appVersion = "26.1002.51308", string status = "Ok") =>
        new("OpenAI.Codex", version, $"OpenAI.Codex_{version}_x64__2p2nqsd0c76g0", "OpenAI.Codex_2p2nqsd0c76g0",
            @"C:\fixture\WindowsApps\" + version, "CN=OpenAI", appVersion, status, "X64", "Store");
    private static readonly CodexPackageInfo Current = Package("26.1002.6548.0");
    private static readonly CodexPackageInfo Target = Package("26.1002.7124.0", "26.1002.52244");
    private static UpdateCheckResult Ready => UpdateCheckService.Evaluate(Current, [Current, Target], Now);
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static async Task Check(string name, Func<Task> test) { await test(); passed++; Console.WriteLine("PASS " + name); }
    private static Task Sync(Action test) { test(); return Task.CompletedTask; }

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var scenarioIndex = Array.IndexOf(args, "--installer-scenario");
            if (scenarioIndex >= 0 && scenarioIndex + 1 < args.Length)
            {
                var scenario = args[scenarioIndex + 1];
                if (!InstallerScriptFixtures.Scenarios.Contains(scenario)) throw new ArgumentException("Unknown installer scenario.");
                await Check("installer script " + scenario, () => InstallerScriptFixtures.RunAsync(scenario));
                return 0;
            }
            if (args.Contains("--read-only-live"))
            {
                var result = await new UpdateCheckService(new(), new()).CheckAsync();
                using var fixture = new Fixture(result);
                await fixture.Vm.RefreshCommand.ExecuteAsync(null);
                Assert(fixture.Vm.CurrentVersion == result.Current.Version && fixture.Vm.CurrentAppVersion == result.Current.ApplicationVersion,
                    "Live versions did not reach ViewModel.");
                Assert(fixture.Vm.CanInstall == result.CanAttemptInstall, "Live readiness and command disagree.");
                var runtime = await new CodexProcessProvider().IsRunningAsync(result.Current);
                var evidence = JsonSerializer.Serialize(new { read_only = true, current_package = result.Current.Version,
                    current_app = result.Current.ApplicationVersion, target_package = result.StagedTargetVersion,
                    target_app = result.Target?.ApplicationVersion, target_state = result.TargetStatus,
                    ready = result.IsReady, requires_elevation = result.RequiresElevation, can_install = fixture.Vm.CanInstall,
                    runtime = runtime.ToString(), installed = false, processes_closed = false }, new JsonSerializerOptions { WriteIndented = true });
                Console.WriteLine(evidence);
                var index = Array.IndexOf(args, "--output");
                if (index >= 0 && index + 1 < args.Length) File.WriteAllText(args[index + 1], evidence);
                return 0;
            }
            if (args.Contains("--read-only-close-probe"))
            {
                var check = await new UpdateCheckService(new(), new()).CheckAsync();
                Assert(check.StagedTargetPackageFullName is not null, "No staged target for read-only close probe.");
                var probeRoot = Path.Combine(Environment.CurrentDirectory, "artifacts", "read-only-close-" + Guid.NewGuid().ToString("N"));
                var probeLog = new UpdateDiagnosticLog(probeRoot);
                var id = probeLog.NewOperation();
                // Run real package/process queries and production identity checks, intercept every mutation.
                const string readOnlyGuards = """
                    function Stop-Process {
                        param($InputObject,[switch]$Force,[string]$ErrorAction)
                        Write-Stage ('只读：已核实关闭候选，未结束 PID：' + $InputObject.Id)
                    }
                    function Add-AppxPackage { throw 'Read-only probe forbids AppX registration.' }
                    function Start-Process { throw 'Read-only probe forbids relaunch.' }
                    function Start-Sleep { param([int]$Milliseconds) }
                    $script:probeClock=[datetime]'2026-10-08T00:00:00'
                    function Get-Date { $script:probeClock=$script:probeClock.AddSeconds(30); $script:probeClock }
                    foreach ($command in @('Stop-Process','Add-AppxPackage','Start-Process','Start-Sleep')) {
                        if ((Get-Command $command).CommandType -ne 'Function') { throw ('Read-only interception missing: '+$command) }
                    }
                    """;
                var script = readOnlyGuards + "\n" + PrivilegedInstallService.BuildInstallScript(check.StagedTargetPackageFullName!, false, true, check.Current.PackageFullName);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var result = await PrivilegedInstallService.RunPowerShellAsync(script, timeout.Token, probeLog, id, null);
                Assert(!result.Success && result.Message.Contains("进程仍在运行"), "Read-only close checks failed: " + result.Message);
                var rows = File.ReadAllLines(probeLog.GetPath(id));
                var verified = rows.Select(row => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row)!)
                    .Count(row => row["message"].GetString()!.Contains("只读：已核实关闭候选"));
                Assert(verified > 0, "No real process identity/path checks completed.");
                var evidence = JsonSerializer.Serialize(new { read_only = true, real_process_candidates_verified = verified,
                    result = result.Message, log_path = probeLog.GetPath(id), processes_closed = false, appx_registered = false }, new JsonSerializerOptions { WriteIndented = true });
                var outputIndex = Array.IndexOf(args, "--output");
                if (outputIndex >= 0 && outputIndex + 1 < args.Length) File.WriteAllText(args[outputIndex + 1], evidence);
                Console.WriteLine(evidence);
                return 0;
            }
            for (int padding = 0; padding < 4; padding++)
            {
                var variant = padding;
                await Check("ASAR aligned header variant " + variant, () => Sync(() =>
                {
                    using var archive = Archive(variant, "26.1002.51308", prefixBytes: 7);
                    Assert(ApplicationVersionReader.ReadArchive(archive) == "26.1002.51308", "ASAR data offset ignored header padding.");
                }));
            }
            await Check("ASAR malformed version remains unknown", () => Sync(() =>
            {
                using var archive = Archive(2, "not-a-version");
                Assert(ApplicationVersionReader.ReadArchive(archive) is null, "Fabricated an application version.");
            }));
            await Check("ASAR truncated entry rejected", () => Sync(() =>
            {
                using var archive = Archive(1, "26.1002.51308"); archive.SetLength(archive.Length - 3);
                try { ApplicationVersionReader.ReadArchive(archive); throw new Exception("Accepted truncated archive."); }
                catch (InvalidDataException) { }
            }));
            await Check("missing ASAR remains unknown", () => Sync(() => Assert(ApplicationVersionReader.Read(@"Z:\missing-update-fixture") is null, "Missing file got a version.")));
            await Check("ordering uses package version rather than application version", () => Sync(() =>
            {
                var result = UpdateCheckService.Evaluate(Current with { ApplicationVersion = "99.9.99999" }, [Target], Now);
                Assert(result.IsReady && result.StagedTargetVersion == Target.Version, "Application version changed install ordering.");
            }));
            await Check("Servicing allows exit and recheck but is not ready", () => Sync(() =>
            {
                var result = UpdateCheckService.Evaluate(Current, [Target with { Status = "Servicing" }], Now);
                Assert(result.HasStagedUpdate && result.CanAttemptInstall && !result.IsReady && result.TargetStatus == "Servicing", "Servicing policy is wrong.");
            }));
            await Check("removed package cannot survive through history", () => Sync(() =>
                Assert(!UpdateCheckService.Evaluate(Current, [Current], Now).HasStagedUpdate, "Phantom staged target remained.")));
            foreach (var invalid in new[] { Target with { Publisher = "CN=other" }, Target with { PackageFamilyName = "other" },
                         Target with { Architecture = "Arm64" }, Target with { SignatureKind = "Developer" }, Target with { PackageFullName = "wrong" } })
                await Check("identity metadata rejection " + invalid.GetHashCode(), () => Sync(() =>
                    Assert(!UpdateCheckService.Evaluate(Current, [invalid], Now).HasStagedUpdate, "Unrelated/unsigned package was eligible.")));
            await Check("highest non-ready package does not fall back silently", () => Sync(() =>
            {
                var newest = Package("26.1002.8000.0", "26.1002.53000", "Servicing");
                var result = UpdateCheckService.Evaluate(Current, [Target, newest], Now);
                Assert(result.Target == newest && !result.IsReady && result.CanAttemptInstall, "Silently installed an older target.");
            }));
            await Check("unknown status needs explicit elevated verification", async () =>
            {
                var result = new UpdateCheckResult(Current, Target.Version, Target.PackageFullName, Now, Target with { Status = "Unknown" }, true);
                using var f = new Fixture(result); await f.Vm.RefreshCommand.ExecuteAsync(null);
                Assert(!f.Vm.IsUpdateReady && f.Vm.CanInstall && f.Vm.StatusTitle.Contains("待核实"), "Unknown became ready or elevation path disappeared.");
            });
            await Check("dual versions propagate to UI model", async () =>
            {
                using var f = new Fixture(Ready); await f.Vm.RefreshCommand.ExecuteAsync(null);
                Assert(f.Vm.CurrentVersion == Current.Version && f.Vm.CurrentAppVersion == Current.ApplicationVersion &&
                    f.Vm.TargetVersion == Target.Version && f.Vm.TargetAppVersion == Target.ApplicationVersion, "Dual version mapping is wrong.");
            });
            await Check("incomplete inventory never claims there is no update", async () =>
            {
                using var f = new Fixture(new(Current, null, null, Now, RequiresElevation: true));
                await f.Vm.RefreshCommand.ExecuteAsync(null);
                Assert(!f.Vm.CanInstall && f.Vm.StatusTitle.Contains("无法完整核实"), "Incomplete inventory was treated as authoritative absence.");
            });
            await Check("unverified inventory cannot advertise ready", () => Sync(() =>
                Assert(!(Ready with { RequiresElevation = true }).IsReady, "Unverified package was advertised as ready.")));
            var operation = Guid.NewGuid().ToString("N");
            var envelope = new ElevatedInstallResult(true, "完成", Target.Version, OperationId: operation, TargetPackageFullName: Target.PackageFullName);
            await Check("IPC accepts a matching operation and exit code", () => Sync(() =>
                Assert(SelfElevatingInstallLauncher.InterpretResult(JsonSerializer.Serialize(envelope), 0, operation, Target.PackageFullName).Success,
                    "Valid IPC result was rejected.")));
            foreach (var wrong in new[] { envelope with { OperationId = Guid.NewGuid().ToString("N") },
                         envelope with { TargetPackageFullName = Current.PackageFullName } })
                await Check("IPC rejects mismatched identity", () => Sync(() =>
                    Assert(SelfElevatingInstallLauncher.InterpretResult(JsonSerializer.Serialize(wrong), 0, operation, Target.PackageFullName).OutcomeUnknown,
                        "Mismatched IPC result was accepted.")));
            await Check("IPC rejects contradictory exit code", () => Sync(() =>
                Assert(SelfElevatingInstallLauncher.InterpretResult(JsonSerializer.Serialize(envelope), 1, operation, Target.PackageFullName).OutcomeUnknown,
                    "Contradictory IPC exit code was accepted.")));
            await Check("IPC malformed result remains unknown", () => Sync(() =>
                Assert(SelfElevatingInstallLauncher.InterpretResult("{broken", 0, operation, Target.PackageFullName).OutcomeUnknown,
                    "Malformed IPC result was accepted.")));
            await Check("pre-registration rejection has a known failed outcome", () => Sync(() =>
            {
                var result = PrivilegedInstallService.InterpretInstallerOutput("ERR64:" + Convert.ToBase64String(Encoding.Unicode.GetBytes("fixture target not ready")), "", 1);
                Assert(!result.Success && !result.OutcomeUnknown && result.Message == "fixture target not ready", "Pre-registration rejection became uncertain.");
            }));
            await Check("registration error remains unknown pending actual readback", () => Sync(() =>
            {
                var result = PrivilegedInstallService.InterpretInstallerOutput("UNKNOWN64:" + Convert.ToBase64String(Encoding.Unicode.GetBytes("fixture registration error")), "", 1);
                Assert(!result.Success && result.OutcomeUnknown && result.Message == "fixture registration error", "Registration error was treated as proof of no installation.");
            }));
            await Check("missing installer output cannot report completion", () => Sync(() =>
                Assert(PrivilegedInstallService.InterpretInstallerOutput("", "", 0).OutcomeUnknown, "Missing installation output became successful.")));
            await Check("non-Ok installer readback cannot report completion", () => Sync(() =>
                Assert(PrivilegedInstallService.InterpretInstallerOutput("{\"Version\":\"26.1002.7124.0\",\"Status\":\"Servicing\"}", "", 0).OutcomeUnknown, "Non-Ok result became successful.")));
            await Check("successful registration with relaunch warning stays successful", () => Sync(() =>
            {
                var result = PrivilegedInstallService.InterpretInstallerOutput(JsonSerializer.Serialize(new { Version = Target.Version, Status = "Ok", RelaunchWarning = "fixture explorer failure" }), "", 0);
                Assert(result.Success && result.InstalledVersion == Target.Version && result.RelaunchWarning == "fixture explorer failure", "Relaunch warning erased installation success.");
            }));
            foreach (var transport in new[] { "large-unicode", "post-registration-transport-error", "cancel-owned-worker" })
                await Check("installer transport " + transport, () => InstallerTransportFixtures.RunAsync(transport));
            await Check("Servicing after click requests approved exit and elevated recheck", async () =>
            {
                using var f = new Fixture(Ready); await f.Vm.RefreshCommand.ExecuteAsync(null);
                f.Checker.Handler = _ => Task.FromResult(UpdateCheckService.Evaluate(Current, [Target with { Status = "Servicing" }], Now));
                await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Confirmations == 1 && f.Installer.Calls == 1 && f.Installer.CloseConfirmed, "Servicing could not enter exit and recheck flow.");
            });
            await Check("not running skips exit confirmation", async () =>
            {
                using var f = new Fixture(Ready); f.Processes.Running = false;
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Confirmations == 0 && f.Installer.Calls == 1 && !f.Installer.CloseConfirmed, "No-running path asked for confirmation or preapproved a future close.");
            });
            await Check("running confirmation authorizes the external close", async () =>
            {
                using var f = new Fixture(Ready);
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Confirmations == 1 && f.Installer.Calls == 1 && f.Installer.CloseConfirmed, "Running approval was not forwarded.");
            });
            await Check("process lookup failure does not launch installer", async () =>
            {
                using var f = new Fixture(Ready); f.Processes.Fail = true;
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Installer.Calls == 0 && !f.Vm.CanInstall, "Failed lookup launched installer.");
            });
            await Check("process matching is bounded to package directory", () => Sync(() =>
            {
                Assert(CodexProcessProvider.IsPackageProcess(Current.InstallLocation + "\\app\\ChatGPT.exe", Current.InstallLocation), "Package process missed.");
                Assert(!CodexProcessProvider.IsPackageProcess(Current.InstallLocation + "-other\\ChatGPT.exe", Current.InstallLocation) &&
                    !CodexProcessProvider.IsPackageProcess(@"C:\CodexLocalPatch\codex.exe", Current.InstallLocation), "Unrelated helper would be closed.");
            }));
            await Check("indeterminate process state stops before confirmation or launch", async () =>
            {
                using var f = new Fixture(Ready); f.Processes.Indeterminate = true;
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Installer.Calls == 0 && f.Confirmations == 0 && f.Vm.LastInstallMessage.Contains("无法核实"), "Indeterminate was treated as not running.");
            });
            await Check("backend race confirmation cancellation is known and cancelled", () => Sync(() =>
            {
                var result = PrivilegedInstallService.InterpretInstallerOutput("CANCEL64:" + Convert.ToBase64String(Encoding.Unicode.GetBytes("fixture cancelled")), "", 1);
                Assert(result.Cancelled && !result.OutcomeUnknown && !result.Success, "Cancellation was mistaken for unknown installation.");
            }));
            await Check("changed target never installs a replacement automatically", async () =>
            {
                using var f = new Fixture(Ready); await f.Vm.RefreshCommand.ExecuteAsync(null);
                f.Checker.Handler = _ => Task.FromResult(UpdateCheckService.Evaluate(Current, [Package("26.1002.8000.0")], Now));
                await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Confirmations == 0 && f.Installer.Calls == 0 && f.Vm.LastInstallMessage.Contains("已变化"), "Replacement was installed without a new decision.");
            });
            await Check("confirmation cancellation has no elevated launch", async () =>
            {
                using var f = new Fixture(Ready) { Confirm = false }; await f.Vm.RefreshCommand.ExecuteAsync(null);
                await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Confirmations == 1 && f.Installer.Calls == 0 && f.Vm.LastInstallMessage.Contains("已取消"), "Cancellation launched installer.");
            });
            await Check("install failure survives subsequent refresh", async () =>
            {
                using var f = new Fixture(Ready); f.Installer.Result = new(false, "已取消管理员权限请求，未执行安装。", Cancelled: true);
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Vm.StatusTitle == "更新已取消" && f.Vm.CanInstall, "UAC cancellation became a failed or unknown installation.");
                var path = f.Vm.LogPath; var message = f.Vm.LastInstallMessage;
                await f.Vm.RefreshCommand.ExecuteAsync(null);
                Assert(f.Vm.LastInstallMessage == message && f.Vm.LogPath == path && File.Exists(path), "Refresh erased the install result.");
                foreach (var line in File.ReadAllLines(path)) using (var record = JsonDocument.Parse(line))
                    Assert(record.RootElement.GetProperty("operation_id").GetString() == Path.GetFileNameWithoutExtension(path), "Log operation ID mismatch.");
            });
            await Check("failed installation requires a fresh check before retry", async () =>
            {
                using var f = new Fixture(Ready);
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(!f.Vm.CanInstall && !f.Vm.IsUpdateReady, "Failed installation stayed actionable.");
                await f.Vm.RefreshCommand.ExecuteAsync(null);
                Assert(f.Vm.CanInstall, "Fresh verified state did not enable retry.");
            });
            await Check("unknown result disables repeated install and preserves diagnosis", async () =>
            {
                using var f = new Fixture(Ready); f.Installer.Result = new(false, "安装状态未知，请重新检查。", OutcomeUnknown: true);
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(!f.Vm.CanInstall && f.Vm.StatusTitle.Contains("待核对") && f.Installer.Calls == 1, "Unknown outcome was treated as safely retryable.");
            });
            await Check("success displays independently read actual versions", async () =>
            {
                using var f = new Fixture(Ready); f.Installer.Result = new(true, "完成", "99.99.99.0");
                f.Checker.Handler = count => Task.FromResult(count <= 2 ? Ready : UpdateCheckService.Evaluate(Target, [Target], Now));
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Vm.CurrentVersion == Target.Version && f.Vm.CurrentAppVersion == Target.ApplicationVersion && !f.Vm.HasUpdate &&
                    f.Vm.StatusTitle.Contains("成功"), "Reported/target version replaced actual readback.");
            });
            await Check("reported success cannot conceal unchanged actual version", async () =>
            {
                using var f = new Fixture(Ready); f.Installer.Result = new(true, "完成", Target.Version);
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Vm.StatusTitle == "更新结果待核对" && f.Vm.CurrentVersion == Current.Version && !f.Vm.CanInstall, "False success reached UI.");
            });
            await Check("reported success cannot conceal unhealthy actual package", async () =>
            {
                using var f = new Fixture(Ready); f.Installer.Result = new(true, "完成", Target.Version);
                f.Checker.Handler = count => Task.FromResult(count <= 2 ? Ready : UpdateCheckService.Evaluate(Target with { Status = "Servicing" }, [Target], Now));
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Vm.StatusTitle == "更新结果待核对" && !f.Vm.CanInstall, "Unhealthy actual package was reported as successfully updated.");
            });
            await Check("actual readback rejects changed package identity", async () =>
            {
                using var f = new Fixture(Ready); f.Installer.Result = new(true, "完成", Target.Version);
                f.Checker.Handler = count => Task.FromResult(count <= 2 ? Ready : UpdateCheckService.Evaluate(Target with { Publisher = "CN=other" }, [], Now));
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Vm.StatusTitle == "更新结果待核对" && !f.Vm.CanInstall, "Changed actual identity was reported as success.");
            });
            await Check("relaunch failure preserves verified installation success", async () =>
            {
                using var f = new Fixture(Ready); f.Installer.Result = new(true, "完成", Target.Version, RelaunchWarning: "fixture explorer failure");
                f.Checker.Handler = count => Task.FromResult(count <= 2 ? Ready : UpdateCheckService.Evaluate(Target, [Target], Now));
                await f.Vm.RefreshCommand.ExecuteAsync(null); await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Vm.CurrentVersion == Target.Version && f.Vm.StatusTitle == "Codex 已更新，请手动打开" &&
                    f.Vm.LastInstallMessage.Contains("fixture explorer failure") && !f.Vm.CanInstall, "Relaunch failure was confused with failed installation.");
            });
            await Check("busy refresh disables install throughout pending query", async () =>
            {
                using var f = new Fixture(Ready); await f.Vm.RefreshCommand.ExecuteAsync(null);
                var pending = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                f.Checker.Handler = _ => pending.Task;
                var refresh = f.Vm.RefreshCommand.ExecuteAsync(null);
                Assert(f.Vm.IsBusy && !f.Vm.CanInstall, "Busy refresh allowed install.");
                pending.SetResult(Ready); await refresh; Assert(!f.Vm.IsBusy && f.Vm.CanInstall, "Busy state did not clear.");
            });
            await Check("check failure invalidates actionable stale target", async () =>
            {
                using var f = new Fixture(Ready); await f.Vm.RefreshCommand.ExecuteAsync(null);
                f.Checker.Handler = _ => throw new InvalidOperationException("fixture query failure");
                await f.Vm.RefreshCommand.ExecuteAsync(null);
                Assert(!f.Vm.HasUpdate && !f.Vm.CanInstall && f.Vm.TargetVersion == "—", "Failed check left an actionable target.");
            });
            await Check("confirmation describes both numbering systems", () => Sync(() =>
            {
                var message = InstallConfirmationService.BuildMessage(Current.Version, Target.Version, Current.ApplicationVersion, Target.ApplicationVersion);
                Assert(message.Contains(Current.Version) && message.Contains(Target.Version) && message.Contains(Current.ApplicationVersion!) && message.Contains(Target.ApplicationVersion!), "Confirmation omitted a version.");
            }));
            await Check("confirmation describes desktop-only, desktop+T3, and T3-only variants", () => Sync(() =>
            {
                var desktopOnly = InstallConfirmationService.BuildMessage(Current.Version, Target.Version, Current.ApplicationVersion, Target.ApplicationVersion, desktopRunning: true, staleT3SessionCount: 0);
                var both = InstallConfirmationService.BuildMessage(Current.Version, Target.Version, Current.ApplicationVersion, Target.ApplicationVersion, desktopRunning: true, staleT3SessionCount: 1);
                var t3Only = InstallConfirmationService.BuildMessage(Current.Version, Target.Version, Current.ApplicationVersion, Target.ApplicationVersion, desktopRunning: false, staleT3SessionCount: 1);
                Assert(!desktopOnly.Contains("T3 Code"), "Desktop-only message unexpectedly mentioned T3");
                Assert(both.Contains("Codex 正在运行") && both.Contains("T3 Code"), "Desktop+T3 message omitted either target");
                Assert(t3Only.Contains("未运行") && t3Only.Contains("T3 Code"), "T3-only message failed");
            }));
            await Check("verified update with AutoRelaunch=true resets stale T3", async () =>
            {
                var t3 = new FakeT3Resetter { StaleCount = 1, Outcome = new(true, 1, [401]) };
                using var f = new Fixture(Ready, t3);
                f.Installer.Result = new(true, "完成", Target.Version);
                f.Checker.Handler = count => Task.FromResult(count <= 2 ? Ready : UpdateCheckService.Evaluate(Target, [Target], Now));
                await f.Vm.RefreshCommand.ExecuteAsync(null);
                await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Confirmations == 1 && f.Installer.CloseConfirmed && t3.ResetCalls == 1 && f.Vm.LastInstallMessage.Contains("T3 Code"),
                    "Verified update with AutoRelaunch=true did not reset T3");
            });
            await Check("verified update with AutoRelaunch=false also resets stale T3", async () =>
            {
                var t3 = new FakeT3Resetter { StaleCount = 1, Outcome = new(true, 1, [402]) };
                using var f = new Fixture(Ready, t3);
                f.Vm.AutoRelaunch = false;
                f.Installer.Result = new(true, "完成", Target.Version);
                f.Checker.Handler = count => Task.FromResult(count <= 2 ? Ready : UpdateCheckService.Evaluate(Target, [Target], Now));
                await f.Vm.RefreshCommand.ExecuteAsync(null);
                await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(t3.ResetCalls == 1 && f.Vm.StatusTitle == "Codex 更新成功" && f.Vm.LastInstallMessage.Contains("T3 Code"),
                    "Verified update with AutoRelaunch=false skipped T3 reset");
            });
            await Check("unchanged auth (stale=0) skips T3 prompt and reset", async () =>
            {
                var t3 = new FakeT3Resetter { StaleCount = 0 };
                using var f = new Fixture(Ready, t3);
                f.Processes.Running = false;
                f.Installer.Result = new(true, "完成", Target.Version);
                f.Checker.Handler = count => Task.FromResult(count <= 2 ? Ready : UpdateCheckService.Evaluate(Target, [Target], Now));
                await f.Vm.RefreshCommand.ExecuteAsync(null);
                await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Confirmations == 0 && t3.ResetCalls == 0, "Unchanged auth prompted or called T3 reset");
            });
            await Check("desktop not running with stale T3 confirms once without authorizing desktop shutdown", async () =>
            {
                var t3 = new FakeT3Resetter { StaleCount = 1, Outcome = new(true, 1, [403]) };
                using var f = new Fixture(Ready, t3);
                f.Processes.Running = false;
                f.Installer.Result = new(true, "完成", Target.Version);
                f.Checker.Handler = count => Task.FromResult(count <= 2 ? Ready : UpdateCheckService.Evaluate(Target, [Target], Now));
                await f.Vm.RefreshCommand.ExecuteAsync(null);
                await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Confirmations == 1 && f.Installer.Calls == 1 && !f.Installer.CloseConfirmed && t3.ResetCalls == 1,
                    "T3-only update confirmation or close authorization boundary failed");
            });
            await Check("cancelled or failed update does not reset T3", async () =>
            {
                var t3 = new FakeT3Resetter { StaleCount = 1 };
                using var cancelled = new Fixture(Ready, t3) { Confirm = false };
                await cancelled.Vm.RefreshCommand.ExecuteAsync(null);
                await cancelled.Vm.InstallCommand.ExecuteAsync(null);
                Assert(t3.ResetCalls == 0, "Cancelled update reset T3");

                using var failed = new Fixture(Ready, t3);
                await failed.Vm.RefreshCommand.ExecuteAsync(null);
                await failed.Vm.InstallCommand.ExecuteAsync(null);
                Assert(t3.ResetCalls == 0, "Failed update reset T3");

                using var readbackMismatch = new Fixture(Ready, t3);
                readbackMismatch.Installer.Result = new(true, "完成", Target.Version);
                await readbackMismatch.Vm.RefreshCommand.ExecuteAsync(null);
                await readbackMismatch.Vm.InstallCommand.ExecuteAsync(null);
                Assert(t3.ResetCalls == 0, "Unverified readback reset T3");
            });
            await Check("T3 reset failure keeps verified update success and reports warning", async () =>
            {
                var t3 = new FakeT3Resetter { StaleCount = 1, Outcome = new(false, 1, [], Warning: "fixture T3 failure") };
                using var f = new Fixture(Ready, t3);
                f.Installer.Result = new(true, "完成", Target.Version);
                f.Checker.Handler = count => Task.FromResult(count <= 2 ? Ready : UpdateCheckService.Evaluate(Target, [Target], Now));
                await f.Vm.RefreshCommand.ExecuteAsync(null);
                await f.Vm.InstallCommand.ExecuteAsync(null);
                Assert(f.Vm.StatusTitle == "Codex 更新成功" && f.Vm.LastInstallMessage.Contains("fixture T3 failure"),
                    "T3 failure erased verified update success or warning");
            });
            foreach (var scenario in InstallerScriptFixtures.Scenarios)
                await Check("installer script " + scenario, () => InstallerScriptFixtures.RunAsync(scenario));
            Console.WriteLine($"Passed {passed} offline update checks; no real AppX installation, UAC, Codex shutdown, global settings writes or network.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static MemoryStream Archive(int padding, string version, int prefixBytes = 0)
    {
        var data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { name = "openai-codex-electron", version }));
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { files = new Dictionary<string, object>
            { ["package.json"] = new { offset = prefixBytes.ToString(), size = data.Length } }, note = "中文" }));
        var archive = new MemoryStream(); using var writer = new BinaryWriter(archive, Encoding.UTF8, leaveOpen: true);
        writer.Write(4u); writer.Write((uint)(8 + json.Length + padding)); writer.Write((uint)(4 + json.Length + padding));
        writer.Write((uint)json.Length); writer.Write(json); writer.Write(new byte[padding]); writer.Write(new byte[prefixBytes]); writer.Write(data);
        archive.Position = 0; return archive;
    }
    private sealed class FakeCheck : IUpdateCheckService
    {
        public int Calls;
        public required Func<int, Task<UpdateCheckResult>> Handler;
        public Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default) => Handler(++Calls);
    }
    private sealed class FakeInstall : IUpdateInstallLauncher
    {
        public int Calls;
        public bool CloseConfirmed;
        public ElevatedInstallResult Result = new(false, "fixture installation rejected");
        public Task<ElevatedInstallResult> InstallAsync(string target, bool relaunch, string id, bool closeRunningCodexConfirmed, string currentPackageFullName, Action<string>? progress = null, CancellationToken cancellationToken = default)
        { Calls++; CloseConfirmed = closeRunningCodexConfirmed; Assert(Guid.TryParseExact(id, "N", out _), "Invalid operation ID."); return Task.FromResult(Result); }
    }
    private sealed class FakeProcesses : ICodexProcessProvider
    {
        public bool Running = true, Fail, Indeterminate;
        public Task<CodexRuntimeState> IsRunningAsync(CodexPackageInfo package, CancellationToken cancellationToken = default) =>
            Fail ? throw new InvalidOperationException("fixture process lookup failure") : Task.FromResult(Indeterminate ? CodexRuntimeState.Indeterminate : Running ? CodexRuntimeState.Running : CodexRuntimeState.NotRunning);
    }
    private sealed class FakeT3Resetter : IT3CodexSessionResetter
    {
        public int StaleCount;
        public int ResetCalls;
        public T3SessionResetOutcome Outcome = new(true, 0, []);
        public Task<int> CountStaleSessionsAsync(CancellationToken cancellationToken = default) => Task.FromResult(StaleCount);
        public Task<T3SessionResetOutcome> ResetStaleSessionsAsync(CancellationToken cancellationToken = default)
        {
            ResetCalls++;
            return Task.FromResult(Outcome);
        }
    }
    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "codex-update-smoke-" + Guid.NewGuid().ToString("N"));
        public readonly FakeCheck Checker;
        public readonly FakeInstall Installer = new();
        public readonly FakeProcesses Processes = new();
        public readonly MainViewModel Vm;
        public bool Confirm = true;
        public int Confirmations;
        public Fixture(UpdateCheckResult result, IT3CodexSessionResetter? t3Resetter = null)
        {
            Checker = new FakeCheck { Handler = _ => Task.FromResult(result) };
            Vm = new MainViewModel(Checker, Installer, new InstallConfirmationService { ConfirmOverride = (_, _) => { Confirmations++; return Confirm; } }, new UpdateDiagnosticLog(root), Processes, t3Resetter);
        }
        public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
