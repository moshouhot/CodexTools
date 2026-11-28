param([switch]$Approved)
$ErrorActionPreference = 'Stop'
if (-not $Approved) { throw 'Explicit approval is required for global Hook trust migration.' }
$root = Split-Path $PSScriptRoot -Parent
$resultPath = Join-Path $root 'artifacts/hook-migration-result.json'
$migration = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
if ($migration.status -ne 'configured_trust_pending') { throw 'Migration is not awaiting trust.' }
$before = Get-Content -LiteralPath (Join-Path $root 'artifacts/hook-runtime-before.json') -Raw | ConvertFrom-Json
$configured = Get-Content -LiteralPath (Join-Path $root 'artifacts/hook-runtime-configured.json') -Raw | ConvertFrom-Json
$key = if ($migration.PSObject.Properties['runtime_key'] -and $migration.runtime_key) { $migration.runtime_key } else { $migration.hook_path + ':stop:0:1' }
$old = @($before.data.hooks | Where-Object key -eq $key)
$new = @($configured.data.hooks | Where-Object key -eq $key)
if ($old.Count -ne 1 -or $new.Count -ne 1 -or $old[0].trustStatus -ne 'trusted' -or $new[0].trustStatus -ne 'modified' -or -not $new[0].enabled) { throw 'Runtime identity is not uniquely verified.' }
if ((Get-FileHash -LiteralPath $migration.config_path -Algorithm SHA256).Hash -ne $migration.config_before_sha256) { throw 'Global config changed since the approved baseline.' }
if ((Get-FileHash -LiteralPath $migration.hook_path -Algorithm SHA256).Hash -ne $migration.hook_after_sha256) { throw 'Hook changed after migration.' }
$bytes = [IO.File]::ReadAllBytes($migration.config_path)
$encoding = [Text.UTF8Encoding]::new($false, $true)
$text = $encoding.GetString($bytes)
if ([Convert]::ToBase64String($encoding.GetBytes($text)) -ne [Convert]::ToBase64String($bytes)) { throw 'Config encoding cannot be preserved.' }
$literalHeader = "[hooks.state.'$key']"
$escapedKey = $key.Replace('\', '\\').Replace('"', '\"')
$basicHeader = "[hooks.state.`"$escapedKey`"]"
$headerPattern = '(?m)^(?:' + [regex]::Escape($literalHeader) + '|' + [regex]::Escape($basicHeader) + ')\r?$'
$headers = [regex]::Matches($text, $headerPattern)
if ($headers.Count -ne 1) { throw 'Trust section must already exist exactly once.' }
$start = $headers[0].Index + $headers[0].Length
$next = [regex]::Match($text.Substring($start), '(?m)^\[')
$length = if ($next.Success) { $next.Index } else { $text.Length - $start }
$section = $text.Substring($start, $length)
$lines = [regex]::Matches($section, '(?m)^(?<prefix>[ \t]*trusted_hash[ \t]*=[ \t]*")(?<hash>[^"\r\n]+)(?<suffix>"[^\r\n]*\r?$)')
if ($lines.Count -ne 1 -or $lines[0].Groups['hash'].Value -ne $old[0].currentHash) { throw 'Existing trusted hash differs from the actual old runtime hash.' }
$hashStart = $start + $lines[0].Groups['hash'].Index
$hashLength = $lines[0].Groups['hash'].Length
$updated = $text.Substring(0, $hashStart) + $new[0].currentHash + $text.Substring($hashStart + $hashLength)
$temporary = $migration.config_path + '.codex-tools-' + [Guid]::NewGuid().ToString('N') + '.tmp'
try {
    $stream = [IO.FileStream]::new($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $payload = $encoding.GetBytes($updated); $stream.Write($payload); $stream.Flush($true) } finally { $stream.Dispose() }
    if ((Get-FileHash -LiteralPath $migration.config_path -Algorithm SHA256).Hash -ne $migration.config_before_sha256) { throw 'Global config changed before atomic replacement.' }
    [IO.File]::Move($temporary, $migration.config_path, $true)
} finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary } }
$readback = $encoding.GetString([IO.File]::ReadAllBytes($migration.config_path))
if ($readback -cne $updated) { throw 'Trust write readback differs.' }
$restored = $readback.Substring(0, $hashStart) + $old[0].currentHash + $readback.Substring($hashStart + $new[0].currentHash.Length)
if ($restored -cne $text) { throw 'Unrelated config text changed.' }
$migration.status = 'configured_trust_written'
$migration | Add-Member -Force -NotePropertyName config_after_sha256 -NotePropertyValue (Get-FileHash -LiteralPath $migration.config_path -Algorithm SHA256).Hash
$migration | Add-Member -Force -NotePropertyName runtime_key -NotePropertyValue $key
$migration | Add-Member -Force -NotePropertyName runtime_current_hash -NotePropertyValue $new[0].currentHash
$migration | Add-Member -Force -NotePropertyName unrelated_config_preserved -NotePropertyValue $true
$migration | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $resultPath -Encoding utf8
Write-Output 'Actual runtime hash registered; all other global config text preserved.'
