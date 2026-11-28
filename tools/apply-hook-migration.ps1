param([switch]$Approved)
$ErrorActionPreference = 'Stop'
if (-not $Approved) { throw 'Explicit approval is required; inspect docs/hook-migration-plan.json first.' }
$projectRoot = Split-Path $PSScriptRoot -Parent
$plan = Get-Content -LiteralPath (Join-Path $projectRoot 'docs/hook-migration-plan.json') -Raw | ConvertFrom-Json -AsHashtable
function Require-Hash([string]$Path, [string]$Hash) { if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Hash) { throw "Baseline changed: $Path" } }
function Save-Atomic([string]$Path, [string]$Text) {
    [IO.Directory]::CreateDirectory((Split-Path $Path -Parent)) | Out-Null
    $temporary = $Path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes($Text)
        $file = [IO.FileStream]::new($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $file.Write($bytes); $file.Flush($true) } finally { $file.Dispose() }
        [IO.File]::Move($temporary,$Path,$true)
    } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
}
Require-Hash $plan.target_file $plan.expected_sha256
Require-Hash $plan.cli_executable $plan.cli_sha256
if (-not $plan.single_file) { throw 'Migration plan was not prepared for the single-file executable.' }
$state = $plan.host_settings.telegram_state_directory
$stateFiles = @('config.json','credentials.json','entry-mode.json')
$stateHashes = @{}
foreach ($name in $stateFiles) { $stateHashes[$name] = (Get-FileHash -LiteralPath (Join-Path $state $name)).Hash }
$configPath = Join-Path (Split-Path $plan.target_file -Parent) 'config.toml'
$configHash = (Get-FileHash -LiteralPath $configPath).Hash
$backup = Join-Path (Split-Path $plan.target_file -Parent) ('backups/codex-tools-hook-' + (Get-Date -Format yyyyMMdd-HHmmss) + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
[IO.Directory]::CreateDirectory($backup) | Out-Null
Copy-Item -LiteralPath $plan.target_file -Destination (Join-Path $backup 'hooks.json')
Copy-Item -LiteralPath $configPath -Destination (Join-Path $backup 'config.toml')
$settingsPath = [IO.Path]::GetFullPath($plan.host_settings.file)
$settingsExisted = Test-Path -LiteralPath $settingsPath
if ($settingsExisted) { Copy-Item -LiteralPath $settingsPath -Destination (Join-Path $backup 'settings.json'); $settingsHash = (Get-FileHash -LiteralPath $settingsPath).Hash }
else { $settingsHash = $null }
$before = Get-Content -LiteralPath $plan.target_file -Raw | ConvertFrom-Json -AsHashtable
$original = $before | ConvertTo-Json -Depth 100 -Compress
$group = [int]$plan.replacement.group_index; $handler = [int]$plan.replacement.handler_index
if (($before.hooks.Stop[$group].hooks[$handler] | ConvertTo-Json -Depth 20 -Compress) -ne ($plan.replacement.before | ConvertTo-Json -Depth 20 -Compress)) { throw 'Handler identity changed.' }
$before.hooks.Stop[$group].hooks[$handler] = $plan.replacement.after
$settings = if ($settingsExisted) { Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json -AsHashtable } else { [ordered]@{last_page='accounts'} }
$settings['telegram_state_directory'] = $state
$lockPath = Join-Path $state 'worker.lock'
$hold = [IO.FileStream]::new($lockPath,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::ReadWrite)
$locked = $false
$hookAfterHash = $null
try {
    $hold.Lock(0,1); $locked = $true
    if (Test-Path -LiteralPath (Join-Path $state 'pending')) {
        if (@(Get-ChildItem -LiteralPath (Join-Path $state 'pending') -Filter '*.json' -File).Count -ne 0) { throw 'Pending notifications exist; wait for the old worker to drain.' }
    }
    Require-Hash $plan.target_file $plan.expected_sha256
    if ($settingsExisted) { Require-Hash $settingsPath $settingsHash } elseif (Test-Path -LiteralPath $settingsPath) { throw 'Settings were created concurrently.' }
    Save-Atomic $plan.target_file (($before | ConvertTo-Json -Depth 100) + "`n")
    $hookAfterHash = (Get-FileHash -LiteralPath $plan.target_file).Hash
    Save-Atomic $settingsPath (($settings | ConvertTo-Json -Depth 100) + "`n")
    $readback = Get-Content -LiteralPath $plan.target_file -Raw | ConvertFrom-Json -AsHashtable
    if (($readback.hooks.Stop[$group].hooks[$handler] | ConvertTo-Json -Depth 20 -Compress) -ne ($plan.replacement.after | ConvertTo-Json -Depth 20 -Compress)) { throw 'New handler readback mismatch.' }
    $readback.hooks.Stop[$group].hooks[$handler] = $plan.replacement.before
    if (($readback | ConvertTo-Json -Depth 100 -Compress) -ne $original) { throw 'Unrelated Hook content changed.' }
    $settingsReadback = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json -AsHashtable
    if (($settingsReadback | ConvertTo-Json -Depth 100 -Compress) -ne ($settings | ConvertTo-Json -Depth 100 -Compress)) { throw 'Settings readback mismatch.' }
    foreach ($name in $stateFiles) { Require-Hash (Join-Path $state $name) $stateHashes[$name] }
    Require-Hash $configPath $configHash
    [ordered]@{ status='configured_trust_pending'; applied_at=[DateTimeOffset]::Now.ToString('o'); backup_directory=$backup; hook_path=$plan.target_file; runtime_key=($plan.target_file + ':stop:' + $group + ':' + $handler); hook_before_sha256=$plan.expected_sha256; hook_after_sha256=$hookAfterHash; config_path=$configPath; config_before_sha256=$configHash; settings_path=$settingsPath; settings_existed=$settingsExisted; settings_after_sha256=(Get-FileHash -LiteralPath $settingsPath).Hash; state_files_preserved=$stateHashes; unrelated_hooks_preserved=$true; startup_entries_changed=$false; test_message_sent=$false } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $projectRoot 'artifacts/hook-migration-result.json') -Encoding utf8
    Write-Output 'Hook and host settings independently read back; shared state unchanged.'
} catch {
    if ($hookAfterHash -and (Get-FileHash -LiteralPath $plan.target_file).Hash -eq $hookAfterHash) { Save-Atomic $plan.target_file ([IO.File]::ReadAllText((Join-Path $backup 'hooks.json'))) }
    throw
} finally { if ($locked) { $hold.Unlock(0,1) }; $hold.Dispose() }
