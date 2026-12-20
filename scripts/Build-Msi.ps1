# Builds a local MSI of Sonolocal (per user, x64) from the unpackaged
# self-contained build in dist/.
#
# Sonolocal ships as a Microsoft Store MSIX only; this installer is a
# development artifact, never a release asset. It installs the dist/ build
# (with the .NET and Windows App runtimes bundled) without administrator
# rights to %LOCALAPPDATA%\Sonolocal with a Start Menu shortcut. The app's
# data in %APPDATA%\sonolocal (tools, models, settings) is shared with the
# Store version and is not touched by the uninstall. See installer/Sonolocal.wxs.
#
# The version is the release-please-managed <Version> of
# Directory.Build.props (never hand-edit it). The payload is dist/ except
# its packaging scratch; the MSI lands in dist/msi/.
#
#   pwsh scripts/Build-Msi.ps1             # builds the solution first
#   pwsh scripts/Build-Msi.ps1 -SkipBuild   # packages dist/ as it is
#
# Needs the WiX 5 toolset on the PATH (dotnet tool install -g wix).

param(
    [switch]$SkipBuild,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $repo 'dist'
$wxs = Join-Path $repo 'installer\Sonolocal.wxs'

$props = Get-Content (Join-Path $repo 'Directory.Build.props') -Raw
if ($props -notmatch '<Version>(\d+\.\d+\.\d+)</Version>') {
    throw 'no <Version> (major.minor.patch) found in Directory.Build.props'
}
$version = $Matches[1]

if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
    throw 'the WiX toolset is not on the PATH - install it with: dotnet tool install -g wix'
}

if (-not $SkipBuild) {
    Write-Host "building the solution ($Configuration) ..."
    dotnet build (Join-Path $repo 'Sonolocal.slnx') -c $Configuration --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        throw 'the build failed'
    }
}
if (-not (Test-Path (Join-Path $dist 'Sonolocal.exe'))) {
    throw "no dist\Sonolocal.exe - build the solution first (or run without -SkipBuild)"
}

# the payload is a copy of dist/ without its packaging scratch (the MSIX
# builds, the test output and the MSI's own output folder); it is staged
# with the other build scratch, never in the repository
$stage = Join-Path ([System.IO.Path]::GetTempPath()) 'sonolocal-build\msi\payload'
if (Test-Path $stage) {
    Remove-Item $stage -Recurse -Force
}
New-Item $stage -ItemType Directory -Force | Out-Null
$scratch = 'AppPackages', 'Upload', 'tests', 'win-x64', 'msi'
Get-ChildItem $dist |
    Where-Object { $scratch -notcontains $_.Name -and $_.Name -notlike 'store-*' } |
    Copy-Item -Destination $stage -Recurse -Force

$outDir = Join-Path $dist 'msi'
New-Item $outDir -ItemType Directory -Force | Out-Null
# an older build of the same version would otherwise be overwritten in place
$msi = Join-Path $outDir "Sonolocal_${version}_x64.msi"
if (Test-Path $msi) {
    Remove-Item $msi -Force
}

Write-Host "building $msi ..."
wix build $wxs -arch x64 -d "Version=$version" -d "Payload=$stage" -out $msi -pdbtype none
if ($LASTEXITCODE -ne 0) {
    throw 'wix build failed'
}

$size = [math]::Round((Get-Item $msi).Length / 1MB, 1)
Write-Host "Sonolocal $version (x64, per user): $msi ($size MB)"
Write-Host 'install: msiexec /i <msi>   uninstall: msiexec /x <msi>'
