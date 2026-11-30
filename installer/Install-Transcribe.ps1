#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess = $true)]
param(
	[Parameter(Position = 0)]
	[string]$PackagePath,

	[switch]$SkipPrerequisites
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($PackagePath)) {
	$packages = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.msix' -File)
	if ($packages.Count -ne 1) {
		throw 'Pass -PackagePath, or put exactly one transcribe MSIX next to this script.'
	}
	$package = $packages[0]
}
else {
	$package = Get-Item -LiteralPath $PackagePath
}

if ($package.Extension -ine '.msix') {
	throw "The package must be an MSIX file: $($package.FullName)"
}

$signature = Get-AuthenticodeSignature -FilePath $package.FullName
if ($signature.Status -eq 'NotSigned' -or $null -eq $signature.SignerCertificate) {
	throw 'The MSIX is not signed. Install only a signed release from the project releases page.'
}

if (-not $SkipPrerequisites) {
	$winget = Get-Command winget.exe -ErrorAction SilentlyContinue
	if ($null -eq $winget) {
		throw 'WinGet is required to install the runtimes. Install App Installer from Microsoft, then rerun this script.'
	}

	foreach ($packageId in @('Microsoft.DotNet.DesktopRuntime.11', 'Microsoft.WindowsAppRuntime.2')) {
		if ($PSCmdlet.ShouldProcess($packageId, 'Install prerequisite with WinGet')) {
			Write-Host "Installing $packageId ..."
			& $winget.Source install --exact --id $packageId --source winget --accept-source-agreements --accept-package-agreements --silent
			if ($LASTEXITCODE -ne 0) {
				throw "WinGet could not install $packageId (exit code $LASTEXITCODE). Install it manually and rerun this script."
			}
		}
	}
}

if ($PSCmdlet.ShouldProcess($package.FullName, 'Install transcribe')) {
	Add-AppxPackage -Path $package.FullName
	Write-Host 'transcribe was installed successfully.'
}
