param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$CacheDir = Join-Path $RepoRoot ".cache"

$env:DOTNET_CLI_HOME = Join-Path $CacheDir "dotnet"
$env:NUGET_PACKAGES = Join-Path $CacheDir "nuget"
$env:TEMP = Join-Path $CacheDir "temp"
$env:TMP = Join-Path $CacheDir "temp"
if (-not $env:FREEFALL_DATA_DIR) { $env:FREEFALL_DATA_DIR = Join-Path $RepoRoot "data" }

New-Item -ItemType Directory -Force -Path $env:DOTNET_CLI_HOME, $env:NUGET_PACKAGES, $env:TEMP, $env:FREEFALL_DATA_DIR | Out-Null

Write-Host "Building Freefall ($Configuration)..."
dotnet build (Join-Path $RepoRoot "Freefall.sln") -c $Configuration -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$buildRoot = if ($env:FreefallBuildRoot) { $env:FreefallBuildRoot } else { Join-Path $RepoRoot "build" }
$exe = Join-Path $buildRoot "bin\Freefall\$Configuration\net10.0-windows\Freefall.exe"
Write-Host "Build succeeded: $exe"
