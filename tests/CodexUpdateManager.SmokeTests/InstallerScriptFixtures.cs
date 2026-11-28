using System.IO;
using CodexUpdateManager.Core.Models;
using CodexUpdateManager.Core.Services;

internal static class InstallerScriptFixtures
{
    public static readonly string[] Scenarios = ["running-approved", "race-approved", "race-cancelled", "not-running",
        "servicing-ready", "servicing-timeout", "auto-updated", "restarted", "bad-state", "bad-manifest", "changed-identity", "missing-target",
        "callback-missing", "callback-exception", "approval-current-changed", "inaccessible-process", "late-state", "late-manifest", "auto-updated-unhealthy", "late-process",
        "cascaded-exit", "scan-exited", "pid-reused", "live-path-missing", "live-path-changed", "stop-error", "stop-exited",
        "query-denied", "query-empty", "pid-reused-exited", "live-path-changed-exited", "scan-exited-during-path",
        "servicing-staged", "partially-staged", "winrt-partially-staged", "status-read-denied", "status-package-missing",
        "status-identity-mismatch", "status-flags-missing", "status-needs-remediation", "register-rejected",
        "register-in-use-approved", "register-in-use-unapproved", "register-in-use-force-rejected", "force-target-unsupported"];

    public static async Task RunAsync(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-installer-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string currentName = "OpenAI.Codex_26.1002.6548.0_x64__2p2nqsd0c76g0";
            const string targetName = "OpenAI.Codex_26.1002.7124.0_x64__2p2nqsd0c76g0";
            var targetDirectory = Path.Combine(root, "WindowsApps", targetName);
            Directory.CreateDirectory(targetDirectory);
            File.WriteAllText(Path.Combine(targetDirectory, "AppxManifest.xml"),
                $"<Package><Identity Name='OpenAI.Codex' Publisher='{(scenario == "bad-manifest" ? "CN=other" : "CN=OpenAI")}' Version='26.1002.7124.0' ProcessorArchitecture='x64'/></Package>");
            var script = PrivilegedInstallService.BuildInstallScript(targetName, true,
                scenario is "running-approved" or "approval-current-changed" or "register-in-use-approved" or "register-in-use-force-rejected" or "force-target-unsupported",
                scenario == "approval-current-changed" ? "wrong-current" : currentName);
            var fixture = """
                $ErrorActionPreference='Stop'
                $env:CODEX_FIXTURE_ROOT='{{FIXTURE_ROOT}}'
                $env:CODEX_FIXTURE_MODE='{{FIXTURE_MODE}}'
                [Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false)
                $env:ProgramW6432=$env:CODEX_FIXTURE_ROOT
                $script:mode=$env:CODEX_FIXTURE_MODE
                $script:running=$script:mode -notin @('not-running','register-in-use-approved','register-in-use-unapproved','register-in-use-force-rejected','force-target-unsupported')
                $script:closed=$false
                $script:slept=$false
                $script:registered=$false
                $script:allQueries=0
                $script:processQueries=0
                $script:clock=[datetime]'2026-10-08T00:00:00'
                $script:deploymentBusy=$script:mode -in @('servicing-ready','servicing-timeout','restarted')
                $script:current=[pscustomobject]@{ Name='OpenAI.Codex'; Version='26.1002.6548.0'; PackageFullName='CURRENT_NAME'; PackageFamilyName='OpenAI.Codex_2p2nqsd0c76g0'; Architecture='X64'; Publisher='CN=OpenAI'; SignatureKind='Store'; Status='Ok'; InstallLocation=(Join-Path $env:CODEX_FIXTURE_ROOT 'WindowsApps\CURRENT_NAME') }
                $script:target=[pscustomobject]@{ Name='OpenAI.Codex'; Version='26.1002.7124.0'; PackageFullName='TARGET_NAME'; PackageFamilyName='OpenAI.Codex_2p2nqsd0c76g0'; Architecture='X64'; Publisher='CN=OpenAI'; SignatureKind='Store'; Status='Ok'; InstallLocation=(Join-Path $env:CODEX_FIXTURE_ROOT 'WindowsApps\TARGET_NAME') }
                $script:target | Add-Member -NotePropertyName IsPartiallyStaged -NotePropertyValue ($script:mode -eq 'partially-staged')
                $script:childA=[pscustomobject]@{ Id=101; Path=(Join-Path $script:current.InstallLocation 'app\ChatGPT.exe'); ProcessName='ChatGPT'; StartTime=[datetime]'2026-10-08T00:00:00'; HasExited=$false }
                $script:childB=[pscustomobject]@{ Id=102; Path=$script:childA.Path; ProcessName='ChatGPT'; StartTime=$script:childA.StartTime; HasExited=$false }
                $script:main=[pscustomobject]@{ Id=103; Path=$script:childA.Path; ProcessName='ChatGPT'; StartTime=$script:childA.StartTime; HasExited=$false }
                if ($script:mode -eq 'scan-exited-during-path') {
                    $script:childB | Add-Member -MemberType ScriptProperty -Name Path -Value { $this.HasExited=$true; return $null } -Force
                }
                if ($script:mode -in @('servicing-ready','servicing-timeout','restarted','servicing-staged','register-rejected')) { $script:target.Status='Servicing' }
                if ($script:mode -eq 'bad-state') { $script:target.Status='DeploymentInProgress' }
                function Record([string]$action) { [IO.File]::AppendAllText((Join-Path $env:CODEX_FIXTURE_ROOT 'actions.txt'),$action+[Environment]::NewLine) }
                function Get-AppxPackage {
                    param([switch]$AllUsers,[string]$Name)
                    if ($AllUsers) {
                        $script:allQueries++
                        if ($script:mode -eq 'late-state' -and $script:allQueries -ge 3) { $script:target.Status='Servicing'; $script:deploymentBusy=$true }
                        if ($script:mode -eq 'late-manifest' -and $script:allQueries -ge 3) { [IO.File]::WriteAllText((Join-Path $script:target.InstallLocation 'AppxManifest.xml'),'<Package/>') }
                        if ($script:closed -and $script:mode -eq 'missing-target') { return $script:current }
                        if ($script:closed -and $script:mode -eq 'changed-identity') { $script:target.Publisher='CN=other' }
                        $script:current; $script:target.PSObject.Copy()
                    } else {
                        if ($script:closed -and $script:mode -eq 'auto-updated-unhealthy') { $script:target.Status='Servicing'; $script:target.PSObject.Copy() }
                        elseif ($script:registered -or ($script:closed -and $script:mode -eq 'auto-updated')) { $script:target.PSObject.Copy() } else { $script:current }
                    }
                }
                function New-Object {
                    param([string]$TypeName,[object[]]$ArgumentList)
                    if ($TypeName -notlike 'Windows.Management.Deployment.PackageManager*') {
                        return Microsoft.PowerShell.Utility\New-Object -TypeName $TypeName -ArgumentList $ArgumentList
                    }
                    $manager=[pscustomobject]@{}
                    $manager | Add-Member -MemberType ScriptMethod -Name FindPackage -Value {
                        param([string]$FullName)
                        if ($FullName -ne $script:target.PackageFullName) { throw 'Unexpected status identity query.' }
                        if ($script:mode -eq 'status-read-denied') { throw 'fixture status query access denied' }
                        if ($script:mode -eq 'status-package-missing') { return $null }
                        $status=[pscustomobject]@{ DeploymentInProgress=$script:deploymentBusy; IsPartiallyStaged=($script:mode -eq 'winrt-partially-staged'); NeedsRemediation=($script:mode -eq 'status-needs-remediation'); NotAvailable=$false; Servicing=($script:target.Status -eq 'Servicing') }
                        if ($script:mode -eq 'status-flags-missing') { $status.PSObject.Properties.Remove('DeploymentInProgress') }
                        $identity=if($script:mode -eq 'status-identity-mismatch'){'wrong-package'}else{$FullName}
                        [pscustomobject]@{Id=[pscustomobject]@{FullName=$identity};InstalledLocation=[pscustomobject]@{Path=$script:target.InstallLocation};Status=$status}
                    }
                    return $manager
                }
                function Get-Process {
                    param([int]$Id,[string]$ErrorAction)
                    $script:processQueries++
                    if ($Id) {
                        if ($script:mode -eq 'query-denied') { throw 'fixture process query access denied' }
                        if ($script:mode -eq 'query-empty') { return }
                        if (-not $script:running) {
                            throw [Management.Automation.ErrorRecord]::new([ArgumentException]::new('fixture PID missing'),'NoProcessFoundForGivenId,Microsoft.PowerShell.Commands.GetProcessCommand',[Management.Automation.ErrorCategory]::ObjectNotFound,$Id)
                        }
                        $live=@($script:childA,$script:childB,$script:main | Where-Object { $_.Id -eq $Id -and -not $_.HasExited })
                        if ($live.Count -eq 0) {
                            throw [Management.Automation.ErrorRecord]::new([ArgumentException]::new('fixture PID missing'),'NoProcessFoundForGivenId,Microsoft.PowerShell.Commands.GetProcessCommand',[Management.Automation.ErrorCategory]::ObjectNotFound,$Id)
                        }
                        $live=$live[0]
                        if ($script:mode -eq 'pid-reused') { $live=$live.PSObject.Copy(); $live.StartTime=$live.StartTime.AddSeconds(1) }
                        if ($script:mode -eq 'live-path-missing') { $live=$live.PSObject.Copy(); $live.Path=$null }
                        if ($script:mode -eq 'live-path-changed') { $live=$live.PSObject.Copy(); $live.Path=(Join-Path $env:CODEX_FIXTURE_ROOT 'external\ChatGPT.exe') }
                        if ($script:mode -eq 'pid-reused-exited') {
                            $live=$live.PSObject.Copy()
                            $live | Add-Member -MemberType ScriptProperty -Name StartTime -Value { $this.HasExited=$true; return [datetime]'2026-10-08T00:00:01' } -Force
                        }
                        if ($script:mode -eq 'live-path-changed-exited') {
                            $live=$live.PSObject.Copy()
                            $live | Add-Member -MemberType ScriptProperty -Name Path -Value { $this.HasExited=$true; return (Join-Path $env:CODEX_FIXTURE_ROOT 'external\ChatGPT.exe') } -Force
                        }
                        return $live
                    }
                    if ($script:mode -eq 'late-process' -and $script:processQueries -eq 1) { return }
                    if ($script:mode -eq 'inaccessible-process') { [pscustomobject]@{ Id=101; Path=$null; ProcessName='ChatGPT'; HasExited=$false }; return }
                    if ($script:mode -eq 'scan-exited') { [pscustomobject]@{ Id=102; Path=$null; ProcessName='ChatGPT'; HasExited=$true } }
                    if ($script:mode -eq 'scan-exited-during-path') { $script:childB }
                    if ($script:running) {
                        if (-not $script:childA.HasExited) { $script:childA }
                        if ($script:mode -eq 'cascaded-exit') {
                            if (-not $script:childB.HasExited) { $script:childB }
                            if (-not $script:main.HasExited) { $script:main }
                        }
                    }
                    [pscustomobject]@{ Id=202; Path=(Join-Path $env:CODEX_FIXTURE_ROOT 'CodexLocalPatch\codex.exe') }
                }
                function Stop-Process {
                    param($InputObject,[switch]$Force,[string]$ErrorAction)
                    if ($InputObject.Id -notin @(101,103)) { throw 'Fixture tried to close an unrelated or exited process.' }
                    if ($script:mode -eq 'stop-error') { throw 'fixture access denied' }
                    Record ('close:'+$InputObject.Id); $script:closed=$true
                    if ($script:mode -eq 'cascaded-exit' -and $InputObject.Id -eq 101) {
                        $script:childA.HasExited=$true; $script:childA.Path=$null
                        $script:childB.HasExited=$true; $script:childB.Path=$null
                        return
                    }
                    $script:running=$false; $InputObject.HasExited=$true; $InputObject.Path=$null
                    if ($script:mode -eq 'stop-exited') { throw 'fixture process exited during stop' }
                }
                function Start-Sleep {
                    param([int]$Milliseconds)
                    $script:slept=$true
                    if ($script:mode -in @('servicing-ready','restarted')) { $script:target.Status='Ok'; $script:deploymentBusy=$false }
                    if ($script:mode -eq 'restarted') {
                        $script:running=$true; $script:childA=$script:childA.PSObject.Copy()
                        $script:childA.HasExited=$false; $script:childA.StartTime=$script:childA.StartTime.AddSeconds(1)
                        $script:childA.Path=(Join-Path $script:current.InstallLocation 'app\ChatGPT.exe')
                    }
                    Record 'wait'
                }
                function Get-Date { $script:clock=$script:clock.AddSeconds(10); $script:clock }
                function Invoke-Register([string]$Register,[bool]$ForceTargetShutdown) {
                    if ($script:target.Status -notin @('Ok','Servicing') -or $script:deploymentBusy -or $script:target.IsPartiallyStaged -or $script:mode -eq 'winrt-partially-staged' -or $script:running) { throw 'Unsafe registration in fixture.' }
                    if ($Register -ne (Join-Path $script:target.InstallLocation 'AppxManifest.xml')) { throw 'Unexpected manifest.' }
                    Record 'register'
                    if ($ForceTargetShutdown) { Record 'register-force' }
                    if ($script:mode -in @('register-rejected','register-in-use-unapproved','register-in-use-force-rejected')) {
                        $code=if ($script:mode -eq 'register-rejected') { '0x80073CF9' } else { '0x80073D02' }
                        $activity=if ($script:mode -eq 'register-rejected') { 'fixture-deployment-activity' } else { 'fixture-in-use-activity' }
                        $errorRecord=[Management.Automation.ErrorRecord]::new([InvalidOperationException]::new('Deployment failed with HRESULT: ' + $code + ' (fixture)'),('fixture-AppxDeploymentError' + $code),[Management.Automation.ErrorCategory]::InvalidOperation,$Register)
                        $errorRecord.ErrorDetails=[Management.Automation.ErrorDetails]::new('[ActivityId] ' + $activity)
                        throw $errorRecord
                    }
                    $script:registered=$true; $script:target.Status='Ok'
                }
                # Windows still treating the old package as active is independent of the directory scan.
                # Without the switch in the command's parameters the production script must fall back.
                if ($script:mode -eq 'force-target-unsupported') {
                    function Add-AppxPackage {
                        param([string]$Register,[switch]$DisableDevelopmentMode,[string]$ErrorAction)
                        Invoke-Register $Register $false
                    }
                } else {
                    function Add-AppxPackage {
                        param([string]$Register,[switch]$DisableDevelopmentMode,[switch]$ForceTargetApplicationShutdown,[string]$ErrorAction)
                        Invoke-Register $Register ([bool]$ForceTargetApplicationShutdown)
                    }
                }
                function Start-Process {
                    param([string]$FilePath,[string]$ArgumentList,[string]$ErrorAction)
                    if ($FilePath -ne 'explorer.exe') { throw 'Unexpected child launch.' }
                    Record 'relaunch'
                }
                # Check command resolution before executing the production script. All effects stay in these fixtures.
                foreach ($command in @('Get-AppxPackage','Get-Process','Stop-Process','Add-AppxPackage','Start-Process','Start-Sleep','Get-Date','New-Object')) {
                    if ((Get-Command $command).CommandType -ne 'Function') { throw ('Fixture interception missing: '+$command) }
                }
                """;
            fixture = fixture.Replace("CURRENT_NAME", currentName).Replace("TARGET_NAME", targetName)
                .Replace("{{FIXTURE_ROOT}}", root.Replace("'", "''")).Replace("{{FIXTURE_MODE}}", scenario)
                .Replace("$script:", "$script:fixture");
            var confirmations = 0;
            Func<RunningCodexConfirmation, bool>? confirm = scenario == "callback-missing" ? null : request =>
            {
                confirmations++;
                Require(request.CurrentVersion == "26.1002.6548.0" && request.TargetVersion == "26.1002.7124.0", "Confirmation payload mismatch.");
                if (scenario == "callback-exception") throw new InvalidOperationException("fixture confirmation failed");
                return scenario != "race-cancelled";
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var log = new UpdateDiagnosticLog(Path.Combine(root, "logs"));
            var operation = log.NewOperation();
            // Keep the intercepted fixture outside the command line; Windows limits command lines to 32K.
            var fixturePath = Path.Combine(root, "fixture.ps1");
            File.WriteAllText(fixturePath, fixture, new System.Text.UTF8Encoding(true));
            var result = await PrivilegedInstallService.RunPowerShellAsync(". '" + fixturePath.Replace("'", "''") + "'\n" + script, timeout.Token, log, operation, confirm);
            var actionsPath = Path.Combine(root, "actions.txt");
            var actions = File.Exists(actionsPath) ? File.ReadAllLines(actionsPath) : [];
            var statusFailureBeforeClose = scenario is "status-read-denied" or "status-package-missing" or "status-identity-mismatch" or "status-flags-missing" or "status-needs-remediation";
            var expectedConfirmations = statusFailureBeforeClose || scenario is "running-approved" or "not-running" or "bad-state" or "bad-manifest" or "inaccessible-process" or "callback-missing" or "late-process"
                or "register-in-use-approved" or "register-in-use-unapproved" or "register-in-use-force-rejected" or "force-target-unsupported" ? 0 : 1;
            Require(confirmations == expectedConfirmations, "Wrong backend confirmation count.");
            var expectedSuccess = scenario is "running-approved" or "race-approved" or "not-running" or "servicing-ready" or "auto-updated" or "approval-current-changed" or "cascaded-exit" or "scan-exited" or "stop-exited" or "scan-exited-during-path" or "servicing-staged"
                or "register-in-use-approved" or "force-target-unsupported";
            Require(result.Success == expectedSuccess, "Wrong result: " + result.Message);
            Require(result.Cancelled == (scenario is "race-cancelled" or "callback-missing" or "callback-exception") &&
                result.OutcomeUnknown == (scenario is "register-rejected" or "register-in-use-unapproved" or "register-in-use-force-rejected"), "Wrong cancellation/known outcome.");
            var expectedClose = !statusFailureBeforeClose && scenario is not ("not-running" or "race-cancelled" or "bad-state" or "bad-manifest" or "callback-missing" or "callback-exception" or "inaccessible-process" or "late-process" or "pid-reused" or "live-path-missing" or "live-path-changed" or "stop-error" or "query-denied" or "query-empty" or "pid-reused-exited" or "live-path-changed-exited"
                or "register-in-use-approved" or "register-in-use-unapproved" or "register-in-use-force-rejected" or "force-target-unsupported");
            Require(actions.Count(action => action == "close:101") == (expectedClose ? 1 : 0), "Wrong closure count.");
            var expectedRegistration = (expectedSuccess && scenario != "auto-updated") || scenario is "register-rejected" or "register-in-use-unapproved" or "register-in-use-force-rejected";
            Require(actions.Count(action => action == "register") == (expectedRegistration ? 1 : 0), "Wrong registration count.");
            Require(actions.Contains("relaunch") == expectedSuccess, "Wrong relaunch result.");
            if (scenario == "cascaded-exit") Require(actions.Contains("close:103") && !actions.Contains("close:102"), "Did not skip exited sibling and close main process.");
            if (scenario is "servicing-ready" or "servicing-timeout") Require(actions.Contains("wait"), "Servicing did not wait.");
            if (scenario == "servicing-staged") Require(!actions.Contains("wait"), "Persistent Servicing without a deployment should not wait for Ok.");
            if (scenario is "register-in-use-approved" or "register-in-use-force-rejected")
                Require(actions.Count(action => action == "register-force") == 1, "Approved in-use registration did not authorize the target-package close.");
            if (scenario is "register-in-use-unapproved" or "force-target-unsupported")
                Require(actions.Count(action => action == "register-force") == 0, "Registration forced a close without approval or without the parameter.");
            if (scenario is "register-in-use-unapproved" or "register-in-use-force-rejected")
            {
                Require(result.Message.Contains("0x80073D02", StringComparison.Ordinal), "In-use rejection lost the actual deployment error.");
                var inUseDiagnostics = File.ReadAllText(log.GetPath(operation));
                Require(inUseDiagnostics.Contains("fixture-in-use-activity", StringComparison.Ordinal), "In-use ActivityId was lost from the diagnostics.");
            }
            if (scenario == "register-rejected")
            {
                Require(result.Message.Contains("0x80073CF9", StringComparison.Ordinal), "Actual deployment error was lost.");
                var diagnostics = File.ReadAllText(log.GetPath(operation));
                Require(diagnostics.Contains("fixture-deployment-activity", StringComparison.Ordinal) && diagnostics.Contains("fixture-AppxDeploymentError", StringComparison.Ordinal), "AppX diagnostic details were lost.");
            }
            if (expectedClose && expectedSuccess && scenario != "auto-updated")
                Require(Array.IndexOf(actions, "close:101") < Array.IndexOf(actions, "register"), "Registered before close.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
