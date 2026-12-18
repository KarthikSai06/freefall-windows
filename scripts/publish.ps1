[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $repo ".cache\dotnet"
$env:NUGET_PACKAGES = Join-Path $repo ".cache\nuget"
$env:TEMP = Join-Path $repo ".cache\temp"
$env:TMP = $env:TEMP
$env:FreefallBuildRoot = Join-Path $repo "build\publish"
New-Item -ItemType Directory -Force -Path $env:DOTNET_CLI_HOME,$env:NUGET_PACKAGES,$env:TEMP | Out-Null

# Always publish into an unused directory. Never include a previous installation's settings or keys.
$release = Join-Path $repo "build\release"
if (Test-Path -LiteralPath $release) {
    $release = Join-Path $repo ("build\release-" + (Get-Date -Format "yyyyMMdd-HHmmss-fff"))
}
$dest = Join-Path $release "Freefall"
New-Item -ItemType Directory -Path $dest | Out-Null
dotnet publish (Join-Path $repo "src\Freefall\Freefall.csproj") -c Release -r win-x64 --self-contained true -m:1 -p:UseSharedCompilation=false -p:DebugType=None -o $dest
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Copy-Item -LiteralPath (Join-Path $repo "LICENSE") -Destination $dest
Copy-Item -LiteralPath (Join-Path $repo "docs\QUICKSTART.md") -Destination $dest
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = Join-Path $release "Freefall-Windows-x64.zip"
[System.IO.Compression.ZipFile]::CreateFromDirectory($dest, $zip, [System.IO.Compression.CompressionLevel]::Fastest, $true)
# Publish separately so the standalone EXE can be downloaded without the folder's DLLs.
$standalone = Join-Path $release "standalone"
dotnet publish (Join-Path $repo "src\Freefall\Freefall.csproj") -c Release -r win-x64 --self-contained true -m:1 -p:UseSharedCompilation=false -p:DebugType=None -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o $standalone
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$exe = Join-Path $standalone "Freefall.exe"
$extra = Get-ChildItem -LiteralPath $standalone -File -Recurse | Where-Object { $_.FullName -ne $exe }
if ($extra) { throw "Unexpected standalone dependencies: $($extra.Name -join ', ')" }

foreach ($asset in @($exe, $zip)) {
    $digest = (Get-FileHash -Algorithm SHA256 -LiteralPath $asset).Hash.ToLowerInvariant()
    $line = "$digest  $(Split-Path -Leaf $asset)"
    Set-Content -LiteralPath "$asset.sha256" -Value $line -Encoding ascii
    Write-Host $asset
    Write-Host "$asset.sha256"
}
