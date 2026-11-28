param([string]$StateDirectory = 'F:\Nextcloud\project\codex相关插件\Codex Telegram Notifier\.state', [string]$ReleaseDirectory = '.')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$exe = [IO.Path]::GetFullPath((Join-Path $projectRoot (Join-Path $ReleaseDirectory 'CodexTools.exe')))
if (-not (Test-Path -LiteralPath $exe)) { throw "Published single executable is missing: $exe" }
$codexHomePath = Join-Path $env:USERPROFILE '.codex'
$hookFilePath = Join-Path $codexHomePath 'hooks.json'
$configuration = Get-Content -LiteralPath $hookFilePath -Raw | ConvertFrom-Json
$targets = @()
for ($groupIndex = 0; $groupIndex -lt @($configuration.hooks.Stop).Count; $groupIndex++) {
    $group = $configuration.hooks.Stop[$groupIndex]
    for ($handlerIndex = 0; $handlerIndex -lt @($group.hooks).Count; $handlerIndex++) {
        $handler = $group.hooks[$handlerIndex]
        if ($handler.command -like '*Codex Telegram Notifier*capture_hook.py*' -or $handler.command -like '*CodexTools*' -or $handler.commandWindows -like '*CodexTools*') {
            $targets += [ordered]@{ group_index = $groupIndex; handler_index = $handlerIndex; before = $handler }
        }
    }
}
if ($targets.Count -ne 1) { throw 'Existing Telegram / toolbox handler is not unique; inspect hooks before preparing a change.' }
$json = & $exe hook-plan --state-dir $StateDirectory --codex-home $codexHomePath --json | Out-String
if ($LASTEXITCODE -ne 0) { throw 'CLI preparation failed.' }
$prepared = $json | ConvertFrom-Json
$plan = [ordered]@{
    status = 'prepared_not_applied'; requires_approval = $true
    target_file = $hookFilePath; expected_sha256 = (Get-FileHash -LiteralPath $hookFilePath -Algorithm SHA256).Hash
    replacement = [ordered]@{ group_index = $targets[0].group_index; handler_index = $targets[0].handler_index; before = $targets[0].before; after = $prepared.handler }
    cli_executable = $exe; cli_sha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    single_file = $true
    host_settings = [ordered]@{ file = (Join-Path $env:LOCALAPPDATA 'CodexTools/settings.json'); telegram_state_directory = [IO.Path]::GetFullPath($StateDirectory) }
    backup_required = $true; runtime_trust_required = $true; real_delivery_test_authorized = $false
    preserved = @('other Hook groups and handlers','ordinary notify','existing allowlist','DPAPI credentials','unknown delivery records','old startup entries')
    effect = 'Point the Telegram Stop handler (command and commandWindows) at the single CodexTools.exe entry; existing notify mode may resume real delivery after switching and trust. No copies or changes to credentials/config/entry-mode are prepared.'
}
$output = Join-Path $projectRoot 'docs/hook-migration-plan.json'
$plan | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $output -Encoding utf8
Write-Output "Prepared only: $output"
