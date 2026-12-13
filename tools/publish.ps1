param([string]$Output = '.', [switch]$KeepVersion)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $projectRoot
$originals = @{}
$installed = $false
try {
    $destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    $executable = Join-Path $destination 'CodexTools.exe'
    $rootRelease = $destination.TrimEnd('\', '/') -eq $projectRoot
    $project = Join-Path $projectRoot 'src/CodexTools.Desktop/CodexTools.Desktop.csproj'
    $manifest = Join-Path $projectRoot 'src/CodexTools.Desktop/app.manifest'
    $projectText = [IO.File]::ReadAllText($project)
    $manifestText = [IO.File]::ReadAllText($manifest)
    $version = [version]([xml]$projectText).Project.PropertyGroup.Version
    $identity = ([xml]$manifestText).assembly.assemblyIdentity.version
    if ($version.Build -lt 0 -or $version.Revision -ne -1 -or $identity -ne "$version.0") {
        throw "Expected matching desktop versions: project=$version, manifest=$identity"
    }
    if ($rootRelease -and !$KeepVersion) {
        $next = [version]::new($version.Major, $version.Minor, $version.Build + 1)
        $originals[$project] = $projectText
        $originals[$manifest] = $manifestText
        [IO.File]::WriteAllText($project, $projectText.Replace("<Version>$version</Version>", "<Version>$next</Version>"))
        [IO.File]::WriteAllText($manifest, $manifestText.Replace('version="' + $identity + '"', 'version="' + $next + '.0"'))
        Write-Output "Desktop version: $version -> $next"
        $version = $next
    }
    # Publish to a staging folder: WPF markup compilation cannot target the project root directly.
    $staging = Join-Path $projectRoot 'publish/staging'
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    & dotnet publish src/CodexTools.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $staging --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed: src/CodexTools.Desktop' }
    $built = Join-Path $staging 'CodexTools.exe'
    if (-not (Test-Path -LiteralPath $built)) { throw "Single executable was not produced: $built" }
    if ((Get-Item -LiteralPath $built).VersionInfo.FileVersion -ne "$version.0") {
        throw "Published file does not match desktop version $version."
    }
    if ($rootRelease -and [IO.File]::Exists($executable)) {
        $backup = Join-Path $projectRoot ('artifacts/release-backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
        [IO.Directory]::CreateDirectory($backup) | Out-Null
        $previous = Join-Path $projectRoot 'artifacts/release-manifest.json'
        if (Test-Path -LiteralPath $previous) { Copy-Item -LiteralPath $previous -Destination $backup }
        [IO.File]::Replace($built, $executable, (Join-Path $backup 'CodexTools.exe'))
        Write-Output "Previous release: $backup"
    } else {
        Copy-Item -LiteralPath $built -Destination $executable -Force
    }
    $installed = $true
    Remove-Item -LiteralPath $staging -Recurse -Force
    $release = [ordered]@{ created_at = [DateTimeOffset]::Now.ToString('o'); version = "$version"; architecture = 'win-x64'; self_contained = $true; single_file = $true; python_required = $false
        files = @([ordered]@{ path = 'CodexTools.exe'; sha256 = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash; bytes = (Get-Item -LiteralPath $executable).Length }) } |
        ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText((Join-Path $projectRoot 'artifacts/release-manifest.json'), $release.Replace("`r`n", "`n") + "`n")
    Write-Output "Published single executable: $executable"
} finally {
    if (!$installed) {
        foreach ($path in $originals.Keys) { [IO.File]::WriteAllText($path, $originals[$path]) }
    }
    Pop-Location
}
