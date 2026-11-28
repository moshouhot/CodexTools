using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodexUpdateManager.Core.Models;

namespace CodexUpdateManager.Core.Services;

public sealed class PrivilegedInstallService
{
    private const string PackageName = "OpenAI.Codex";

    public async Task<ElevatedInstallResult> InstallAsync(
        string targetPackageFullName,
        bool relaunch,
        CancellationToken cancellationToken = default,
        UpdateDiagnosticLog? diagnosticLog = null,
        string? operationId = null,
        bool closeRunningCodexConfirmed = false,
        string? confirmedCurrentPackageFullName = null,
        Func<RunningCodexConfirmation, bool>? confirmRunningCodex = null)
    {
        var log = diagnosticLog ?? new UpdateDiagnosticLog();
        operationId ??= log.NewOperation();
        if (string.IsNullOrWhiteSpace(targetPackageFullName) ||
            !targetPackageFullName.StartsWith(PackageName + "_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("目标更新包身份无效。");
        }

        var script = BuildInstallScript(targetPackageFullName, relaunch, closeRunningCodexConfirmed, confirmedCurrentPackageFullName);
        return await RunPowerShellAsync(script, cancellationToken, log, operationId, confirmRunningCodex).ConfigureAwait(false);
    }

    public static string BuildInstallScript(string targetPackageFullName, bool relaunch, bool closeRunningCodexConfirmed, string? confirmedCurrentPackageFullName = null)
    {
        var targetLiteral = PowerShellLiteral(targetPackageFullName);
        var relaunchLiteral = relaunch ? "$true" : "$false";
        var closeConfirmedLiteral = closeRunningCodexConfirmed ? "$true" : "$false";
        var confirmedCurrentLiteral = PowerShellLiteral(confirmedCurrentPackageFullName ?? "");
        var script = $$"""
            $ErrorActionPreference='Stop'
            [Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false)
            function Write-Stage([string]$message) {
                [Console]::WriteLine('PHASE64:' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($message)))
            }
            Write-Stage '校验当前安装和目标包'

            $current=@(Get-AppxPackage -Name OpenAI.Codex)
            if ($current.Count -ne 1) { throw '当前用户没有唯一的 OpenAI.Codex 安装，已停止。' }
            $current=$current[0]

            $all=@(Get-AppxPackage -AllUsers -Name OpenAI.Codex)
            $target=@($all | Where-Object { $_.PackageFullName -eq {{targetLiteral}} })
            if ($target.Count -ne 1) { throw '目标更新包已不存在或状态已变化，请重新检查。' }
            $target=$target[0]
            Write-Stage ('目标实时状态：' + $target.Status.ToString())

            if ($target.Name -ne 'OpenAI.Codex' -or
                $target.PackageFamilyName -ne $current.PackageFamilyName -or
                $target.Architecture -ne $current.Architecture -or
                $target.Publisher -ne $current.Publisher -or
                $target.SignatureKind.ToString() -ne 'Store' -or
                [version]$target.Version -le [version]$current.Version) {
                throw '目标程序包身份、签名、架构或版本校验失败。'
            }
            if ($target.Status.ToString() -notin @('Ok','Servicing')) {
                throw ('目标更新包无法继续更新（状态：' + $target.Status.ToString() + '）。尚未关闭 Codex。')
            }

            $nativeProgramFiles=$env:ProgramW6432
            if ([string]::IsNullOrWhiteSpace($nativeProgramFiles)) { $nativeProgramFiles=$env:ProgramFiles }
            $windowsApps=[IO.Path]::GetFullPath((Join-Path $nativeProgramFiles 'WindowsApps')).TrimEnd('\')
            $currentLocation=[IO.Path]::GetFullPath([string]$current.InstallLocation).TrimEnd('\')
            if ($current.Name -ne 'OpenAI.Codex' -or $current.SignatureKind.ToString() -ne 'Store' -or
                [IO.Directory]::GetParent($currentLocation).FullName.TrimEnd('\') -ne $windowsApps -or
                (Split-Path $currentLocation -Leaf) -ne $current.PackageFullName) { throw '当前包身份或目录无法核实，未关闭 Codex。' }
            $location=[IO.Path]::GetFullPath([string]$target.InstallLocation).TrimEnd('\')
            $parent=[IO.Directory]::GetParent($location).FullName.TrimEnd('\')
            if ($parent -ne $windowsApps -or (Split-Path $location -Leaf) -ne $target.PackageFullName) {
                throw '目标不在系统登记的 WindowsApps 程序包目录中。'
            }

            $manifest=Join-Path $location 'AppxManifest.xml'
            function Assert-TargetManifest {
                [xml]$manifestXml=Get-Content -LiteralPath $manifest -Raw -Encoding UTF8
                $identity=$manifestXml.Package.Identity
                if ($null -eq $identity -or
                    [string]$identity.Name -ne 'OpenAI.Codex' -or
                    [string]$identity.Publisher -ne [string]$target.Publisher -or
                    [string]$identity.Version -ne [string]$target.Version -or
                    ([string]$identity.ProcessorArchitecture).ToLowerInvariant() -ne ([string]$target.Architecture).ToLowerInvariant()) {
                    throw '目标清单与系统登记信息不一致。'
                }
            }
            Assert-TargetManifest
            Write-Stage '目录、清单、签名及版本校验通过'

            $deploymentManager=New-Object -TypeName 'Windows.Management.Deployment.PackageManager, Windows.Management.Deployment, ContentType=WindowsRuntime'
            function Test-TargetDeploymentBusy($candidate) {
                if ($candidate.Status.ToString() -notin @('Ok','Servicing')) { throw ('注册前目标包状态发生变化：' + $candidate.Status.ToString()) }
                $package=$deploymentManager.FindPackage($candidate.PackageFullName)
                if (-not $package -or $package.Id.FullName -ne $candidate.PackageFullName -or
                    $package.InstalledLocation.Path -ne $candidate.InstallLocation) { throw '目标包的实时部署身份无法核实，已停止。' }
                $state=$package.Status
                foreach ($flag in @('DeploymentInProgress','IsPartiallyStaged','NeedsRemediation','NotAvailable')) {
                    if ($state.$flag -isnot [bool]) { throw ('目标包实时状态无法核实：' + $flag) }
                }
                if ($candidate.IsPartiallyStaged -isnot [bool]) { throw '目标包暂存完整性无法核实。' }
                if ($state.NeedsRemediation -or $state.NotAvailable) { throw '目标包需要修复或当前不可用，已停止。' }
                $partial=$candidate.IsPartiallyStaged -or $state.IsPartiallyStaged
                Write-Stage ('目标部署状态：Status=' + $candidate.Status.ToString() + '; DeploymentInProgress=' + $state.DeploymentInProgress + '; IsPartiallyStaged=' + $partial)
                return $state.DeploymentInProgress -or $partial
            }
            Test-TargetDeploymentBusy $target | Out-Null

            $root=$currentLocation + '\'
            function HasExited($process) {
                try { return $process.HasExited }
                catch { return $false }
            }
            function PackageProcesses {
                foreach ($p in @(Get-Process)) {
                    try {
                        if (HasExited $p) { continue }
                        try { $processPath=$p.Path }
                        catch {
                            if (HasExited $p) { continue }
                            if ($p.ProcessName -in @('ChatGPT','Codex')) { throw ('无法核实 Codex 进程路径，PID：' + $p.Id) }
                            continue
                        }
                        if (-not $processPath -and $p.ProcessName -in @('ChatGPT','Codex')) {
                            if (HasExited $p) { continue }
                            throw ('无法核实 Codex 进程路径，PID：' + $p.Id)
                        }
                        if ($processPath -and $processPath.StartsWith($root,[System.StringComparison]::OrdinalIgnoreCase)) {
                            try { $startedTicks=$p.StartTime.ToUniversalTime().Ticks }
                            catch {
                                if (HasExited $p) { continue }
                                throw ('无法核实 Codex 进程启动时间，PID：' + $p.Id)
                            }
                            [pscustomobject]@{ Id=$p.Id; StartedTicks=$startedTicks; Path=$processPath }
                        }
                    } finally {
                        if ($p -is [Diagnostics.Process]) { $p.Dispose() }
                    }
                }
            }
            function Assert-LiveTarget($candidate) {
                if ($candidate.Name -ne $target.Name -or $candidate.PackageFullName -ne $target.PackageFullName -or
                    $candidate.PackageFamilyName -ne $target.PackageFamilyName -or $candidate.Publisher -ne $target.Publisher -or
                    $candidate.Architecture -ne $target.Architecture -or $candidate.SignatureKind.ToString() -ne 'Store' -or
                    $candidate.InstallLocation -ne $target.InstallLocation -or [version]$candidate.Version -ne [version]$target.Version) {
                    throw '注册前目标包身份发生变化，已停止。'
                }
            }

            $running=@(PackageProcesses)
            $closeApproved={{closeConfirmedLiteral}} -and $current.PackageFullName -eq {{confirmedCurrentLiteral}}
            if ($running.Count -gt 0 -and -not $closeApproved) {
                Write-Stage '检测到 Codex 正在运行，等待退出确认'
                $request=[pscustomobject]@{ CurrentVersion=$current.Version.ToString(); TargetVersion=$target.Version.ToString(); CurrentLocation=$current.InstallLocation; TargetLocation=$target.InstallLocation } | ConvertTo-Json -Compress
                [Console]::WriteLine('CONFIRM64:' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($request)))
                if ([Console]::ReadLine() -ne '1') {
                    [Console]::WriteLine('CANCEL64:' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes('已取消更新，未关闭 Codex，未执行注册。')))
                    exit 1
                }
                $closeApproved=$true
            }
            # Take new PID/start-time snapshots after confirmation; children may exit while closing siblings.
            $running=@(PackageProcesses)
            if ($running.Count -gt 0 -and -not $closeApproved) { throw 'Codex 在检测后启动，尚未获得退出确认。未关闭或注册，请重新点击更新。' }
            Write-Stage ('关闭当前包目录内的进程，PID：' + (($running | ForEach-Object Id) -join ','))
            foreach ($p in $running) {
                $live=$null
                try {
                    try { $live=Get-Process -Id $p.Id -ErrorAction Stop }
                    catch {
                        if ($_.CategoryInfo.Category -eq [Management.Automation.ErrorCategory]::ObjectNotFound -and
                            $_.FullyQualifiedErrorId.StartsWith('NoProcessFoundForGivenId,',[StringComparison]::Ordinal)) {
                            Write-Stage ('进程已不存在，跳过 PID：' + $p.Id)
                            continue
                        }
                        throw ('查询 Codex 进程失败，PID：' + $p.Id + '；' + $_.Exception.Message)
                    }
                    if (-not $live) { throw ('进程查询未返回可核实结果，PID：' + $p.Id) }
                    if (HasExited $live) {
                        Write-Stage ('进程已退出，跳过 PID：' + $p.Id)
                        continue
                    }
                    try { $liveTicks=$live.StartTime.ToUniversalTime().Ticks }
                    catch {
                        if (HasExited $live) { Write-Stage ('核实期间进程已退出，跳过 PID：' + $p.Id); continue }
                        throw ('进程启动时间无法核实，PID：' + $p.Id + '；' + $_.Exception.Message)
                    }
                    if ($liveTicks -ne $p.StartedTicks) { throw ('PID 已被新的进程复用，未执行关闭，PID：' + $p.Id) }
                    try { $livePath=$live.Path }
                    catch {
                        if (HasExited $live) { Write-Stage ('核实期间进程已退出，跳过 PID：' + $p.Id); continue }
                        throw ('进程路径无法核实，PID：' + $p.Id + '；' + $_.Exception.Message)
                    }
                    if (-not $livePath -and (HasExited $live)) {
                        Write-Stage ('进程已退出，跳过 PID：' + $p.Id)
                        continue
                    }
                    if (-not $livePath) { throw ('仍存活的进程路径无法核实，未执行关闭，PID：' + $p.Id) }
                    if (-not $livePath.StartsWith($root,[System.StringComparison]::OrdinalIgnoreCase) -or $livePath -ne $p.Path) {
                        throw ('进程路径发生变化，未执行关闭，PID：' + $p.Id)
                    }
                    Write-Stage ('请求结束已核实进程，PID：' + $p.Id)
                    try { Stop-Process -InputObject $live -Force -ErrorAction Stop }
                    catch {
                        $closeError=[string]$_.Exception.Message
                        if (HasExited $live) {
                            Write-Stage ('关闭期间进程已退出，跳过 PID：' + $p.Id)
                            continue
                        }
                        throw ('关闭 Codex 进程失败，PID：' + $p.Id + '；' + $closeError)
                    }
                } finally {
                    if ($live -is [Diagnostics.Process]) { $live.Dispose() }
                }
            }
            $deadline=(Get-Date).AddSeconds(20)
            while (@(PackageProcesses).Count -gt 0 -and (Get-Date) -lt $deadline) {
                Start-Sleep -Milliseconds 500
            }
            if (@(PackageProcesses).Count -gt 0) { throw ('Codex 进程仍在运行，已停止安装。PID：' + (((PackageProcesses) | ForEach-Object Id) -join ',')) }
            Write-Stage '当前包目录进程已退出，重新核对注册状态'

            $readyDeadline=(Get-Date).AddSeconds(30)
            $systemUpdated=$false
            while ($true) {
                $fresh=@(Get-AppxPackage -Name OpenAI.Codex)
                if ($fresh.Count -ne 1) { throw '关闭后无法确认唯一的 Codex 安装，已停止注册。' }
                if ([version]$fresh[0].Version -ge [version]$target.Version) { $systemUpdated=$true; break }
                $liveTarget=@(Get-AppxPackage -AllUsers -Name OpenAI.Codex | Where-Object PackageFullName -eq {{targetLiteral}})
                if ($liveTarget.Count -ne 1) { throw '注册前目标包已不存在，已停止，请重新检查。' }
                $liveTarget=$liveTarget[0]
                Assert-LiveTarget $liveTarget
                # Servicing alone can persist on a fully staged package. Wait for actual deployment/staging work.
                if (-not (Test-TargetDeploymentBusy $liveTarget)) { break }
                if ((Get-Date) -ge $readyDeadline) { throw '退出 Codex 后等待 30 秒，Windows 部署仍在进行或暂存尚未完整。未执行注册，请稍后重新检查。' }
                Write-Stage '等待 Windows 完成正在进行的部署或暂存'
                Start-Sleep -Milliseconds 1000
            }
            if (-not $systemUpdated) {
                if (@(PackageProcesses).Count -gt 0) { throw 'Codex 在等待期间重新启动，已停止注册。请重新点击更新并确认退出。' }
                $liveTarget=@(Get-AppxPackage -AllUsers -Name OpenAI.Codex | Where-Object PackageFullName -eq {{targetLiteral}})
                if ($liveTarget.Count -ne 1) { throw '注册前目标包已变化，已停止。' }
                Assert-LiveTarget $liveTarget[0]
                if (Test-TargetDeploymentBusy $liveTarget[0]) { throw '注册前 Windows 又开始部署或暂存尚未完整，已停止。' }
                Assert-TargetManifest
                Write-Stage ('目标已完整暂存且未正在部署，开始 AppX 注册；Status=' + $liveTarget[0].Status.ToString())
                $registrationAttempted=$true
                # Windows decides package activity from the AppX/AppModel runtime, not from the
                # executable-path scan above; that scan finding nothing does not prove the package has
                # no active application. Only the confirmation obtained for this operation authorizes
                # closing what Windows still counts as the affected application.
                $forceTargetShutdown=$false
                if ($closeApproved) {
                    $forceTargetShutdown=@(((Get-Command -Name Add-AppxPackage -ErrorAction Stop).Parameters).Keys) -contains 'ForceTargetApplicationShutdown'
                }
                try {
                    if ($forceTargetShutdown) {
                        Write-Stage '已获得本次退出确认，注册时允许 Windows 关闭与目标包关联的应用'
                        Add-AppxPackage -Register $manifest -DisableDevelopmentMode -ForceTargetApplicationShutdown -ErrorAction Stop | Out-Null
                    } else {
                        if ($closeApproved) { Write-Stage '本机 Windows PowerShell 不支持目标包关闭选项，本次使用普通注册' }
                        Add-AppxPackage -Register $manifest -DisableDevelopmentMode -ErrorAction Stop | Out-Null
                    }
                }
                catch {
                    Write-Stage ('AppX 注册错误：' + $_.FullyQualifiedErrorId + '; ' + $_.Exception.Message + '; ' + $_.ErrorDetails.Message)
                    if ($_.Exception.Message -match '0x80073D02') { Write-Stage 'Windows 仍报告有应用阻止更新（0x80073D02）。本次未自动重试，也未关闭未经确认的进程。' }
                    try {
                        $afterError=@(Get-AppxPackage -Name OpenAI.Codex)
                        Write-Stage ('注册异常后实际安装：' + (($afterError | ForEach-Object { $_.PackageFullName + '; Status=' + $_.Status.ToString() }) -join ' | '))
                    } catch { Write-Stage ('注册异常后读回失败：' + $_.Exception.Message) }
                    throw
                }
            } else { Write-Stage '系统已完成目标更新，跳过重复注册' }

            Write-Stage '读回实际安装版本与状态'
            $installed=@(Get-AppxPackage -Name OpenAI.Codex)
            if ($installed.Count -ne 1) { throw '更新后无法确认唯一的 Codex 安装。' }
            $installed=$installed[0]
            if ([version]$installed.Version -lt [version]$target.Version -or $installed.Status.ToString() -ne 'Ok' -or
                $installed.Name -ne $target.Name -or $installed.PackageFamilyName -ne $target.PackageFamilyName -or
                $installed.Publisher -ne $target.Publisher -or $installed.Architecture -ne $target.Architecture -or
                $installed.SignatureKind.ToString() -ne 'Store') {
                throw '注册命令完成后，实际安装版本、状态或身份未通过校验。'
            }

            $relaunchWarning=$null
            if ({{relaunchLiteral}}) {
                Write-Stage '请求重新打开 Codex'
                $appId=$installed.PackageFamilyName + '!App'
                try { Start-Process explorer.exe -ArgumentList ('shell:AppsFolder\' + $appId) -ErrorAction Stop }
                catch {
                    $relaunchWarning=[string]$_.Exception.Message
                    Write-Stage ('更新已安装，但重新打开失败：' + $relaunchWarning)
                }
            }

            [pscustomobject]@{ Version=$installed.Version.ToString(); Status=$installed.Status.ToString(); RelaunchWarning=$relaunchWarning } |
                ConvertTo-Json -Compress
            """;

        return script;
    }

    internal static async Task<ElevatedInstallResult> RunPowerShellAsync(string script, CancellationToken cancellationToken, UpdateDiagnosticLog log, string operationId,
        Func<RunningCodexConfirmation, bool>? confirmRunningCodex)
    {
        var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var powershell = Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var prefix = "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false); ";
        var wrapped = prefix + "$registrationAttempted=$false; try {\n" + script + "\n} catch { " +
                      "$bytes=[Text.Encoding]::Unicode.GetBytes([string]$_.Exception.Message); " +
                      "$marker=if($registrationAttempted){'UNKNOWN64:'}else{'ERR64:'}; " +
                      "[Console]::WriteLine($marker + [Convert]::ToBase64String($bytes)); exit 1 }";
        var processStarted = false;
        try
        {
            // Compress the fixed installer script in memory to fit Windows' 32K command line.
            // No temporary script file; stdin remains reserved for confirmation.
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
                gzip.Write(Encoding.UTF8.GetBytes(wrapped));
            var payload = Convert.ToBase64String(compressed.ToArray());
            var invocation = "$bytes=[Convert]::FromBase64String('" + payload + "'); " +
                "$stream=[IO.Compression.GZipStream]::new([IO.MemoryStream]::new($bytes),[IO.Compression.CompressionMode]::Decompress); " +
                "$reader=[IO.StreamReader]::new($stream,[Text.Encoding]::UTF8); " +
                "try { & ([scriptblock]::Create($reader.ReadToEnd())) } finally { $reader.Dispose() }";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(invocation));
            if (encoded.Length + powershell.Length + 100 >= 32767)
                throw new InvalidOperationException("安装脚本超过 Windows 命令行长度限制，未启动安装进程。");
            cancellationToken.ThrowIfCancellationRequested();

            var startInfo = new ProcessStartInfo
            {
                FileName = powershell,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(encoded);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法启动 Windows PowerShell。 ");
            processStarted = true;
            async Task StopOwnedWorkerAsync()
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await process.WaitForExitAsync(shutdown.Token).ConfigureAwait(false);
                }
                catch (Exception ex) { log.Write(operationId, "installer-shutdown-warning", ex.Message); }
            }

            try
            {
                async Task<string> ReadOutputAsync()
                {
                    var output = new StringBuilder();
                    while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                    {
                        if (line.StartsWith("PHASE64:", StringComparison.Ordinal))
                            log.Write(operationId, "installer-phase", Encoding.Unicode.GetString(Convert.FromBase64String(line[8..])));
                        else if (line.StartsWith("CONFIRM64:", StringComparison.Ordinal))
                        {
                            var confirmed = false;
                            try
                            {
                                var json = Encoding.Unicode.GetString(Convert.FromBase64String(line[10..]));
                                var request = JsonSerializer.Deserialize<RunningCodexConfirmation>(json);
                                confirmed = request is not null && confirmRunningCodex?.Invoke(request) == true;
                            }
                            catch (Exception ex) { log.Write(operationId, "confirmation-failed", ex.Message); }
                            log.Write(operationId, "runtime-confirmation", "管理员实时检测退出确认=" + confirmed);
                            await process.StandardInput.WriteLineAsync(confirmed ? "1" : "0").ConfigureAwait(false);
                            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                        }
                        else output.AppendLine(line);
                    }
                    return output.ToString();
                }
                var stdoutTask = ReadOutputAsync();
                var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                var stdout = (await stdoutTask.ConfigureAwait(false)).Trim().TrimStart('\uFEFF');
                var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

                return InterpretInstallerOutput(stdout, stderr, process.ExitCode);
            }
            catch (OperationCanceledException)
            {
                await StopOwnedWorkerAsync().ConfigureAwait(false);
                throw;
            }
            catch
            {
                await StopOwnedWorkerAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Write(operationId, "installer-transport-failed", ex.ToString());
            return new(false, (processStarted ? "安装进程已启动，但通信失败，实际安装状态未知：" : "未能启动安装进程：") + ex.Message,
                OutcomeUnknown: processStarted);
        }
    }

    public static ElevatedInstallResult InterpretInstallerOutput(string stdout, string stderr, int exitCode)
    {
        if (exitCode != 0)
        {
            var message = !string.IsNullOrWhiteSpace(stdout) ? stdout : stderr;
            var cancelled = message.StartsWith("CANCEL64:", StringComparison.Ordinal);
            var knownNoRegistration = cancelled || message.StartsWith("ERR64:", StringComparison.Ordinal);
            var markerLength = cancelled ? 9 : knownNoRegistration ? 6 : message.StartsWith("UNKNOWN64:", StringComparison.Ordinal) ? 10 : 0;
            if (markerLength > 0)
            {
                try { message = Encoding.Unicode.GetString(Convert.FromBase64String(message[markerLength..].Trim())); }
                catch (FormatException) { knownNoRegistration = false; cancelled = false; }
            }
            return new(false, string.IsNullOrWhiteSpace(message) ? "安装进程未返回可核实结果，请重新检查实际版本。" : message,
                OutcomeUnknown: !knownNoRegistration, Cancelled: cancelled);
        }
        try
        {
            using var document = JsonDocument.Parse(stdout);
            var root = document.RootElement;
            if (!root.TryGetProperty("Version", out var versionElement) || versionElement.ValueKind != JsonValueKind.String ||
                !Version.TryParse(versionElement.GetString(), out _) || !root.TryGetProperty("Status", out var state) ||
                state.ValueKind != JsonValueKind.String || state.GetString() != "Ok")
                return new(false, "安装进程结束但实际版本或状态未通过核对，请重新检查。", OutcomeUnknown: true);
            var warning = root.TryGetProperty("RelaunchWarning", out var warningElement) ? warningElement.GetString() : null;
            return new(true, "更新成功。", versionElement.GetString(), RelaunchWarning: warning);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new(false, "安装结果无法解析，请重新检查实际版本：" + ex.Message, OutcomeUnknown: true);
        }
    }

    private static string PowerShellLiteral(string value) => "'" + value.Replace("'", "''") + "'";
}
