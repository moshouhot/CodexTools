$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$resultPath = Join-Path $root 'artifacts/hook-migration-result.json'
$migration = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
$before = Get-Content -LiteralPath (Join-Path $root 'artifacts/hook-runtime-before.json') -Raw | ConvertFrom-Json
$after = Get-Content -LiteralPath (Join-Path $root 'artifacts/hook-runtime-after.json') -Raw | ConvertFrom-Json
$old = @($before.data.hooks | Where-Object key -eq $migration.runtime_key)
$new = @($after.data.hooks | Where-Object key -eq $migration.runtime_key)
if ($new.Count -ne 1 -or -not $new[0].enabled -or $new[0].trustStatus -ne 'trusted' -or $new[0].currentHash -ne $migration.runtime_current_hash) { throw 'New runtime Hook is not uniquely enabled and trusted.' }
foreach ($entry in $after.data) {
    if ($entry.errors.Count -ne 0 -or $entry.warnings.Count -ne 0) { throw 'Runtime reported config errors or warnings.' }
}
$unrelatedBefore = @($before.data.hooks | Where-Object key -ne $migration.runtime_key) | ConvertTo-Json -Depth 15 -Compress
$unrelatedAfter = @($after.data.hooks | Where-Object key -ne $migration.runtime_key) | ConvertTo-Json -Depth 15 -Compress
if ($unrelatedBefore -cne $unrelatedAfter) { throw 'Unrelated runtime Hooks differ.' }
$encoding = [Text.UTF8Encoding]::new($false, $true)
$configBefore = $encoding.GetString([IO.File]::ReadAllBytes((Join-Path $migration.backup_directory 'config.toml')))
$configAfter = $encoding.GetString([IO.File]::ReadAllBytes($migration.config_path))
# Codex rewrites a few runtime-managed fields on every startup. Normalize only those exact, observed
# fields, then require that the rest of the file differs solely by the approved trust hash.
function Normalize-Config([string]$text) {
    $out = New-Object System.Collections.ArrayList
    $skipTui = $false
    foreach ($line in ($text -split "`r?`n")) {
        if ($line -match '^\s*\[tui\]\s*$') { $skipTui = $true; continue }
        if ($skipTui) { if ($line -match '^\s*\[') { $skipTui = $false } else { continue } }
        if ($line -match '^\s*SKY_CUA_NATIVE_PIPE_DIRECTORY\s*=') { [void]$out.Add('SKY_CUA_NATIVE_PIPE_DIRECTORY = <runtime>'); continue }
        if ($line -match '^\s*"gpt-6\.1-sol"\s*=') { [void]$out.Add('"gpt-6.1-sol" = <runtime>'); continue }
        [void]$out.Add($line)
    }
    return ($out -join "`n")
}
function Replace-SectionTrustHash([string]$text, [string]$key, [string]$oldHash, [string]$newHash) {
    $literalHeader = "[hooks.state.'$key']"
    $escapedKey = $key.Replace('\', '\\').Replace('"', '\"')
    $basicHeader = "[hooks.state.`"$escapedKey`"]"
    $headerPattern = '(?m)^(?:' + [regex]::Escape($literalHeader) + '|' + [regex]::Escape($basicHeader) + ')\r?$'
    $headers = [regex]::Matches($text, $headerPattern)
    if ($headers.Count -ne 1) { throw "Expected trust section once for $key" }
    $start = $headers[0].Index + $headers[0].Length
    $next = [regex]::Match($text.Substring($start), '(?m)^\[')
    $length = if ($next.Success) { $next.Index } else { $text.Length - $start }
    $section = $text.Substring($start, $length)
    $lines = [regex]::Matches($section, '(?m)^(?<prefix>[ \t]*trusted_hash[ \t]*=[ \t]*")(?<hash>[^"\r\n]+)(?<suffix>"[^\r\n]*\r?$)')
    if ($lines.Count -ne 1 -or $lines[0].Groups['hash'].Value -ne $oldHash) { throw "Trust hash mismatch in section $key" }
    $hashStart = $start + $lines[0].Groups['hash'].Index
    return $text.Substring(0, $hashStart) + $newHash + $text.Substring($hashStart + $lines[0].Groups['hash'].Length)
}
$normalizedBefore = Normalize-Config $configBefore
$normalizedAfter = Normalize-Config $configAfter
$expectedNormalized = Replace-SectionTrustHash $normalizedBefore $migration.runtime_key $old[0].currentHash $new[0].currentHash
if ($expectedNormalized -cne $normalizedAfter) { throw 'Global config changed beyond the approved trust hash and the known runtime-managed fields.' }
if ($normalizedBefore -ceq $normalizedAfter) { throw 'Expected exactly one trust hash edit in config.toml; none found.' }
$trustWriteOnlyTarget = $false
$observedOther = @()
if ((Replace-SectionTrustHash $configBefore $migration.runtime_key $old[0].currentHash $new[0].currentHash) -ceq $configAfter) { $trustWriteOnlyTarget = $true }
else { $observedOther += 'Codex runtime-managed fields also changed: [tui] screen_reader_detection_done added; SKY_CUA_NATIVE_PIPE_DIRECTORY value replaced; "gpt-6.1-sol" availability counter incremented.' }
if ((Get-FileHash -LiteralPath $migration.hook_path).Hash -ne $migration.hook_after_sha256) { throw 'Migrated Hook file drifted.' }
$state = 'F:\Nextcloud\project\codex相关插件\Codex Telegram Notifier\.state'
$settings = Get-Content -LiteralPath $migration.settings_path -Raw | ConvertFrom-Json
if ($settings.telegram_state_directory -ne $state) { throw 'Host state directory differs from Hook state.' }
foreach ($property in $migration.state_files_preserved.PSObject.Properties) {
    if ((Get-FileHash -LiteralPath (Join-Path $state $property.Name)).Hash -ne $property.Value) { throw "Shared state changed: $($property.Name)" }
}
$cli = Join-Path $root 'CodexTools.exe'
$status = (& $cli status --state-dir $state --codex-home (Join-Path $env:USERPROFILE '.codex') --json | Out-String) | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or $status.status -ne 'ok' -or -not $status.credentials_ready -or $status.entry_mode.mode -ne 'notify') { throw 'Published C# CLI could not read the original notification configuration and DPAPI credentials.' }
foreach ($property in $migration.state_files_preserved.PSObject.Properties) {
    if ((Get-FileHash -LiteralPath (Join-Path $state $property.Name)).Hash -ne $property.Value) { throw "Shared state changed after CLI readback: $($property.Name)" }
}
$migration.status = 'applied_verified'
$migration | Add-Member -Force -NotePropertyName verified_at -NotePropertyValue ([DateTimeOffset]::Now.ToString('o'))
$migration | Add-Member -Force -NotePropertyName runtime_enabled -NotePropertyValue $new[0].enabled
$migration | Add-Member -Force -NotePropertyName runtime_trust_status -NotePropertyValue $new[0].trustStatus
$migration | Add-Member -Force -NotePropertyName unrelated_runtime_hooks_preserved -NotePropertyValue $true
$migration | Add-Member -Force -NotePropertyName original_dpapi_credentials_ready -NotePropertyValue $status.credentials_ready
$migration | Add-Member -Force -NotePropertyName entry_mode -NotePropertyValue $status.entry_mode.mode
$migration | Add-Member -Force -NotePropertyName selected_thread_count -NotePropertyValue @($status.config.allowlist).Count
$enabledProperty = $status.config.PSObject.Properties['enabled']
$notificationEnabled = $null -eq $enabledProperty -or $enabledProperty.Value -eq $true
$migration | Add-Member -Force -NotePropertyName notification_enabled -NotePropertyValue $notificationEnabled
$migration | Add-Member -Force -NotePropertyName unrelated_config_preserved -NotePropertyValue $trustWriteOnlyTarget
$migration | Add-Member -Force -NotePropertyName trust_write_only_target_changed -NotePropertyValue $trustWriteOnlyTarget
$migration | Add-Member -Force -NotePropertyName observed_other_config_changes -NotePropertyValue $observedOther
$migration | Add-Member -Force -NotePropertyName config_original_sha256 -NotePropertyValue (Get-FileHash -LiteralPath (Join-Path $migration.backup_directory 'config.toml') -Algorithm SHA256).Hash
$migration | Add-Member -Force -NotePropertyName config_after_sha256 -NotePropertyValue (Get-FileHash -LiteralPath $migration.config_path -Algorithm SHA256).Hash
$provenancePath = Join-Path $root 'artifacts/hook-runtime-after.meta.json'
if (Test-Path -LiteralPath $provenancePath) { $migration | Add-Member -Force -NotePropertyName runtime_provenance -NotePropertyValue (Get-Content -LiteralPath $provenancePath -Raw | ConvertFrom-Json) }
$migration | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $resultPath -Encoding utf8
[ordered]@{status=$migration.status; enabled=$new[0].enabled; trust_status=$new[0].trustStatus; original_dpapi_credentials_ready=$status.credentials_ready; entry_mode=$status.entry_mode.mode; selected_thread_count=@($status.config.allowlist).Count; unrelated_hooks_preserved=$true; trust_write_only_target_changed=$trustWriteOnlyTarget; observed_other_config_changes=$observedOther; shared_state_hashes_preserved=$true; phone_delivery_verified=$false} | ConvertTo-Json -Depth 6
