param(
    [string]$Version = "1.1.0",
    [string]$GitHubRepo = ""
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

# 1. Optionally bump version in AppUpdater.cs and JStarsModLoader.csproj if changed
$updaterPath = Join-Path $root 'src\Core\AppUpdater.cs'
$csprojPath  = Join-Path $root 'src\JStarsModLoader.csproj'
$cleanVer = $Version.TrimStart('v', 'V')

$updaterSrc = Get-Content -LiteralPath $updaterPath -Raw
$updaterSrc = [regex]::Replace($updaterSrc, 'public const string AppVersion = "[^"]+";', "public const string AppVersion = `"$cleanVer`";")
if (-not [string]::IsNullOrWhiteSpace($GitHubRepo)) {
    $updaterSrc = [regex]::Replace($updaterSrc, 'public const string DefaultUpdateRepo = "[^"]*";', "public const string DefaultUpdateRepo = `"$GitHubRepo`";")
}
Set-Content -LiteralPath $updaterPath -Value $updaterSrc -NoNewline -Encoding UTF8

$csprojSrc = Get-Content -LiteralPath $csprojPath -Raw
$csprojSrc = [regex]::Replace($csprojSrc, '<Version>[^<]+</Version>', "<Version>$cleanVer</Version>")
Set-Content -LiteralPath $csprojPath -Value $csprojSrc -NoNewline -Encoding UTF8

# 2. Stop running Mod Loader if open, then build self-contained EXE
Get-Process JStarsModLoader -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300
& (Join-Path $root 'build.ps1') -SelfContained

# 3. Package clean release ZIP (never includes personal mods/, backups/, or config.json)
$zipPath = Join-Path $root "J-Stars-ModLoader-v$cleanVer.zip"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

$stage = Join-Path $env:TEMP "JStarsModLoader_Pack_$cleanVer"
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null

Copy-Item -LiteralPath (Join-Path $root 'JStarsModLoader.exe') -Destination $stage
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $stage
if (Test-Path -LiteralPath (Join-Path $root 'Example-Mod-Template.zip')) {
    Copy-Item -LiteralPath (Join-Path $root 'Example-Mod-Template.zip') -Destination $stage
}
if (Test-Path -LiteralPath (Join-Path $root 'update-repo.txt')) {
    Copy-Item -LiteralPath (Join-Path $root 'update-repo.txt') -Destination $stage
} elseif (-not [string]::IsNullOrWhiteSpace($GitHubRepo)) {
    Set-Content -LiteralPath (Join-Path $stage 'update-repo.txt') -Value $GitHubRepo -Encoding UTF8
}

$runtimeSrc = Join-Path $root 'runtime\jstars_runtime_modded.exe'
if (Test-Path -LiteralPath $runtimeSrc) {
    $rtDir = Join-Path $stage 'runtime'
    New-Item -ItemType Directory -Path $rtDir -Force | Out-Null
    Copy-Item -LiteralPath $runtimeSrc -Destination $rtDir
}

Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath -CompressionLevel Optimal
Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue

$sizeMB = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)
Write-Host ""
Write-Host "Release package ready: $zipPath ($sizeMB MB)" -ForegroundColor Green
Write-Host "Upload this ZIP to GitHub Releases with tag: v$cleanVer" -ForegroundColor Cyan
