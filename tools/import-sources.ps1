$ErrorActionPreference = 'Stop'
$workspace = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
$imports = @(
    @('F:\Nextcloud\project\codex账户管理器\src\CodexAccountManager', 'src\CodexAccountManager'),
    @('F:\Nextcloud\project\codex账户管理器\tests\CodexAccountManager.SmokeTests', 'tests\CodexAccountManager.SmokeTests'),
    @('F:\Nextcloud\project\codex账户管理器\tests\CodexAccountManager.UiSmoke', 'tests\CodexAccountManager.UiSmoke'),
    @('F:\Nextcloud\project\codex相关插件\Codex Update Manager\src\CodexUpdateManager.Core', 'src\CodexUpdateManager.Core'),
    @('F:\Nextcloud\project\codex相关插件\Codex Update Manager\src\CodexUpdateManager', 'src\CodexUpdateManager'),
    @('F:\Nextcloud\project\codex相关插件\Codex Telegram Notifier\gui', 'src\CodexTelegramNotifier')
)
$manifest = @()
foreach ($pair in $imports) {
    $origin = [IO.Path]::GetFullPath($pair[0])
    $destination = [IO.Path]::GetFullPath((Join-Path $workspace $pair[1]))
    if (!$destination.StartsWith($workspace + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Destination escaped workspace' }
    foreach ($file in Get-ChildItem -LiteralPath $origin -File -Recurse) {
        if ($file.FullName -match '\\(bin|obj|\.vs)\\') { continue }
        if ($file.Extension -notin @('.cs','.xaml','.csproj','.ico','.manifest')) { continue }
        $relative = $file.FullName.Substring($origin.Length + 1)
        $target = Join-Path $destination $relative
        if (Test-Path -LiteralPath $target) { throw "Refusing to overwrite $target" }
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target
        $manifest += @{ source=$file.FullName; target=$pair[1] + '\' + $relative; sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
    }
}
$manifest | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $workspace 'docs\source-snapshot.json') -Encoding utf8
Write-Output ('Imported ' + $manifest.Count + ' source files without touching source projects.')
