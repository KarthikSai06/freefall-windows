[CmdletBinding(PositionalBinding = $false)]
param(
    [ValidateSet("Debug", "Release")]
    [Parameter()]
    [string]$Configuration = "Release",
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ForwardArgs
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot

& (Join-Path $PSScriptRoot "build.ps1") -Configuration $Configuration | Out-Null
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$buildRoot = if ($env:FreefallBuildRoot) { $env:FreefallBuildRoot } else { Join-Path $RepoRoot "build" }
$exe = Join-Path $buildRoot "bin\Freefall\$Configuration\net10.0-windows\Freefall.exe"
if (-not $ForwardArgs -or $ForwardArgs.Count -eq 0) {
    Start-Process -FilePath $exe # Interactive tray and command bar
} else {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.UseShellExecute = $false
    if ($psi.PSObject.Properties['ArgumentList']) {
        foreach ($argument in $ForwardArgs) { $psi.ArgumentList.Add($argument) }
    } else {
        $quoted = foreach ($a in $ForwardArgs) {
            if ($a -eq "" -or $a -match '[\s"]') {
                '"' + (($a -replace '(\\+)"', '$1$1\"') -replace '(\\+)$', '$1$1' -replace '(?<!\\)"', '\"') + '"'
            } else {
                $a
            }
        }
        $psi.Arguments = ($quoted -join " ")
    }
    $p = [System.Diagnostics.Process]::Start($psi)
    $p.WaitForExit()
    exit $p.ExitCode
}
