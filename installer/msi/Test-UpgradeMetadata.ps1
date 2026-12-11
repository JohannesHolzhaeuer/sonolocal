#Requires -Version 5.1
<#
.SYNOPSIS
    Verifies the update contract of the generated MSI without installing it.
.DESCRIPTION
    Checks that older installations are removed and replaced after a successful
    install transaction, same-version products and equal-version files are
    replaced, existing user installations take precedence on failure, newer
    products are detected as downgrades, and the UpgradeCode is stable. Uses the
    read-only Windows Installer COM API; installs/uninstalls nothing.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$MsiPath,

    [string]$RuntimeConfigPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$MsiPath = (Resolve-Path -LiteralPath $MsiPath).Path
$expectedUpgradeCode = '{D1C62901-3FF3-4305-B7AF-EA97FE67F1B1}'

$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($MsiPath, 0))
try {
    $view = $database.OpenView("SELECT `Value` FROM `Property` WHERE `Property` = 'ProductCode'")
    $view.Execute()
    $productCode = [string]$view.Fetch().StringData(1)
    $view.Close()
    $view = $database.OpenView("SELECT `Value` FROM `Property` WHERE `Property` = 'ProductVersion'")
    $view.Execute()
    $productVersion = [string]$view.Fetch().StringData(1)
    $view.Close()
    $view = $database.OpenView("SELECT `Value` FROM `Property` WHERE `Property` = 'UpgradeCode'")
    $view.Execute()
    $upgradeCode = [string]$view.Fetch().StringData(1)
    $view.Close()
    if ([string]::IsNullOrWhiteSpace($productCode)) { throw 'ProductCode is missing.' }
    if (-not $expectedUpgradeCode.Equals([string]$upgradeCode, [StringComparison]::OrdinalIgnoreCase)) {
        throw "UpgradeCode changed: expected $expectedUpgradeCode, got $upgradeCode"
    }

    $view = $database.OpenView('SELECT `VersionMin`, `VersionMax`, `Attributes`, `Remove` FROM `Upgrade`')
    try {
        $view.Execute()
        $upgradeRows = @()
        while ($null -ne ($row = $view.Fetch())) {
            $attributes = $row.IntegerData(3)
            $upgradeRows += [pscustomobject]@{
                VersionMin = $row.StringData(1)
                VersionMax = $row.StringData(2)
                MigrateFeatures = [bool]($attributes -band 0x0001)
                OnlyDetect = [bool]($attributes -band 0x0002)
                VersionMaxInclusive = [bool]($attributes -band 0x0200)
                Remove = $row.StringData(4)
            }
        }
    }
    finally { $view.Close() }

    $removedOld = @($upgradeRows | Where-Object {
        ((-not $_.VersionMin) -and $_.VersionMax -eq $productVersion -and $_.MigrateFeatures -and (-not $_.OnlyDetect) -and (-not $_.Remove))
    })
    if ($removedOld.Count -ne 1) {
        throw "Expected exactly one record that removes/replaces older $productVersion installations; found $($removedOld.Count)."
    }
    if (-not $removedOld[0].VersionMaxInclusive) {
        throw 'Same-version upgrades are not detected: VersionMaxInclusive is missing.'
    }

    $view = $database.OpenView("SELECT `Value` FROM `Property` WHERE `Property` = 'REINSTALLMODE'")
    try {
        $view.Execute()
        $row = $view.Fetch()
        if ($null -eq $row) { throw 'REINSTALLMODE is missing.' }
        $reinstallMode = $row.StringData(1)
        if ($reinstallMode -cnotmatch 'e' -or $reinstallMode -cmatch '[adopv]') {
            throw "REINSTALLMODE must replace equal-version files without forcing all files; found '$reinstallMode'."
        }
    }
    finally { $view.Close() }

    $blockedNewer = @($upgradeRows | Where-Object {
        ($_.VersionMin -eq $productVersion -and (-not $_.VersionMax) -and $_.OnlyDetect -and (-not $_.Remove))
    })
    if ($blockedNewer.Count -ne 1) {
        throw "Expected exactly one downgrade-detection record for $productVersion; found $($blockedNewer.Count)."
    }

    $view = $database.OpenView("SELECT * FROM `RegLocator` WHERE `Signature_` = 'TranscribeInstallLocationSearch'")
    try {
        $view.Execute()
        $row = $view.Fetch()
        if ($null -eq $row) { throw 'The saved installation-location search is missing.' }
        if ($row.StringData(1) -ne 'TranscribeInstallLocationSearch') { throw 'Unexpected install-location signature.' }
        if ($row.IntegerData(2) -ne 2) { throw 'InstallLocation must be read from HKLM.' }
        if ($row.StringData(3) -ne 'SOFTWARE\Johannes Holzhäuer\transcribe') { throw 'Unexpected install-location registry key.' }
        if ($row.StringData(4) -ne 'InstallLocation') { throw 'Unexpected install-location registry value name.' }
        $locationType = $row.IntegerData(5)
        if (($locationType -band 0x000f) -ne 0) { throw 'The saved location must be searched as a directory.' }
        if (($locationType -band 0x0010) -ne 0x0010) { throw 'The saved location must be searched in the 64-bit registry view.' }
    }
    finally { $view.Close() }

    $view = $database.OpenView("SELECT `Value` FROM `Property` WHERE `Property` = 'SecureCustomProperties'")
    try {
        $view.Execute()
        $row = $view.Fetch()
        if ($null -eq $row) { throw 'SecureCustomProperties is missing.' }
        if ($row.StringData(1).Split(';') -notcontains 'APPLICATIONFOLDER') {
            throw 'APPLICATIONFOLDER is missing from SecureCustomProperties.'
        }
    }
    finally { $view.Close() }

    $view = $database.OpenView("SELECT * FROM `InstallExecuteSequence` WHERE `Action` = 'RemoveExistingProducts'")
    try {
        $view.Execute()
        $row = $view.Fetch()
        if ($null -eq $row) { throw 'RemoveExistingProducts is missing from InstallExecuteSequence.' }
        $schedule = $row.StringData(3)
        # MSI's InstallExecute action id, used by WiX for Schedule=afterInstallExecute.
        if ($schedule -ne '6501') {
            throw "Expected RemoveExistingProducts after InstallExecute (6501), but found '$schedule'."
        }
    }
    finally { $view.Close() }

    if (-not [string]::IsNullOrWhiteSpace($RuntimeConfigPath)) {
        $runtime = Get-Content -Raw -LiteralPath (Resolve-Path -LiteralPath $RuntimeConfigPath) | ConvertFrom-Json
        $options = $runtime.runtimeOptions
        $properties = $options.PSObject.Properties.Name
        if ($properties -notcontains 'frameworks') {
            throw 'The MSI payload is self-contained: runtimeOptions.frameworks is missing from Transcribe.App.runtimeconfig.json.'
        }

        if ($properties -contains 'includedFrameworks') {
            throw 'The runtime config mixes self-contained includedFrameworks with framework-dependent frameworks; publish from a clean intermediate directory.'
        }

        $names = @($options.frameworks | ForEach-Object { $_.name })
        if ($names -notcontains 'Microsoft.NETCore.App' -or $names -notcontains 'Microsoft.WindowsDesktop.App') {
            throw 'The runtime config must require both the .NET runtime and the .NET Desktop Runtime.'
        }
    }

    Write-Output "Upgrade metadata OK: ProductVersion $productVersion; update uses afterInstallExecute; older installations and equal-version files replaced; downgrades blocked."
    if (-not [string]::IsNullOrWhiteSpace($RuntimeConfigPath)) {
        Write-Output 'Framework-dependent runtime metadata OK: the apphost uses the installed .NET Desktop Runtime.'
    }
}
finally {
    # COM objects are released when the PowerShell process exits.
}
