# AGENTS.md

Guidance for AI coding agents (and humans) working in this repository.

## Project overview

`transcribe` is a **Windows desktop app (WinUI 3, .NET 11, Windows App SDK,
packaged MSIX)** that transcribes audio **locally with Whisper** and
summarizes the result **locally with a Llama model**. Nothing leaves the
machine.

The project is **not associated with Plaud**, and is not endorsed or sponsored
by Plaud. Keep this independence notice in the README, app UI, package metadata,
and any future Microsoft Store listing. Plaud device/cloud support is optional
interoperability, not an official Plaud product.

Distribution & self-provisioning design:

* The primary app download is a **signed, framework-dependent packaged MSIX**
  (x64, about 12 MiB), built with `dotnet publish -r win-x64
  -p:SelfContained=false -p:WindowsAppSDKSelfContained=false
  -p:PublishAppxPackage=true`. The companion `installer/Install-Transcribe.ps1`
  installs the .NET Desktop Runtime 11 and Windows App Runtime 2 through
  WinGet before installing the MSIX; it never trusts a certificate itself.
  Self-contained offline zips remain release fallbacks.
* The MSIX manifest contains both package and application descriptions and
  references the complete app-list, tile, Store, badge, and splash assets in
  `src/Transcribe.App/Assets/`. Store screenshots, promotional artwork, and
  the optional 300×300 listing icon are Partner Center uploads, not package
  assets. Keep the Plaud independence notice in both manifest descriptions.
* On **first start** it shows a **setup wizard** that checks whether all
  needed tools are available and downloads or builds the missing ones
  (Whisper with GPU support, a Llama runtime, ...).
* Runtime tools go to **`%APPDATA%\transcribe`**; models default to its
  `models` subdirectory, with an optional custom model directory saved in
  `transcribe.json`. Files needed to **build** anything go to **`%TEMP%\transcribe`** only.
* At runtime it uses **system-specific binaries/builds**: NVIDIA (CUDA) or
  Vulkan when a compatible GPU is present, CPU otherwise.
* It **recommends models per system** (the models run sequentially, so each
  only has to fit in the RAM on its own: the largest model that fits wins,
  with an 8 GiB headroom) and offers a variety of models with estimated
  execution time and RAM usage; the user can pick any model in the wizard's
  Models step. These environment-wide choices apply to every recording
  (profiles do not select models) and persist in `transcribe.json`.

**Current step:** the setup wizard (GUI parity to the old Python
`transcribe doctor`: system detection, backend selection, whisper.cpp /
llama.cpp provisioning, model recommendations, plus the recordings-directory
setup and the optional self-provisioning of the plaude CLI and the official
Plaud cloud CLI) **and the recordings workbench**: recordings arrive from
three sources — the Plaud Note device (plaude CLI, BLE or USB), audio files
from the machine (moved into the recordings directory as FLAC, converting
non-FLAC sources with a self-provisioned ffmpeg first), and the Plaud cloud
(the official @plaud-ai/cli hands out a 24-hour presigned URL); each lands in
its own subdirectory, is transcribed with whisper and
summarized with a Llama model, both written next to the audio. Later steps:
polishing (progress reporting, interruption handling, model re-download UX).

## Repository layout

```
.
├── Transcribe.slnx                  # solution (slnx format; maps the App to x64)
├── Directory.Build.props            # shared build settings + the release version
├── package.json / commitlint.config.ts   # dev-only commitlint tooling
├── installer/Install-Transcribe.ps1     # WinGet prerequisite bootstrapper for the signed MSIX
├── src/Transcribe.Core/             # platform-neutral logic (net11.0) — ALL testable code
│   ├── SystemInfo.cs                # OS/CPU/RAM/GPU detection (P/Invoke + injectable runner)
│   ├── Backends.cs                  # cuda/vulkan/cpu backend selection
│   ├── BuildToolchain.cs            # self-provisioned portable gcc/ninja/cmake/Vulkan build toolchain
│   ├── Diarization.cs               # pyannote GPU selection/driver + RTTM to transcript merge
│   ├── Tools.cs                     # ToolSpec (whisper/llama/plaud/ffmpeg/plaud-cloud) + prebuilt asset matching
│   ├── Provisioner.cs               # check / download / build from source / install + DownloadFile delegate
│   ├── ToolUpdates.cs               # installed-tool stable-release checks + build/semver comparison
│   ├── Models.cs                    # model catalog (HF repos) + per-system recommendations
│   ├── ModelStore.cs                # model download/cache under <modelsDir>/<family>/ + byte progress
│   ├── Plaud.cs                     # plaude CLI invocations, per-recording layout, JSON parsing, exit codes
│   ├── PlaudToolchain.cs            # self-provisioning of Rust + plaude (stub patch, cargo)
│   ├── PlaudCloud.cs                # official @plaud-ai/cli contract: command builders, table/URL parsing, exit codes
│   ├── PlaudCloudToolchain.cs       # self-provisioning of Node.js + @plaud-ai/cli (pinned, npm --prefix)
│   ├── PyannoteToolchain.cs         # pinned Python 3.14 + torch-free ONNX pipeline venv (CUDA/DirectML/CPU)
│   ├── Ffmpeg.cs                    # ffmpeg conversion to FLAC + sentence-clip extraction
│   ├── FfmpegToolchain.cs           # self-provisioning of a pinned ffmpeg build (on demand)
│   ├── Transcriber.cs               # whisper-cli invocation + transcript file handling
│   ├── TranscriptionProgress.cs     # per-recording library status + next-step labels
│   ├── TranscriptCorrector.cs       # llama spelling correction
│   ├── Vad.cs                       # whisper VAD settings
│   ├── WhisperPrompt.cs             # initial prompt from recording type and dictionary
│   ├── Summarizer.cs                # llama-cli invocation + prompt build + output extraction
│   ├── RecordingService.cs          # workbench orchestration (device/import/cloud → transcribe → attribute → name → summarize)
│   ├── SpeakerNaming.cs             # the naming dialog's dropdown options (profile pool ∪ the file's saved names)
│   ├── ProcessingException.cs       # processing failure + user-facing hint
│   ├── State.cs                     # EnvironmentState (environment.json, atomic writes)
│   ├── AppPaths.cs                  # well-known dirs + PlaudState (transcribe.json, schema 15)
│   ├── SetupService.cs              # orchestrates wizard steps (detection → provisioning)
│   ├── ProcessRunner.cs             # shared subprocess seam (timeout, both streams, env merge) + CommandRunner/StreamingRunner delegates
│   ├── Executables.cs               # PATH lookup (excluded from coverage)
│   └── AtomicWrite.cs               # atomic JSON state writes
├── src/Transcribe.App/              # WinUI 3 UI (net11.0-windows, MSIX, x64)
│   ├── Package.appxmanifest         # Identity Version is build-normalized (never hand-edit)
│   ├── Assets/                      # MSIX app-list, tile, Store, badge, splash, and EXE icons
│   ├── App.xaml(.cs)                # app entry
│   ├── MainWindow.xaml(.cs)         # hosts the wizard or the workbench (dual mode) + the settings pages
│   ├── SpeakerNamesDialog.xaml(.cs) # naming + playback panel (WASAPI endpoint selector, seek, pause/resume)
│   ├── Settings/                    # non-modal settings pages shown over the current page:
│   │                                #   environment check + setup, profiles (SettingsPage base)
│   ├── Workbench/                   # wizard-like workbench: WorkbenchPage base + context +
│   │                                #   FileList helpers; Source (imported library) /
│   │                                #   Device/Cloud/Local (checkbox file lists with
│   │                                #   per-file profiles) /Processing pages
│   └── Wizard/                      # WizardPage base + Welcome/System/Tools/Models/Recordings/Speakers/Done pages
├── tests/Transcribe.Core.Tests/     # xunit v3 + coverlet.msbuild (935 tests)
└── .github/                         # workflows, dependabot, commitlint
```

## Golden rules

1. **Keep testable logic plain.** Anything unit-testable belongs in
   `Transcribe.Core` (net11.0, no WinUI/Windows-App-SDK imports; OS/network
   I/O goes through injectable seams). The `Transcribe.App` UI layer is not
   unit-tested (it is excluded from Codecov via `codecov.yml`).
2. **Local-only.** Transcription and summarization never call cloud APIs. No
   audio or transcript may leave the machine; the only network access is
   downloading prebuilt tools from GitHub releases / cloning source repos —
   plus, for the *optional* Plaud cloud source, fetching the user's own
   recordings from Plaud's servers (user-initiated; the token and telemetry
   are kept under the app's control, see `PlaudCloudToolchain`).
3. **Runtime tools go to `%APPDATA%\transcribe`; build scratch goes to
   `%TEMP%\transcribe`.** Never drop build files into the working directory
   or the repo.
4. **Do not hand-edit the version.** `Directory.Build.props`
   (`<Version>`) is the release-please source of truth (release-type
   `simple`, see the `extra-files` xml entries in
   `release-please-config.json`, which also updates the appxmanifest). The
   MSIX `Identity Version` is **normalized by the build** to `<Version>.0`
   (the `SyncAppxVersion` inline task in `Transcribe.App.csproj`); the
   checked-in appxmanifest value is a placeholder. The CI "version files in
   sync" pre-flight enforces this.
5. **`dist/` is the single build output directory.** All build/publish
   output of every project goes to `dist/` (flat, identical for Debug and
   Release, incl. the MSIX under `dist/AppPackages/`), and all intermediate
   (obj) files go to `%TEMP%\transcribe-build` — both configured in
   `Directory.Build.props`. The test project is the one exception and
   builds to `dist/tests/`: coverlet scans the test output directory for
   the assemblies to report on, so a shared directory would pull an
   unrelated `Transcribe.App.dll` into the coverage report (0% module,
   breaking the 100% line threshold). Gitignored, never committed.

## How to build

```bash
dotnet build Transcribe.slnx                                   # whole solution (App builds as x64 via the slnx platform mapping)
# → dist/Transcribe.App.exe (same location for Debug and Release; normal builds
# are self-contained in both .NET and the Windows App SDK, so no runtime
# installation is needed; keep the generated DLLs beside the exe)
dotnet publish src/Transcribe.App/Transcribe.App.csproj -c Release -p:Platform=x64 -r win-x64 -p:SelfContained=false -p:WindowsAppSDKSelfContained=false -p:PublishAppxPackage=true
# → dist/AppPackages/Transcribe.App_<version>.0_x64_Test/Transcribe.App_<version>.0_x64.msix
#   (framework-dependent; declares Microsoft.WindowsAppRuntime.2 and needs .NET Desktop Runtime 11)
dotnet publish src/Transcribe.App/Transcribe.App.csproj -c Release -p:Platform=x64 -r win-x64 -p:SelfContained=true \
  -p:WindowsAppSDKSelfContained=true -p:WindowsPackageType=None
# → dist/publish/ (the folder the release zip is made from; self-contained,
# ships the .NET and the Windows App SDK runtimes, so it runs on a clean
# machine; WindowsPackageType=None is overridden per publish, never in the
# csproj, or the MSIX build breaks)
dotnet publish src/Transcribe.App/Transcribe.App.csproj -c Release -p:Platform=x64 -r win-x64 -p:SelfContained=true \
  -p:WindowsAppSDKSelfContained=true -p:WindowsPackageType=None -p:PublishSingleFile=true
# → dist/publish/ with a SINGLE Transcribe.App.exe and no DLLs (the
# single-file release artifact)
```

## How to test

```bash
dotnet test tests/Transcribe.Core.Tests/Transcribe.Core.Tests.csproj
dotnet test tests/Transcribe.Core.Tests/Transcribe.Core.Tests.csproj -p:CollectCoverage=true
```

The test project runs coverlet.msbuild with `<Threshold>100</Threshold>`
(line, minimum): **below 100 % line coverage of `Transcribe.Core` the test
run fails** — the same floor Codecov's `patch` check enforces on PRs.
Coverage is a merge gate: `codecov.yml` additionally requires no project
decrease vs. the base branch, and ignores `src/Transcribe.App/**`.

Test-suite conventions (keep them when adding tests):

* No real network: all `Provisioner`/fetch paths are exercised with the
  injectable `fetchJson`/`downloadFile`/`runner` seams (fake JSON, fake
  archives). A test that hits api.github.com is a bug (rate limits make CI
  flaky).
* PATH manipulation (fake `git`/`cmake`/`plaude` binaries) must save and
  restore the original PATH in `try/finally` (or a `PathScope`).
* Tests create scratch under `%TEMP%\transcribe-tests`; a real `tar.exe`
  exists on this machine and on `windows-latest` (used for `.tar.gz` cases).
* `[ExcludeFromCodeCoverage]` is reserved for genuine OS/network seams
  (system queries, file I/O that cannot be faked). Keep the rest at 100 %.
* Codecov's `patch` check counts **partially covered lines** (a line where
  not all branches are taken) as misses, so new/changed lines must have every
  branch covered — check `condition-coverage` per line in the cobertura
  report, not just the line/branch totals (coverlet's header total can be
  < 100 % through orphan branches that no line carries).

## Commit & release conventions

- Commits and PR titles **must** follow
  [Conventional Commits](https://www.conventionalcommits.org/) (`feat:`,
  `fix:`, `chore:`, `ci:`, `docs:`, `refactor:`, `test:`…), enforced by
  commitlint. Run locally with `npm ci && npx commitlint --from main --to HEAD`.
- One feature per PR, **squash-merge only** into `main`; never push to `main`.
- `feat:` → minor bump, `fix:` → patch bump, `feat!:`/`BREAKING CHANGE:` →
  major (pre-1.0, breaking bumps stay minor via `bump-minor-pre-major`).
- Every PR/push runs `ci.yml` (windows-latest): version pre-flight, solution
  build, `dotnet test` with coverlet → Codecov, and a framework-dependent
  `dotnet publish` MSIX with artifact-name, runtime-dependency, and payload
  validation (the MSIX must be `Transcribe.App_<version>.0_x64.msix`). The
  unsigned test MSIX is uploaded as a workflow artifact from PRs.
- release-please runs in **manifest mode** and reads all settings from
  `release-please-config.json` (`packages` at `.`). Never pass the action a
  `release-type` input: with that input set the action ignores the config
  file entirely (no `bump-minor-pre-major`, no `extra-files`).
- Merging the release-please PR into `main` bumps
  `Directory.Build.props` + `Package.appxmanifest` + `CHANGELOG.md`.
  Release-please does not create the GitHub release itself;
  `release-please.yml` detects the new version and `release-artifact.yml`
  builds a **signed framework-dependent MSIX**, the WinGet prerequisite
  installer, and the two self-contained offline zips. The MSIX is validated
  for its signature, `Microsoft.WindowsAppRuntime.2` dependency, and absence
  of unused AI/ML payloads. The workflow requires the
  `TRANSCRIBE_CERT_BASE64` and (if needed) `TRANSCRIBE_CERT_PASSWORD`
  repository secrets, writes the PFX only to the runner temp directory, and
  removes it in an `always()` cleanup step. It creates a **draft** release,
  uploads all four assets, and then publishes it (releases are immutable, so
  assets cannot be added later). The unsigned test MSIX is still built and
  uploaded as a workflow artifact by `ci.yml`.

## When adding a feature

1. Put logic in `src/Transcribe.Core/` (plain, testable modules) and add
   tests in `tests/Transcribe.Core.Tests/` (100 % line coverage of new
   lines).
2. Provisioned local tooling (whisper/llama) is invoked via subprocess/env at
   runtime, never as a NuGet dependency of Core.
3. Update `README.md` (and `CHANGELOG.md` via the conventional commit).
4. Use a Conventional Commit message.

## Toolchain notes (this machine / CI)

* .NET 11 SDK; Windows App SDK 2.7.0 + `Microsoft.Windows.SDK.BuildTools
  10.0.26100.4654`; TFM `net11.0-windows10.0.26100.0` (App only). NAudio 2.2.1
  provides per-sample audio playback in the speaker-naming dialog.
* The slnx maps the App project to `x64` (built-in C# projects otherwise map
  to AnyCPU, which the MSIX tooling rejects); Core and the tests build as
  Any CPU. Build the solution without `-p:Platform`.
* WinUI 3 XAML gotchas: `Window` has no Width/Height/MinWidth/MinHeight; a
  XAML root must match its code-behind base class (wizard pages derive from
  `WizardPage`, so the XAML root is `<wz:WizardPage>`). A `{ThemeResource}`
  that does not exist in WinUI 3 fail-fasts the app at XAML load with
  0xC0000409 and NO stderr (build succeeds; the app dies within a second of
  start) — verify brush names against the WinUI 3 token list, not UWP (e.g.
  the opaque window background is `SolidBackgroundFillColorBaseBrush`;
  `SolidFillColorDefaultBrush` is UWP-only).
* The main window is created from `AppInstance.Activated` (packaged, single
  instance) **and** from `OnLaunched` (unpackaged dev runs never fire the
  activation event); `App.CreateWindow`'s null guard keeps both paths from
  opening a second window. Keep that dual path if you touch `App.xaml.cs`.
* The unpackaged dev build runs anywhere: the csproj sets `RuntimeIdentifier`,
  `SelfContained`, and `WindowsAppSDKSelfContained`, so
  `dist/Transcribe.App.exe` (plain `dotnet build`) bundles both the .NET and
  Windows App runtimes and starts without installing either runtime. Keep the
  generated DLLs beside the exe. For a portable single-folder copy, use the
  self-contained offline publish command above with `-o <tmp>` and start the
  exe. Verifying the UI without a screenshot: query the window's UI Automation
  tree (PrintWindow renders WinUI 3 client areas black).
* MSIX packaging: `dotnet build` does NOT produce the MSIX; you need
  `dotnet publish -p:PublishAppxPackage=true` (output in `dist/AppPackages/`).
  Release/CI MSIX publishes pass `-r win-x64 -p:SelfContained=false
  -p:WindowsAppSDKSelfContained=false`, so the package declares the Windows
  App Runtime dependency instead of bundling it. The app references only the
  WinUI, Runtime, and DWrite Windows App SDK components; the all-in-one
  package would add unused AI/ML, Search, and Widgets payloads. Offline
  publishes explicitly set both self-contained properties to `true`.
