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
changes the artifact location.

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
4. The MSI lands in `dist/`.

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
* The `ProductCode` is generated fresh on every build; combined with
  `MajorUpgrade`, installing a newer MSI **removes the previous version**
  first (standard major upgrade). Downgrades are blocked with a message.
* The MSI has **no automatic update channel**: install a newer MSI manually
  (or wrap it in your enterprise deployment / WinGet flow).

## Notes and known gaps

* **Unpackaged launch is not single-instance.** The packaged (MSIX) path uses
  AppInstance activation; a second Start Menu launch of the MSI-installed app
  currently starts a second process (same as running the zip's exe twice).
  Nothing breaks — it's the same behavior as the offline distribution — but a
  mutex guard would be a nice follow-up in `App.xaml.cs`.
* Code signing is a separate CI step (`signtool sign ...`), just like the
  MSIX signing in `release-artifact.yml`; an unsigned MSI shows a SmartScreen
  prompt more readily than the signed MSIX.
* Verified locally: `wix msi validate` (standard ICE suite) is clean, and an
  administrative extraction (`msiexec /a`) contains exactly the publish
  output; the payload itself was smoke-tested (window opens with both
  runtimes present). A full `msiexec /i` install/uninstall/relaunch cycle is
  **not** covered here (needs elevation) and should be exercised once on a
  test machine before the MSI is advertised widely.

## Wiring into CI / releases (not done yet)

The release workflow already builds and validates this project with
`build-msi.ps1`, creates a draft release and uploads exactly
`transcribe-<version>-windows-x64.msi` before publishing. No ZIP or MSIX
assets and no MSIX signing secrets are needed. Code signing the MSI itself with
`signtool` remains a separate deployment follow-up.
