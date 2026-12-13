#Requires -Version 5.1
<#
.SYNOPSIS
	Builds the framework-dependent transcribe MSI into dist/.

.DESCRIPTION
	Publishes Transcribe.App framework-dependent and unpackaged (the same
	payload shape as the release MSIX: no .NET runtime, no Windows App SDK
	runtime), harvests the publish output into WiX components, and builds
	TranscribeMsi.wixproj / Product.wxs with the WiX MSBuild SDK.

	Prerequisites: the .NET 11 SDK. The WiX SDK (v7, with explicit EULA acceptance)
	and its UI extension are restored from NuGet automatically.

.PARAMETER Configuration
	Build configuration, default Release.

.PARAMETER Version
	Product version (x.y.z). Defaults to <Version> in Directory.Build.props.

.PARAMETER SkipPublish
	Reuses the publish output of a previous run (fast rebuild after WiX
	source edits only).

.PARAMETER OutputPath
	Defaults to <repo>\dist\transcribe-<version>-windows-x64.msi, matching
	the other release asset names. A relative path resolves against the
	current directory (the release workflow passes a bare asset filename
	that must land in the repository root it checks out).
#>
[CmdletBinding()]
param(
	[string]$Configuration = 'Release',

	[string]$Version,

	[switch]$SkipPublish,

	[string]$OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

# ----- version (same source of truth as the other release artifacts) -----
if ([string]::IsNullOrWhiteSpace($Version)) {
	$match = Select-String -Path (Join-Path $repoRoot 'Directory.Build.props') -Pattern '<Version>([^<]+)</Version>'
	if ($null -eq $match) {
		throw 'Could not read <Version> from Directory.Build.props; pass -Version.'
	}
	$Version = $match.Matches[0].Groups[1].Value
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
	throw "Version '$Version' must be MAJOR.MINOR.PATCH (e.g. 1.2.3)."
}

# ----- paths: scratch in %TEMP%\transcribe, artifact in dist/ -----
# %TEMP% can be an 8.3 short path (GitHub runners set TEMP to
# C:\Users\RUNNER~1\AppData\Local\Temp). Canonicalize it to the long form:
# Get-ChildItem reports FileInfo.FullName in the long form, so harvesting
# against a short-form directory cuts the publish prefix mid-word - the
# relative paths all gained a bogus "sh\" prefix (the tail of "publish"),
# and the short-form PayloadDir made WiX unable to find any payload file.
try {
	$tempRoot = (Get-Item -LiteralPath $env:TEMP -Force).FullName
} catch {
	$tempRoot = $env:TEMP
}
$scratch = Join-Path $tempRoot 'transcribe\msi'
$publishDir = Join-Path $scratch 'publish'
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
	$OutputPath = Join-Path $repoRoot "dist\transcribe-$Version-windows-x64.msi"
} elseif (-not [System.IO.Path]::IsPathRooted($OutputPath)) {
	# A relative -OutputPath (the release workflow passes a bare asset
	# filename) resolves against the current directory: the caller then finds
	# the artifact where it looks for it. Resolving here also guarantees a
	# non-empty parent below - Split-Path of a bare filename would be empty.
	$OutputPath = Join-Path (Get-Location).Path $OutputPath
}
New-Item -ItemType Directory -Path $scratch -Force | Out-Null
New-Item -ItemType Directory -Path (Split-Path $OutputPath -Parent) -Force | Out-Null

# ----- publish: framework-dependent, unpackaged -----
if (-not $SkipPublish) {
	# runtimeconfig.json is generated per publish mode. A previous self-contained
	# build must never leak into a framework-dependent payload (or the apphost
	# insists on a local hostpolicy.dll and asks for .NET that is already present).
	Remove-Item -LiteralPath (Join-Path $env:TEMP 'transcribe-build\obj\Transcribe.App') -Recurse -Force -ErrorAction SilentlyContinue
	Remove-Item -LiteralPath $publishDir -Recurse -Force -ErrorAction SilentlyContinue
	Write-Host 'Publishing Transcribe.App (framework-dependent) ...'
	& dotnet publish (Join-Path $repoRoot 'src\Transcribe.App\Transcribe.App.csproj') `
		-c $Configuration -p:Platform=x64 -r win-x64 `
		-p:SelfContained=false -p:WindowsAppSDKSelfContained=false `
		-p:WindowsPackageType=None -o $publishDir --nologo -v:q
	if ($LASTEXITCODE -ne 0) {
		throw 'dotnet publish failed.'
	}
}
$exe = Join-Path $publishDir 'Transcribe.App.exe'
if (-not (Test-Path -LiteralPath $exe)) {
	throw "Publish output not found at $exe; run without -SkipPublish."
}
$windowIcon = Join-Path $publishDir 'Assets\app.ico'
if (-not (Test-Path -LiteralPath $windowIcon)) {
	throw "The Window icon payload is missing at $windowIcon; check Transcribe.App.csproj publish metadata."
}

# ----- harvest: one deterministic component per file -----
function Get-StableGuid([string]$seed) {
	$md5 = [System.Security.Cryptography.MD5]::Create()
	try {
		$bytes = $md5.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($seed))
	}
	finally { $md5.Dispose() }
	$hex = ($bytes[0..15] | ForEach-Object { $_.ToString('X2') }) -join ''
	return "$($hex.Substring(0, 8))-$($hex.Substring(8, 4))-$($hex.Substring(12, 4))-$($hex.Substring(16, 4))-$($hex.Substring(20, 12))"
}

function Get-XmlSafe([string]$value) {
	return $value.Replace('&', '&amp;').Replace('<', '&lt;').Replace('>', '&gt;').Replace('"', '&quot;')
}

$usedIds = @{}
function New-FileId([string]$prefix, [string]$seed) {
	$id = $prefix + ($seed -replace '[^A-Za-z0-9]', '_')
	$i = 1
	while ($usedIds.ContainsKey($id)) { $id = $prefix + ($seed -replace '[^A-Za-z0-9]', '_') + "_$i"; $i++ }
	$usedIds[$id] = $true
	return $id
}

Write-Host 'Harvesting publish output into Files.wxs ...'
$files = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File | Sort-Object FullName)
$components = [System.Text.StringBuilder]::new()
$directories = @{}
foreach ($file in $files) {
	$relative = $file.FullName.Substring($publishDir.Length + 1)
	$relativeDir = Split-Path $relative -Parent
	$dirId = 'APPLICATIONFOLDER'
	if ($relativeDir) {
		# Nested payload folders are not needed today (the publish output is
		# flat) but stay supported for future dependency changes.
		if (-not $directories.ContainsKey($relativeDir)) {
			$directories[$relativeDir] = New-FileId 'dir_' $relativeDir
		}
		$dirId = $directories[$relativeDir]
	}
	$componentId = New-FileId 'cmp_' $relative
	$fileId = New-FileId 'fil_' $relative
	$guid = Get-StableGuid "transcribe\$relative"
	[void]$components.AppendLine("      <Component Id=`"$componentId`" Guid=`"`{$guid}`" Directory=`"$dirId`">")
	[void]$components.AppendLine("        <File Id=`"$fileId`" Source=`"`$(var.PayloadDir)\$(Get-XmlSafe $relative)`" KeyPath=`"yes`" />")
	[void]$components.AppendLine('      </Component>')
}

$wxs = [System.Text.StringBuilder]::new()
[void]$wxs.AppendLine('<?xml version="1.0" encoding="UTF-8"?>')
[void]$wxs.AppendLine('<!-- GENERATED by build-msi.ps1; do not edit. One component per publish')
[void]$wxs.AppendLine('     output file; GUIDs are deterministic (MD5 of the relative path), so')
[void]$wxs.AppendLine('     repair and major-upgrade behavior stays stable across builds. -->')
[void]$wxs.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
[void]$wxs.AppendLine('  <Fragment>')
if ($directories.Count -gt 0) {
	[void]$wxs.AppendLine('    <DirectoryRef Id="APPLICATIONFOLDER">')
	foreach ($entry in $directories.GetEnumerator()) {
		$name = Split-Path $entry.Key -Leaf
		[void]$wxs.AppendLine("      <Directory Id=`"$($entry.Value)`" Name=`"$(Get-XmlSafe $name)`" />")
	}
	[void]$wxs.AppendLine('    </DirectoryRef>')
}
[void]$wxs.AppendLine('    <ComponentGroup Id="PayloadComponents">')
[void]$wxs.Append($components.ToString())
[void]$wxs.AppendLine('    </ComponentGroup>')
[void]$wxs.AppendLine('  </Fragment>')
[void]$wxs.AppendLine('</Wix>')
$filesWxs = Join-Path $scratch 'Files.wxs'
Set-Content -LiteralPath $filesWxs -Value $wxs.ToString() -Encoding UTF8

# ----- MIT license as RTF for the install wizard's license dialog -----
$licenseRtf = Join-Path $scratch 'license.rtf'
$escaped = foreach ($line in (Get-Content (Join-Path $repoRoot 'LICENSE'))) {
	$line.Replace('\', '\\').Replace('{', '\{').Replace('}', '\}')
}
$rtf = '{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0\fswiss Arial;}}\fs18' + (($escaped | ForEach-Object { "$_`par" }) -join "`r`n") + "`r`n}"
Set-Content -LiteralPath $licenseRtf -Value $rtf -Encoding ASCII

# ----- build (MSBuild SDK; Product.wxs sits next to the .wixproj,
# FilesWxs is the harvested payload) -----
Write-Host "Building MSI for version $Version ..."
$wixProj = Join-Path $PSScriptRoot 'TranscribeMsi.wixproj'
$appIcon = Join-Path $repoRoot 'src\Transcribe.App\Assets\app.ico'
$setupDialogImage = Join-Path $PSScriptRoot 'Assets\SetupDialog.png'
$setupBannerImage = Join-Path $PSScriptRoot 'Assets\SetupBanner.png'
# BaseIntermediateOutputPath/MSBuildProjectExtensionsPath must be global
# properties (set before Microsoft.Common.props); overrides roots in
# Directory.Build.props so bin/obj land in %TEMP%\transcribe, not the repo.
$objDir = Join-Path $scratch 'wixproj-obj\'
& dotnet build $wixProj -c Release --nologo `
	-p:Platform=x64 `
	-p:Version=$Version `
	-p:PayloadDir=$publishDir `
	-p:AppIcon=$appIcon `
	-p:LicenseRtf=$licenseRtf `
	-p:SetupDialogImage=$setupDialogImage `
	-p:SetupBannerImage=$setupBannerImage `
	-p:FilesWxs=$filesWxs `
	-p:BaseIntermediateOutputPath=$objDir `
	-p:MSBuildProjectExtensionsPath=$objDir `
	-p:AcceptEula=wix7
if ($LASTEXITCODE -ne 0) {
	throw "dotnet build of TranscribeMsi.wixproj failed (exit code $LASTEXITCODE)."
}

Copy-Item -LiteralPath (Join-Path $scratch 'out\TranscribeMsi.msi') -Destination $OutputPath -Force
$sizeMb = [math]::Round((Get-Item -LiteralPath $OutputPath).Length / 1MB, 1)
Write-Host "MSI OK: $OutputPath ($sizeMb MB, $($files.Count) payload files)"
