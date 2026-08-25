<#
.SYNOPSIS
    Builds P1Z.SPLITSFX, packages dist into a zip, and publishes a GitHub release.

.DESCRIPTION
    Run this from a machine that has VEGAS Pro 23 installed, because the release
    zip includes the VEGAS bridge DLL, which hosted CI runners cannot build.

    The version comes from <Version> in Directory.Build.props, so the git tag,
    the assembly version, and the zip name can never disagree.

.EXAMPLE
    .\scripts\release.ps1
    .\scripts\release.ps1 -Draft
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [switch]$Draft,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$dist = Join-Path $repository 'dist'
$releaseDirectory = Join-Path $repository 'release'

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    throw 'The GitHub CLI (gh) is required. Install it from https://cli.github.com and run "gh auth login".'
}

$propsPath = Join-Path $repository 'Directory.Build.props'
$version = ([xml](Get-Content -LiteralPath $propsPath)).Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "No <Version> found in $propsPath."
}
$tag = "v$version"

$status = git -C $repository status --porcelain
if ($status -and -not $Force) {
    throw "The working tree has uncommitted changes. Commit them so $tag points at the exact released source, or pass -Force."
}

$existingTag = git -C $repository tag --list $tag
if ($existingTag -and -not $Force) {
    throw "Tag $tag already exists. Raise <Version> in Directory.Build.props for a new release."
}

Write-Host "Building $tag..." -ForegroundColor Cyan
& (Join-Path $PSScriptRoot 'publish.ps1') -Configuration $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$bridge = Join-Path $dist 'P1Z.SplitSfx.VegasBridge.dll'
foreach ($required in @((Join-Path $dist 'P1Z.SPLITSFX.exe'), $bridge, (Join-Path $dist 'Install-VEGAS-Bridge.ps1'))) {
    if (-not (Test-Path -LiteralPath $required)) { throw "Expected release file is missing: $required" }
}

New-Item -ItemType Directory -Path $releaseDirectory -Force | Out-Null
$zip = Join-Path $releaseDirectory "P1Z.SPLITSFX-$tag-win-x64.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path (Join-Path $dist '*') -DestinationPath $zip -CompressionLevel Optimal
$sizeMb = [math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 1)
Write-Host "Packaged $zip ($sizeMb MB)" -ForegroundColor Green

if (-not $existingTag) {
    git -C $repository tag -a $tag -m "P1Z.SPLITSFX $tag"
}
git -C $repository push origin $tag

# Built from a single-quoted here-string and handed to gh through a file:
# Windows PowerShell splits a multi-line argument containing quotes when it
# encodes native command arguments, which gh then reads as asset filenames.
$notesTemplate = @'
Self-contained Windows x64 build. No .NET runtime installation is required.

## Install

1. Download `P1Z.SPLITSFX-{TAG}-win-x64.zip` below and extract it anywhere.
2. Run `P1Z.SPLITSFX.exe`. The build is unsigned, so Windows SmartScreen shows
   "Windows protected your PC" on first launch: choose **More info**, then **Run anyway**.
3. Optional, for VEGAS Pro 23 drag-and-drop support, run this from PowerShell in
   the extracted folder and restart VEGAS afterwards:

   `powershell -ExecutionPolicy Bypass -File .\Install-VEGAS-Bridge.ps1`

See the [README](https://github.com/P1-Z/splitsfx#readme) for the full feature and
keyboard reference.
'@

$notesFile = Join-Path $releaseDirectory 'release-notes.md'
Set-Content -LiteralPath $notesFile -Value $notesTemplate.Replace('{TAG}', $tag) -Encoding UTF8

$arguments = @('release', 'create', $tag, $zip, '--title', "P1Z.SPLITSFX $tag", '--notes-file', $notesFile)
if ($Draft) { $arguments += '--draft' }
gh @arguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Published release $tag" -ForegroundColor Green
