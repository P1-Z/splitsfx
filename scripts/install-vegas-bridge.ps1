[CmdletBinding()]
param(
    [string]$BridgeDll
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($BridgeDll)) {
    $BridgeDll = Join-Path $PSScriptRoot 'P1Z.SplitSfx.VegasBridge.dll'
}
$resolvedDll = (Resolve-Path -LiteralPath $BridgeDll).Path
$extensionDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'VEGAS Pro\23.0\Application Extensions'
New-Item -ItemType Directory -Path $extensionDirectory -Force | Out-Null
$destination = Join-Path $extensionDirectory 'P1Z.SplitSfx.VegasBridge.dll'
Copy-Item -LiteralPath $resolvedDll -Destination $destination -Force
Write-Host "Installed SPLITSFX bridge to $destination"

$obsoleteDestination = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'VEGAS\Application Extensions\P1Z.SplitSfx.VegasBridge.dll'
if (Test-Path -LiteralPath $obsoleteDestination) {
    Remove-Item -LiteralPath $obsoleteDestination -Force
}

$vegas = Get-Process -Name 'vegas230' -ErrorAction SilentlyContinue
if ($vegas) {
    Write-Warning 'VEGAS Pro 23 is running. Restart it once so the application extension loads.'
} else {
    Write-Host 'Start VEGAS Pro 23; the resident bridge loads automatically.'
}
