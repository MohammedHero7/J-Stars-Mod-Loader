param([switch]$SelfContained)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$proj = Join-Path $root 'src\JStarsModLoader.csproj'
$outDir = Join-Path $root 'publish'

$pubArgs = @(
    'publish', $proj,
    '-c', 'Release',
    '-r', 'win-x64',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-o', $outDir
)
if ($SelfContained) {
    $pubArgs += '--self-contained', 'true'
} else {
    $pubArgs += '--self-contained', 'false'
}

& dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Copy-Item -LiteralPath (Join-Path $outDir 'JStarsModLoader.exe') -Destination (Join-Path $root 'JStarsModLoader.exe') -Force
Remove-Item -LiteralPath $outDir -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "Built: $(Join-Path $root 'JStarsModLoader.exe')"
