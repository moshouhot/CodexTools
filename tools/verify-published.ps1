param([string]$Directory = '.')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $projectRoot
$savedPath = $env:PATH
try {
    $directoryPath = [IO.Path]::GetFullPath($Directory)
    $env:PATH = Join-Path $env:SystemRoot 'System32'
    $exe = Join-Path $directoryPath 'CodexTools.exe'
    if (-not (Test-Path -LiteralPath $exe)) { throw "Single executable is missing: $exe" }
    $published = @(Get-ChildItem -LiteralPath $directoryPath -File | Where-Object { $_.Extension -in @('.exe','.dll') })
    if ($published.Count -ne 1) { throw "Release folder must contain exactly one executable/dll; found $($published.Name -join ', ')" }
    $output = Join-Path $projectRoot ('artifacts/published-' + [guid]::NewGuid().ToString('N'))
    $process = Start-Process -FilePath $exe -ArgumentList @('--smoke', '--output', ('"' + $output + '"')) -WindowStyle Hidden -PassThru -Wait
    if ($process.ExitCode -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $output 'summary.json'))) { throw "Published GUI failed: $output" }
    $ui = Get-Content -LiteralPath (Join-Path $output 'summary.json') -Raw | ConvertFrom-Json
    if (-not $ui.passed -or $ui.network_calls -ne 0 -or $ui.binding_errors -ne 0) { throw 'Published UI readback failed.' }
    $preview = & $exe test --state-dir (Join-Path $output 'cli') --codex-home (Join-Path $output 'home') --json | Out-String
    if ($LASTEXITCODE -ne 0 -or ($preview | ConvertFrom-Json).status -ne 'prepared') { throw 'Published single-file CLI preview failed.' }
    if (@(Get-ChildItem -LiteralPath $directoryPath -File | Where-Object { $_.Extension -in @('.py','.pyc','.pyd') -or $_.Name -like 'python*' }).Count -ne 0) { throw 'Unexpected Python files in release.' }
    $manifest = Get-Content -LiteralPath (Join-Path $projectRoot 'artifacts/release-manifest.json') -Raw | ConvertFrom-Json
    foreach ($item in $manifest.files) { if ((Get-FileHash -LiteralPath (Join-Path $directoryPath $item.path)).Hash -ne $item.sha256) { throw "Release hash mismatch: $($item.path)" } }
    [ordered]@{ passed = $true; self_contained = $true; single_file = $true; single_executable = $true; path_contains_only_windows_system32 = $true; python_files = 0; real_network_calls = 0; gui = $ui; screenshots = $output; manifest_hashes_verified = $true } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath artifacts/published-summary.json -Encoding utf8
    Write-Output "Published single executable passed with Windows System32-only PATH. Artifacts: $output"
} finally { $env:PATH = $savedPath; Pop-Location }
