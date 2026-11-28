using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using CodexUpdateManager.Core.Services;

internal static class InstallerTransportFixtures
{
    public static async Task RunAsync(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-transport-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var log = new UpdateDiagnosticLog(root);
            var operation = log.NewOperation();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (scenario == "large-unicode")
            {
                var script = "# " + new string('汉', 40000) + "\n" +
                    "[pscustomobject]@{Version='26.1002.7124.0';Status='Ok';RelaunchWarning='中文验证'}|ConvertTo-Json -Compress";
                var result = await PrivilegedInstallService.RunPowerShellAsync(script, timeout.Token, log, operation, null);
                Require(result.Success && result.RelaunchWarning == "中文验证", "Large Unicode payload was not preserved.");
            }
            else if (scenario == "post-registration-transport-error")
            {
                // Simulate registration attempted, then a damaged protocol frame. No AppX call is made.
                var script = "$registrationAttempted=$true; [Console]::WriteLine('PHASE64:not-valid-base64'); " +
                    "[pscustomobject]@{Version='26.1002.7124.0';Status='Ok'}|ConvertTo-Json -Compress";
                var result = await PrivilegedInstallService.RunPowerShellAsync(script, timeout.Token, log, operation, null);
                Require(!result.Success && result.OutcomeUnknown, "Transport failure became a known installation failure.");
                Require(File.ReadAllText(log.GetPath(operation)).Contains("installer-transport-failed", StringComparison.Ordinal), "Transport error was not logged.");
            }
            else if (scenario == "cancel-owned-worker")
            {
                var script = "[Console]::WriteLine('PHASE64:'+ [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes('fixture-worker='+$PID))); Start-Sleep -Seconds 30";
                var run = PrivilegedInstallService.RunPowerShellAsync(script, timeout.Token, log, operation, null);
                try
                {
                    Match? match = null;
                    var deadline = Stopwatch.StartNew();
                    while (deadline.Elapsed < TimeSpan.FromSeconds(5))
                    {
                        if (File.Exists(log.GetPath(operation))) match = Regex.Match(File.ReadAllText(log.GetPath(operation)), @"fixture-worker=(\d+)");
                        if (match?.Success == true) break;
                        await Task.Delay(50);
                    }
                    Require(match?.Success == true, "Owned fixture worker did not start.");
                    var processId = int.Parse(match!.Groups[1].Value);
                    timeout.Cancel();
                    var cancelled = false;
                    try { await run; } catch (OperationCanceledException) { cancelled = true; }
                    Require(cancelled, "Cancellation was swallowed.");
                    try
                    {
                        using var process = Process.GetProcessById(processId);
                        Require(process.HasExited, "Owned fixture worker remained running.");
                    }
                    catch (ArgumentException) { /* The owned worker has already disappeared. */ }
                }
                finally
                {
                    timeout.Cancel();
                    try { await run; } catch (OperationCanceledException) { }
                }
            }
            else throw new InvalidOperationException("Unknown transport scenario.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
