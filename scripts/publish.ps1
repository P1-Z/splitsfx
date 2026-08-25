[CmdletBinding()]
param([string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$output = Join-Path $repository 'dist'

dotnet test (Join-Path $repository 'P1Z.SplitSfx.sln') -c $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

dotnet publish (Join-Path $repository 'src\SplitSfx.App\SplitSfx.App.csproj') -c $Configuration -r win-x64 --self-contained true -o $output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

dotnet build (Join-Path $repository 'src\SplitSfx.VegasBridge\SplitSfx.VegasBridge.csproj') -c $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$bridge = Join-Path $repository "src\SplitSfx.VegasBridge\bin\$Configuration\net48\P1Z.SplitSfx.VegasBridge.dll"
Copy-Item -LiteralPath $bridge -Destination (Join-Path $output 'P1Z.SplitSfx.VegasBridge.dll') -Force
Copy-Item -LiteralPath (Join-Path $repository 'scripts\install-vegas-bridge.ps1') -Destination (Join-Path $output 'Install-VEGAS-Bridge.ps1') -Force
Copy-Item -LiteralPath (Join-Path $repository 'README.md') -Destination (Join-Path $output 'README.md') -Force
Write-Host "Published SPLITSFX to $output"
