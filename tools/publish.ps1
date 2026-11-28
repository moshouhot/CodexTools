param([string]$Output = '.')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $projectRoot
try {
    $destination = [IO.Path]::GetFullPath($Output)
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    $executable = Join-Path $destination 'CodexTools.exe'
    # Publish to a staging folder: WPF markup compilation cannot target the project root directly.
    $staging = Join-Path $projectRoot 'publish/staging'
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    & dotnet publish src/CodexTools.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $staging --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed: src/CodexTools.Desktop' }
    $built = Join-Path $staging 'CodexTools.exe'
    if (-not (Test-Path -LiteralPath $built)) { throw "Single executable was not produced: $built" }
    Copy-Item -LiteralPath $built -Destination $executable -Force
    Remove-Item -LiteralPath $staging -Recurse -Force
    [ordered]@{ created_at = [DateTimeOffset]::Now.ToString('o'); architecture = 'win-x64'; self_contained = $true; single_file = $true; python_required = $false
        files = @([ordered]@{ path = 'CodexTools.exe'; sha256 = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash; bytes = (Get-Item -LiteralPath $executable).Length }) } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $projectRoot 'artifacts/release-manifest.json') -Encoding utf8
    Write-Output "Published single executable: $executable"
} finally { Pop-Location }
