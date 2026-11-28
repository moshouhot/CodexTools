param([string]$Output)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -ne 5) { throw 'Run this parse-only check with Windows PowerShell 5.1.' }
$projectRoot = Split-Path $PSScriptRoot -Parent
$source = Get-Content -LiteralPath (Join-Path $projectRoot 'src/CodexUpdateManager.Core/Services/PrivilegedInstallService.cs') -Encoding UTF8 -Raw
$match = [regex]::Match($source, '(?s)var script = \$\$"""\r?\n(.*?)\r?\n\s*""";')
if (-not $match.Success) { throw 'Installer script source was not found.' }
$script = $match.Groups[1].Value.Replace('{{targetLiteral}}', "'OpenAI.Codex_26.1002.7124.0_x64__2p2nqsd0c76g0'").Replace('{{relaunchLiteral}}', '$false').Replace('{{closeConfirmedLiteral}}', '$false').Replace('{{confirmedCurrentLiteral}}', "''")
if ($script.Contains('{{')) { throw 'Unresolved installer script placeholder.' }
$parseTokens = $null
$parseErrors = $null
$null = [System.Management.Automation.Language.Parser]::ParseInput($script, [ref]$parseTokens, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) { throw (($parseErrors | ForEach-Object { $_.Message }) -join [Environment]::NewLine) }
$result = [ordered]@{ passed = $true; engine = $PSVersionTable.PSVersion.ToString(); parse_only = $true; script_executed = $false; appx_installed = $false; processes_closed = $false } | ConvertTo-Json
if ($Output) { [IO.File]::WriteAllText([IO.Path]::GetFullPath($Output), $result, [Text.UTF8Encoding]::new($false)) }
Write-Output $result
