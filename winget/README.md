# winget manifest

Sonolocal is published to the [Windows Package Manager (winget)](https://github.com/microsoft/winget-pkgs)
as `JohannesHolzhaeuer.Sonolocal` from the **Store-signed MSIX** of a release.

`templates/` holds the three manifest files of a version with `{{PLACEHOLDERS}}`:

| Template | Filled with |
| --- | --- |
| `JohannesHolzhaeuer.Sonolocal.installer.yaml` | `{{VERSION}}`, `{{RELEASE_DATE}}`, `{{INSTALLER_URL}}`, `{{INSTALLER_SHA256}}`, `{{SIGNATURE_SHA256}}`, `{{PACKAGE_FAMILY_NAME}}` |
| `JohannesHolzhaeuer.Sonolocal.locale.en-US.yaml` | `{{VERSION}}` |
| `JohannesHolzhaeuer.Sonolocal.yaml` | `{{VERSION}}` |

## Finishing a release

The release workflow builds the Store submission package (`.msixupload`), uploads
it as a workflow artifact and creates the GitHub release as a **draft**. Then:

1. Download the workflow artifact (`sonolocal-store-<tag>`) and submit the
   `.msixupload` in Partner Center (Submission > Packages).
2. Wait for the Store certification.
3. Download the Store-signed MSIX from Partner Center (Submission > Packages).
4. Run the generator with it:

   ```powershell
   pwsh scripts/New-WingetManifest.ps1 -MsixPath <downloads>\Sonolocal_<version>.0_x64.msix
   ```

   The script verifies the package (identity, publisher, version, signature)
   against the checked-in `Package.appxmanifest`, attaches it to the draft
   release, publishes the release, renders the manifests from the templates,
   validates them with `winget validate` (when winget is installed), commits
   them onto a branch of the `JohannesHolzhaeuer/winget-pkgs` fork and opens the
   pull request to `microsoft/winget-pkgs`. Every step is idempotent; a second
   run attaches nothing new and finds the existing pull request.

   To only check a package and look at the rendered manifests (under
   `%TEMP%\sonolocal-winget\manifests`), add `-ManifestOnly`. To leave the
   release alone (it must already be published, because the winget validation
   downloads the installer), add `-SkipRelease`.

The package family name (`JohannesHolzhuer.Sonolocal_<publisher id>`) is derived
from the package's publisher the way Windows does it; it matches the value on
Partner Center's *Product identity* page.

## Manifest notes

* `InstallerType: msix` with `PackageFamilyName` and `SignatureSha256`: winget
  uses the family name to detect the installed package and the signature hash
  to verify the Store signature, so the package installs without any trust
  configuration on the target machine.
* The dependencies (`Microsoft.DotNet.DesktopRuntime.11`,
  `Microsoft.WindowsAppRuntime.2`) are the runtimes the framework-dependent
  package needs; keep their minimum versions in sync with the app.
* The description is local-only (no cloud APIs); keep it in sync with
  `README.md`.
