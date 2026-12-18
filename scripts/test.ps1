param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [string]$Filter = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$CacheDir = Join-Path $RepoRoot ".cache"

$env:DOTNET_CLI_HOME = Join-Path $CacheDir "dotnet"
$env:NUGET_PACKAGES = Join-Path $CacheDir "nuget"
$env:TEMP = Join-Path $CacheDir "temp"
$env:TMP = Join-Path $CacheDir "temp"
$env:FREEFALL_DATA_DIR = Join-Path $CacheDir "test-data"

& (Join-Path $PSScriptRoot "build.ps1") -Configuration $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$coreArgs = @("run", "--project", (Join-Path $RepoRoot "tests\FreefallCore.Tests\FreefallCore.Tests.csproj"), "-c", $Configuration, "--no-build")
if ($Filter) { $coreArgs += @("--", "--filter", $Filter) }
Write-Host "`n=== Running FreefallCore.Tests ($Configuration) ==="
& dotnet @coreArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$winArgs = @("run", "--project", (Join-Path $RepoRoot "tests\Freefall.Tests\Freefall.Tests.csproj"), "-c", $Configuration, "--no-build")
if ($Filter) { $winArgs += @("--", $Filter) }
Write-Host "`n=== Running Freefall.Tests ($Configuration) ==="
& dotnet @winArgs
exit $LASTEXITCODE
