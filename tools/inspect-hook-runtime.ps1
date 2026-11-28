param([string]$Output = 'artifacts/hook-runtime.json', [string]$ProjectDirectory = (Split-Path $PSScriptRoot -Parent), [string]$RuntimePath = '')
$ErrorActionPreference = 'Stop'
if ($RuntimePath) {
    $runtimePaths = @([IO.Path]::GetFullPath($RuntimePath))
    if (-not (Test-Path -LiteralPath $runtimePaths[0])) { throw "Runtime path does not exist: $($runtimePaths[0])" }
} else {
    $runtimePaths = @(Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'codex.exe' } | Select-Object -ExpandProperty ExecutablePath -Unique | Where-Object { $_ -and (Test-Path -LiteralPath $_) })
}
if ($runtimePaths.Count -ne 1) { throw 'Cannot uniquely identify the active Codex runtime. Pass -RuntimePath explicitly; a runtime that is not running is not an active runtime.' }
$liveBefore = (@(Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'codex.exe' -and $_.ExecutablePath -eq $runtimePaths[0] }).Count -gt 0)
$runtimeUsed = [ordered]@{
    path = $runtimePaths[0]
    sha256 = (Get-FileHash -LiteralPath $runtimePaths[0] -Algorithm SHA256).Hash
    version = (& $runtimePaths[0] --version 2>&1 | Out-String).Trim()
    live_process_before_readback = $liveBefore
    selected_by = if ($RuntimePath) { 'explicit -RuntimePath' } else { 'live codex.exe process' }
}
$start = [Diagnostics.ProcessStartInfo]::new($runtimePaths[0])
$start.UseShellExecute = $false; $start.CreateNoWindow = $true
$start.RedirectStandardInput = $true; $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
$start.StandardInputEncoding = [Text.UTF8Encoding]::new($false); $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
$start.ArgumentList.Add('app-server'); $start.ArgumentList.Add('--stdio')
$start.Environment['CODEX_HOME'] = Join-Path $env:USERPROFILE '.codex'
$process = [Diagnostics.Process]::Start($start)
$errors = $process.StandardError.ReadToEndAsync()
function Request-Runtime([int]$Id, [string]$Method, $Parameters) {
    $line = @{id=$Id;method=$Method;params=$Parameters} | ConvertTo-Json -Depth 12 -Compress
    $process.StandardInput.WriteLine($line); $process.StandardInput.Flush()
    $timeout = [Diagnostics.Stopwatch]::StartNew()
    while ($timeout.Elapsed.TotalSeconds -lt 20) {
        $read = $process.StandardOutput.ReadLineAsync()
        if (-not $read.Wait([TimeSpan]::FromSeconds(20 - $timeout.Elapsed.TotalSeconds))) { throw 'Codex RPC timed out.' }
        if ($null -eq $read.Result) { throw 'Codex RPC closed.' }
        $response = $read.Result | ConvertFrom-Json
        if ($response.id -ne $Id) { continue }
        if ($response.error) { throw ('Codex RPC error: ' + ($response.error | ConvertTo-Json -Compress)) }
        return $response.result
    }
    throw 'Codex RPC timed out.'
}
try {
    $null = Request-Runtime 1 initialize @{clientInfo=@{name='codex_tools_migration_readback';version='1.0'};capabilities=@{experimentalApi=$true}}
    $process.StandardInput.WriteLine('{"method":"initialized","params":{}}'); $process.StandardInput.Flush()
    $result = Request-Runtime 2 'hooks/list' @{cwds=@([IO.Path]::GetFullPath($ProjectDirectory))}
    $directory = Split-Path ([IO.Path]::GetFullPath($Output)) -Parent; [IO.Directory]::CreateDirectory($directory) | Out-Null
    $result | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $Output -Encoding utf8
    $metaPath = [IO.Path]::ChangeExtension([IO.Path]::GetFullPath($Output), '.meta.json')
    $runtimeUsed | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $metaPath -Encoding utf8
    Write-Output "Runtime hooks readback saved: $Output"
    Write-Output "Runtime provenance saved: $metaPath"
    Write-Output ("Runtime used: " + $runtimeUsed.path + " (" + $runtimeUsed.version + ", live before readback=" + $runtimeUsed.live_process_before_readback + ")")
} finally {
    if (-not $process.HasExited) { $process.Kill($true) }
    $process.WaitForExit(); $process.Dispose()
}
