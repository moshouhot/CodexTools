param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$names = @('CAM_RESET_CREDITS_SMOKE','CAM_PROTOCOL_SMOKE','CAM_RATE_SMOKE','CAM_UI_TOAST_SMOKE','CODEX_TG_BOT_TOKEN','CODEX_TG_CHAT_ID')
$saved = @{}
foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name); [Environment]::SetEnvironmentVariable($name, $null) }
Push-Location -LiteralPath $projectRoot
try {
    New-Item -ItemType Directory -Path artifacts -Force | Out-Null
    & dotnet build CodexTools.slnx -c $Configuration --nologo 2>&1 | Tee-Object -FilePath artifacts/build.log
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    foreach ($test in @('CodexAccountManager.SmokeTests','CodexAccountManager.UiSmoke','CodexTools.Notifications.SmokeTests','CodexUpdateManager.SmokeTests')) {
        & dotnet run --project "tests/$test" -c $Configuration --no-build 2>&1 | Tee-Object -FilePath "artifacts/$test.log"
        if ($LASTEXITCODE -ne 0) { throw "$test failed." }
    }
    $syntaxOutput = Join-Path $projectRoot 'artifacts/update-installer-syntax.json'
    $parserProcess = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe') -ArgumentList @('-NoProfile','-NonInteractive','-File', ('"' + (Join-Path $PSScriptRoot 'verify-update-script.ps1') + '"'), '-Output', ('"' + $syntaxOutput + '"')) -WindowStyle Hidden -PassThru -Wait
    if ($parserProcess.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $syntaxOutput)) { throw 'Installer script parse-only check failed.' }
    $syntax = Get-Content -LiteralPath $syntaxOutput -Raw | ConvertFrom-Json
    if (-not $syntax.passed -or $syntax.script_executed) { throw 'Installer script syntax readback failed.' }
    $output = Join-Path $projectRoot ('artifacts/shell-' + [guid]::NewGuid().ToString('N'))
    $exe = Join-Path $projectRoot "src/CodexTools.Desktop/bin/$Configuration/net10.0-windows/CodexTools.exe"
    $process = Start-Process -FilePath $exe -ArgumentList @('--smoke', '--output', ('"' + $output + '"')) -WindowStyle Hidden -PassThru -Wait
    if ($process.ExitCode -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $output 'summary.json'))) { throw "Shell smoke failed; see $output" }
    $summary = Get-Content -LiteralPath (Join-Path $output 'summary.json') -Raw | ConvertFrom-Json
    if (-not $summary.passed -or $summary.network_calls -ne 0 -or $summary.binding_errors -ne 0) { throw 'Shell summary failed readback.' }
    Copy-Item -LiteralPath (Join-Path $output 'summary.json') -Destination artifacts/shell-summary.json
    # Persist the update-confirmation dialog renders as durable UI evidence.
    $dialogEvidence = Join-Path $projectRoot 'artifacts/update-confirmation'
    New-Item -ItemType Directory -Path $dialogEvidence -Force | Out-Null
    Copy-Item -Path (Join-Path $output 'update-confirmation/*.png') -Destination $dialogEvidence -Force
    Write-Output "Offline verification passed. UI artifacts: $output"
} finally {
    Pop-Location
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
}
