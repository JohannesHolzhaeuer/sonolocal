# transcribe MSI installer (framework-dependent)

This folder contains a small [WiX Toolset](https://wixtoolset.org/) project
that builds the **MSI (Windows Installer)** used as the only release asset.
It packages a framework-dependent publish of the app with these properties:

* **Framework-dependent:** the MSI carries only the app — the framework-dependent,
  unpackaged publish output of `Transcribe.App`
  (no .NET runtime, no Windows App SDK runtime).
* **Per-machine:** installs to `Program Files\transcribe` (elevated), with
  optional Start Menu (selected by default) and desktop (cleared by default)
  shortcuts, an Add/Remove Programs entry, and clean uninstall. App state stays
  per-user in `%APPDATA%\transcribe` as usual.
* **Prerequisites:** .NET Desktop Runtime 11 and Windows App
  Runtime 2. They are not bundled. If .NET is missing, the apphost shows
  Windows' normal dialog offering its download at first launch; a missing
  Windows App Runtime fails at startup (see `%APPDATA%\transcribe\crash.log`).

There is deliberately **no install-time launch condition** for the runtimes:
neither exposes a stable registry or file marker that an MSI search can test
reliably (the .NET shared framework folder is version-suffixed, the Windows App
Runtime only appears in the package-state repository, and MSI searches cannot
wildcard subkeys). A false-negative condition would block valid installations,
so prerequisites are documented here instead of enforced at install time.

## Install prerequisites

Install the two runtime prerequisites through WinGet:

```powershell
winget install --exact --id Microsoft.DotNet.DesktopRuntime.11
winget install --exact --id Microsoft.WindowsAppRuntime.2
```

## Build

```powershell
pwsh installer/msi/build-msi.ps1
```

Output: `dist\transcribe-<version>-windows-x64.msi` (about 9 MB), using the
release version from `Directory.Build.props` (override with `-Version`).

Useful options: `-SkipPublish` reuses the last publish output for fast WiX-only
iterations; `-Configuration Debug` builds the Debug variant; `-OutputPath`
changes the artifact location (relative paths resolve against the current
directory).

How it works:

1. `dotnet publish` of `src/Transcribe.App` with `SelfContained=false`,
   `WindowsAppSDKSelfContained=false`, and `WindowsPackageType=None`
   (framework-dependent, unpackaged) into `%TEMP%\transcribe\msi\publish`.
2. The publish output is harvested into `Files.wxs`: one component per file,
   with **deterministic component GUIDs** (MD5 of the relative path) so repair
   and upgrade tracking is stable across builds.
3. `TranscribeMsi.wixproj` (`WixToolset.Sdk`) is built with
   `dotnet build -p:Platform=x64`, restoring the WiX SDK and the UI extension
   from NuGet on first use. bin/obj go to `%TEMP%\transcribe\msi` as well.
4. `remove-item` of the project obj directory and the publish output guarantees
   that no self-contained `runtimeconfig.json` leaks into this framework-dependent
   payload. The final config must contain `runtimeOptions.frameworks` for both
   `Microsoft.NETCore.App` and `Microsoft.WindowsDesktop.App`. The app's EXE then
   uses the installed runtimes instead of looking for `hostpolicy.dll` locally.
5. The MSI lands in `dist/`.

## WiX version: v7 with explicit EULA acceptance

The project uses **WiX 7.0.0** for both `WixToolset.Sdk` and
`WixToolset.UI.wixext`. `build-msi.ps1` passes **`-p:AcceptEula=wix7`** so the
mandatory WiX EULA is accepted explicitly during each build. WiX also has the
[Open Source Maintenance Fee](https://wixtoolset.org/osmf/): organizations with
more than $10,000 annual revenue are expected to sponsor the `wixtoolset`
GitHub organization. Review those terms when deploying the MSI commercially
and keep the SDK/extension versions consistent.

## Upgrade behavior

* `UpgradeCode` is fixed (`D1C62901-…`) — **never change it**, it links all
  versions of this installer.
* The `ProductCode` is generated fresh on every build. `MajorUpgrade` detects an
  existing installation through the stable `UpgradeCode` and **replaces the
  previous version instead of installing side-by-side**.
* `AllowSameVersionUpgrades="yes"` also recognizes a package with the **same
  semantic version but a different ProductCode** as a real update, not a second
  side-by-side installation. `Test-UpgradeMetadata.ps1` verifies the associated
  `VersionMaxInclusive` flag.
* `REINSTALLMODE=emus` extends MSI's default file rules to replace equal-version
  files (`e`). Rebuilt assemblies can have different content despite sharing a
  release FileVersion such as `0.16.0.0`; the default `o` would leave the old
  binaries in place during a same-version upgrade.
* `Schedule="afterInstallExecute"` installs the new version before removing old
  components. If the upgrade transaction fails, removal is rolled back and the
  previous installation stays available. Installation state in `%APPDATA%` is
  never migrated or deleted. Downgrades are detected and blocked with a message.
* The MSI has **no automatic update channel**: install a newer MSI manually
  (or wrap it in your enterprise deployment / WinGet flow).

`Test-UpgradeMetadata.ps1` verifies this contract directly in the generated MSI
through the read-only Windows Installer COM API: stable UpgradeCode, predecessor
replacement with migration of feature states, same-version product and file
replacement, downgrade detection and the 6501/`afterInstallExecute` scheduling.
`release-artifact.yml` runs it on every release MSI. Run locally with:

```powershell
pwsh installer/msi/Test-UpgradeMetadata.ps1 -MsiPath dist/transcribe-<version>-windows-x64.msi `
  -RuntimeConfigPath "$env:TEMP\transcribe\msi\publish\Transcribe.App.runtimeconfig.json"
```

## Install location and updates

The installer does **not** reset an existing custom install directory during an
upgrade. `APPLICATIONFOLDER` first evaluates `InstallLocation` under
`HKLM\SOFTWARE\Johannes Holzhäuer\transcribe` using a 64-bit
`RegistrySearch Type="directory"`. If that directory still exists, the upgrade
runs there (for example `D:\app\transcribe`). If no saved directory exists, it
falls back to `ProgramFiles64Folder/transcribe`, normally
`C:\Program Files\transcribe`. The registry value is already recorded by each
installation and is reused on subsequent upgrades.

The release metadata test also checks this location search and its presence in
`SecureCustomProperties`, alongside the major-upgrade and downgrade behavior.

## Notes and known gaps

* **Unpackaged launch is not single-instance.** The packaged (MSIX) path uses
  AppInstance activation; a second Start Menu launch of the MSI-installed app
  currently starts a second process (same as running the zip's exe twice).
  Nothing breaks — it's the same behavior as the offline distribution — but a
  mutex guard would be a nice follow-up in `App.xaml.cs`.
* Code signing is a separate CI step (`signtool sign ...`), just like the
  MSIX signing in `release-artifact.yml`; an unsigned MSI shows a SmartScreen
  prompt more readily than the signed MSIX.
* Verified locally: `wix msi validate` (standard ICE suite) is clean, an
  administrative extraction (`msiexec /a`) contains exactly the publish output,
  and an equal-version MSI upgrade replaced the payload in a preserved custom
  installation directory. The installed application subsequently opened and
  stayed responsive. The uninstall path is **not** covered by that smoke test.

## Wiring into CI / releases

The release workflow already builds and validates this project with
`build-msi.ps1`, creates a draft release and uploads exactly
`transcribe-<version>-windows-x64.msi` before publishing. No ZIP or MSIX
assets and no MSIX signing secrets are needed. Code signing the MSI itself with
`signtool` remains a separate deployment follow-up.
