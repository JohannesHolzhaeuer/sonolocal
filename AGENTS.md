# AGENTS.md

Guidance for AI coding agents (and humans) working in this repository.

## Project overview

`Sonolocal` is a **Windows desktop app (WinUI 3, .NET 11, Windows App SDK)**
that imports local audio files, transcribes them with **Whisper** (or, per
profile, **Cohere Transcribe 2** through llama.cpp) and summarizes
them with **Llama/Qwen**. Everything runs locally on the machine; nothing leaves it.

Distribution & self-provisioning design:

* The app ships as a **Microsoft Store MSIX** (x64) only — there is no
  distributed MSI and no separate download (a **local MSI** for development
  and testing can be built from `installer/Sonolocal.wxs` with
  `scripts/Build-Msi.ps1`; it is never a release asset). The
  `release-artifact` workflow builds and validates
  the Store submission package (`.msixupload`), uploads it as a workflow
  artifact (`sonolocal-store-<tag>`) for the Partner Center submission and
  creates the GitHub release (release notes with the Store link, no asset).
  The package is framework-dependent (it needs the .NET Desktop Runtime 11
  and declares the Windows App Runtime 2 framework package).
* The package identity Partner Center assigned on the app-name reservation
  (`JohannesHolzhuer.Sonolocal` / `CN=B79B145E-3F1C-4DB9-8004-4F127DA99547`)
  is checked in: `Package.appxmanifest` has the package identity, version and
  descriptions; there is no build-time identity swap.
* On **first start** a **setup wizard** checks the tools, provisions missing
  Whisper/llama runtimes, selects the local models and chooses
  the local recordings directory.
* Runtime tools go to **`%APPDATA%\sonolocal`**; models default to its
  `models` subdirectory, with an optional custom model directory saved in
  `sonolocal.json`. Files needed to **build** anything go to **`%TEMP%\sonolocal`** only.
* At runtime it uses **system-specific binaries/builds**: NVIDIA (CUDA) or
  Vulkan when a compatible GPU is present, CPU otherwise.
* It **recommends models per system** (the models run sequentially, so each
  only has to fit in the RAM on its own: the largest model that fits wins,
  with an 8 GiB headroom) and offers a variety of models with estimated
  execution time and RAM usage; the user can pick any model in the wizard's
  Models step. These environment-wide choices apply to every recording
  (profiles do not select models) and persist in `sonolocal.json`.

**Current feature set:** local audio import via picker, drag/drop or input
directory becomes FLAC in per-recording subdirectories. Local inference then
transcribes it (Whisper, or Transcribe 2 for a profile that selects it) and summarizes it as a
structured **summary card** (title, tinted sections, badges, key figures,
tasks, tags; `summary.md` is rendered from `summary.json`), with optional
speaker attribution/naming, spelling correction and all outputs next to the
audio. The card is copied to OneNote as a picture and rendered to
`summary.png`/`summary.pdf` offline with WebView2; recordings can be reset
(from a chosen step) or deleted to the
Recycle Bin from the library, the profile of a recording is changed from its
tile or from the details view (the shared profile dialog), and the details view
opens from a library tile or at the end of a run. The recordings library
(the start page) has a search box (words match the title, the file name and
the full text of the summary and transcript; `#tag` words match the card's
tags), tag buttons with the number of recordings per tag and a
finished/open status filter; a calendar button opens the monthly view as a
popup (a flyout over the tiles) with a dot on every day that has recordings,
and a click on a day filters the tiles to that day ("Show all days" in the
popup, a click on the chosen day or the clear button next to the calendar
button shows every recording again); every tile names its tags. The
microphone button in the
title bar opens the recordings library from every page (a running run is
cancelled first). The processing page shows the machine's usage
(CPU, GPU, RAM, VRAM, temperatures) with a two-minute history bar, a run
clock with the estimated time left and the spelling errors found so far; an
optional temperature limit first steps the APU's power down at the limit and pauses the tool 5 °C above it. Qwen4 split downloads
and quant selection, cancellation/idempotence and the MSIX (Store) release
packaging are part of this tree.

## Repository layout

```
.
├── Sonolocal.slnx                  # solution (slnx format; maps the App to x64)
├── Directory.Build.props            # shared build settings + the release version
├── package.json / commitlint.config.ts   # dev-only commitlint tooling
├── scripts/                          # Test-Mcdc.ps1 (the MC/DC gate), Build-Msi.ps1 (the local MSI), Generate-Icons.ps1/.py (the SVG icon master -> all raster assets + Store images)
├── installer/Sonolocal.wxs          # the local development MSI (WiX 5; per user, from dist/; never a release asset)
├── src/Sonolocal.Core/             # platform-neutral logic (net11.0) — ALL testable code
│   ├── SystemInfo.cs                # OS/CPU/RAM/GPU detection (P/Invoke + injectable runner)
│   ├── Backends.cs                  # cuda/vulkan/cpu backend selection
│   ├── BuildToolchain.cs            # self-provisioned portable gcc/ninja/cmake/Vulkan build toolchain
│   ├── Diarization.cs               # pyannote GPU selection/driver + RTTM to transcript merge
│   ├── Tools.cs                     # ToolSpec (whisper/llama/ffmpeg/pyannote) + prebuilt asset matching
│   ├── Provisioner.cs               # check / download / build from source / install + DownloadFile delegate
│   ├── ToolUpdates.cs               # installed-tool stable-release checks + build/semver comparison; the pyannote pipeline's Python is checked like a tool
│   ├── Models.cs                    # model catalog (HF repos) + per-system recommendations
│   ├── ModelStore.cs                # model/split-shard download/cache under <modelsDir>/<family>/ + byte snapshots (per percent change and per second, with their time)
│   ├── LlamaRuntime.cs              # Qwen4 version checks + lazy/no-reasoning runtime arguments
│   ├── Recordings.cs                # local audio input, per-recording layout and library listing
│   ├── RecordingLibrary.cs          # the library entries of the start page (title, file name, status, paths, tags) + the full text of a recording
│   ├── LibrarySearch.cs            # the library search: words over title/file name/full text, #tag words and tag buttons, tag counts, status filter, a chosen day
│   ├── LibraryCalendar.cs          # the library's calendar: recordings per day, the six-week month grid, the weekday row
│   ├── ResourceMonitor.cs           # the machine's usage while processing (RAM, CPU, GPU, temperatures) + ResourceHistory for the usage bars
│   ├── TemperatureProbe.cs          # ProcessControl (the running tool process hook) + the temperature probes (ACPI thermal zones via PDH)
│   ├── Nvml.cs / Adlx.cs / Adl.cs  # GPU temperatures through the NVIDIA (NVML) and AMD (ADLX, ADL) driver libraries
│   ├── ThermalThrottle.cs          # the temperature limit in two stages: reduces the APU's power at it, pauses the tool process 5 °C above it (hysteresis); samples the sensors itself during a run
│   ├── PowerStepDown.cs            # the APU power step-down: the Windows power mode / boost / energy preference (no driver, no admin rights) + the recovery file for a crash
│   ├── RunTimer.cs                 # the run clock: elapsed time, estimated total and time left of the run
│   ├── DownloadRate.cs             # a download's speed (10 s window) and time left from the byte snapshots; the display line
│   ├── ProcessingEstimate.cs       # the per-step time estimates a run's clock is built from
│   ├── PythonRelease.cs            # the pipeline's Python: the newest Python 3 minor all pinned packages + ONNX Runtime ship win_amd64 wheels for, then the newest patch with an installer (feeds down → the pinned baseline)
│   ├── Authenticode.cs             # the installer's Authenticode check (WinVerifyTrust) + the expected signer (Python Software Foundation)
│   ├── PyannoteToolchain.cs         # Python (python.org installer, PSF-signed) + torch-free ONNX pipeline venv (CUDA/DirectML/CPU); EnsureAsync replaces an older Python with the resolved one
│   ├── Ffmpeg.cs                    # ffmpeg conversion to FLAC + sentence-clip extraction
│   ├── FfmpegToolchain.cs           # self-provisioning of a pinned ffmpeg build (on demand)
│   ├── Transcriber.cs               # whisper-cli invocation + transcript file handling
│   ├── Transcribe2.cs               # the optional Cohere Transcribe 2 engine (a profile's choice): energy-VAD chunks, the llama-server lifecycle on the loopback interface, /v1/audio/transcriptions requests, loop/cap guards
│   ├── TranscriptionProgress.cs     # per-recording library status + next-step labels
│   ├── TranscriptCorrector.cs       # llama spelling correction
│   ├── Vad.cs                       # whisper VAD settings
│   ├── WhisperPrompt.cs             # initial prompt from recording type and dictionary
│   ├── Summarizer.cs                # llama-cli invocation + prompt build + output extraction
│   ├── SummaryCard.cs              # the structured summary card: model, lenient JSON parser, markdown rendering
│   ├── SummaryCardPrompt.cs        # the card schema instructions (+ optional additional instructions)
│   ├── SummaryCardHtml.cs         # self-contained HTML card (OneNote share + the image/PDF template)
│   ├── SummaryCardPptx.cs        # the card as native shapes on an editable 16:9 PowerPoint slide
│   ├── SummaryCardPptxParts.cs    # the fixed OOXML parts (content types, rels, master/layout/theme)
│   ├── RecordingService.cs          # local input → transcribe → attribute → name → correct → summarize → card
│   ├── RecordingDeleter.cs         # moves a recording to the (injected) trash + forgets its settings
│   ├── RecordingResetter.cs       # moves a recording's generated files to the trash (from the first step or from a chosen step) + forgets its speaker names
│   ├── SpeakerNaming.cs             # the naming dialog's dropdown options (profile pool ∪ the file's saved names)
│   ├── ProcessingException.cs       # processing failure + user-facing hint
│   ├── State.cs                     # EnvironmentState (environment.json, atomic writes)
│   ├── AppPaths.cs                  # well-known dirs + AppState (sonolocal.json, schema 21)
│   ├── SetupService.cs              # orchestrates wizard steps (detection → provisioning); EnsureToolAsync sets up one tool
│   ├── ModelTest.cs                 # "Test model": a short real run of a whisper model (silent WAV) or a llama model (one-line prompt)
│   ├── ProcessRunner.cs             # shared subprocess seam (timeout, both streams, env merge) + CommandRunner/StreamingRunner delegates
│   ├── Executables.cs               # PATH lookup (excluded from coverage)
│   └── AtomicWrite.cs               # atomic JSON state writes
├── src/Sonolocal/              # WinUI 3 UI (net11.0-windows, MSIX, x64)
│   ├── Package.appxmanifest         # Identity Version is build-normalized (never hand-edit)
│   ├── Assets/                      # sonolocal-icon.svg (the icon master: a loudspeaker cut into a house silhouette with sharp edges); all PNG/ICO raster assets are generated from it by the GenerateIcons build target and never committed
│   ├── App.xaml(.cs)                # app entry
│   ├── MainWindow.xaml(.cs)         # hosts the wizard or the workbench (dual mode) + the settings page overlay; the window-procedure hooks (minimum size, mouse Back button on the content's InputSiteWindowClass child)
│   ├── SpeakerNamesDialog.xaml(.cs) # naming + playback panel (WASAPI endpoint selector, seek, pause/resume)
│   ├── CardImageRenderer.cs        # summary.json → summary.png + summary.pdf via an off-screen WebView2 (own STA thread)
│   ├── NativeTrash.cs             # WinRT StorageFolder delete = Recycle Bin (the deleter's trash seam)
│   ├── Settings/                    # the settings page (SettingsPage: a section list on the left like the
│   │                                #   Windows Settings app) + SettingsSection base, SettingsState (the shared
│   │                                #   machine/tool/settings snapshot) and the sections Info, Directories,
│   │                                #   Whisper, Llama, Transcribe2 (the Transcribe 2 model + llama.cpp version check), HuggingFace, Pyannote, Temperature, Profiles; DownloadDisplay (the sections' download bar + speed line)
│   ├── Workbench/                   # WorkbenchPage base + context + FileList helpers;
│   │                                #   Source (library tiles), Detail, ProfileDialog (the "Change profile"
│   │                                #   dialog of one recording), CalendarWidget (the monthly view of the library's calendar, shown as a popup), RecordingActions (folder/OneNote/PDF) and Processing
│   └── Wizard/                      # WizardPage base + Welcome/System/Tools/Models/Recordings/Speakers/Done pages
├── tests/Sonolocal.Core.Tests/     # xunit v3 + coverlet.msbuild (1665 tests)
└── .github/                         # workflows, dependabot, commitlint
```

## Golden rules

1. **Keep testable logic plain.** Anything unit-testable belongs in
   `Sonolocal.Core` (net11.0, no WinUI/Windows-App-SDK imports; OS/network
   I/O goes through injectable seams). The `Sonolocal.App` UI layer is not
   unit-tested (it is excluded from Codecov via `codecov.yml`).
2. **Local only.** Transcription and summarization run locally; no audio,
   transcript or prompt ever leaves the machine (the OpenAI-compatible API
   providers were removed). Network access is limited to downloading
   tools/models or cloning source repos.
3. **Runtime tools go to `%APPDATA%\sonolocal`; build scratch goes to
   `%TEMP%\sonolocal`.** Never drop build files into the working directory
   or the repo.
4. **Do not hand-edit the version.** `Directory.Build.props`
   (`<Version>`) is the release-please source of truth (release-type
   `simple`, see the `extra-files` xml entries in
   `release-please-config.json`, which also updates the appxmanifest). The
   MSIX `Identity Version` is **normalized by the build** to `<Version>.0`
   (the `SyncAppxVersion` inline task in `Sonolocal.csproj`); the
   checked-in appxmanifest value is a placeholder. The CI "version files in
   sync" pre-flight enforces this.
5. **`dist/` is the single build output directory.** All build/publish
   output of every project goes to `dist/` (flat, identical for Debug and
   Release, incl. the MSIX under `dist/AppPackages/`), and all intermediate
   (obj) files go to `%TEMP%\sonolocal-build` — both configured in
   `Directory.Build.props`. The test project is the one exception and
   builds to `dist/tests/`: coverlet scans the test output directory for
   the assemblies to report on, so a shared directory would pull an
   unrelated `Sonolocal.dll` into the coverage report (0% module,
   breaking the 100% line threshold). Gitignored, never committed.

## How to build

The build needs **Python 3 + Pillow** (`python -m pip install pillow`): the
`GenerateIcons` target in `Sonolocal.csproj` rasterizes
`src/Sonolocal/Assets/sonolocal-icon.svg` into every PNG/ICO asset
(incrementally, only when the SVG or generator changed). The Store listing
images (`store/images/`) are generated only at release time
(`pwsh scripts/Generate-Icons.ps1 -Store`; the `release-artifact` workflow
uploads them as `sonolocal-store-images-<tag>`). Generated images are
gitignored, never committed.

```bash
dotnet build Sonolocal.slnx                                   # whole solution (App builds as x64 via the slnx platform mapping)
# → dist/Sonolocal.exe (same location for Debug and Release; normal builds
# are self-contained in both .NET and the Windows App SDK, so no runtime
# installation is needed; keep the generated DLLs beside the exe)
dotnet publish src/Sonolocal/Sonolocal.csproj -c Release -p:Platform=x64 -r win-x64 -p:SelfContained=false -p:WindowsAppSDKSelfContained=false -p:PublishAppxPackage=true -p:UapAppxPackageBuildMode=StoreUpload -p:AppxPackageSigningEnabled=false "-p:VsInstallRoot=<Visual Studio directory>"
# → dist/AppPackages/Sonolocal_<version>.0_x64.msixupload (the Store submission package; the
#   symbol conversion needs mspdbcmf.exe from Visual Studio's C++ tools, and under
#   dotnet publish the packaging targets only find it through VsInstallRoot —
#   the release workflow resolves it with vswhere)
pwsh scripts/Build-Msi.ps1                                    # the local development MSI (WiX 5; builds the solution first, -SkipBuild packages dist/ as it is)
# → dist/msi/Sonolocal_<version>_x64.msi: installs per user without administrator rights
#   to %LOCALAPPDATA%\Sonolocal (msiexec /i <msi> /qn); never a release asset
```

## How to test

```bash
dotnet test tests/Sonolocal.Core.Tests/Sonolocal.Core.Tests.csproj
dotnet test tests/Sonolocal.Core.Tests/Sonolocal.Core.Tests.csproj -p:CollectCoverage=true
pwsh scripts/Test-Mcdc.ps1    # after the coverage run: the MC/DC gate
```

The test project runs coverlet.msbuild with `<Threshold>100</Threshold>`
(line, minimum): **below 100 % line coverage of `Sonolocal.Core` the test
run fails** — the same floor Codecov's `patch` check enforces on PRs.
Coverage is a merge gate: `codecov.yml` additionally requires no project
decrease vs. the base branch, and ignores `src/Sonolocal/**`.

Test-suite conventions (keep them when adding tests):

* No real network: all `Provisioner`/fetch paths are exercised with the
  injectable `fetchJson`/`downloadFile`/`runner` seams (fake JSON, fake
  archives). A test that hits api.github.com is a bug (rate limits make CI
  flaky).
* PATH manipulation (fake `git`/`cmake` binaries) must save and
  restore the original PATH in `try/finally` (or a `PathScope`).
* Tests create scratch under `%TEMP%\sonolocal-tests`; a real `tar.exe`
  exists on this machine and on `windows-latest` (used for `.tar.gz` cases).
* `[ExcludeFromCodeCoverage]` is reserved for genuine OS/network seams
  (system queries, file I/O that cannot be faked). Keep the rest at 100 %.
* Codecov's `patch` check counts **partially covered lines** (a line where
  not all branches are taken) as misses, so new/changed lines must have every
  branch covered — check `condition-coverage` per line in the cobertura
  report, not just the line/branch totals (coverlet's header total can be
  < 100 % through orphan branches that no line carries).
* The **MC/DC gate** (`pwsh scripts/Test-Mcdc.ps1`, a CI step right after the
  coverage run) fails when any decision line of the cobertura report shows
  below 100 % condition coverage. No .NET tool measures MC/DC directly; for
  short-circuit `&&`/`||` every IL branch is one condition's outcome, so a
  fully covered decision demonstrates each condition flipping its result
  with the others held — i.e. MC/DC. Bitwise `&`/`|` on bool operands
  (always evaluated, no IL branches) and compiler-generated orphan branches
  that no source line carries are invisible to it — avoid the former, ignore
  the latter (there are no bitwise bool conditions in Core today).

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
  validation (the MSIX must be `Sonolocal_<version>.0_x64.msix`). The
  unsigned test MSIX is uploaded as a workflow artifact from PRs. `codeql.yml`
  (CodeQL, build-less C#) provides the code scanning results the `main`
  ruleset requires.
- Every action is pinned to a full-length commit SHA with its version in a
  comment (`uses: actions/checkout@<40 hex> # v7`): GitHub refuses tag
  references in this repository. Dependabot (`github-actions`) updates the
  pins; never replace a SHA by a tag.
- release-please runs in **manifest mode** and reads all settings from
  `release-please-config.json` (`packages` at `.`). Never pass the action a
  `release-type` input: with that input set the action ignores the config
  file entirely (no `bump-minor-pre-major`, no `extra-files`).
- Merging the release-please PR into `main` bumps
  `Directory.Build.props` + `Package.appxmanifest` + `CHANGELOG.md`.
  Release-please does not create the GitHub release itself;
  `release-please.yml` detects the new version and `release-artifact.yml`
  builds and validates the **Store submission package** (`.msixupload`, built
  on windows-latest because the symbol conversion needs Visual Studio's
  `mspdbcmf.exe`). The workflow uploads it as a workflow artifact
  (`sonolocal-store-<tag>`) and creates the GitHub release right away with
  the Store link at the top of its release notes — the release carries no
  asset, because the app is installed from the Store (the Store-signed MSIX
  only exists after certification and is not distributed through GitHub).
  Publishing the version in the Store is manual: submit the artifact in
  Partner Center (Submission > Packages). The separate CI packaging test
  artifact is not a release asset; no signing secrets are involved anywhere
  (the Store signs).

## When adding a feature

1. Put logic in `src/Sonolocal.Core/` (plain, testable modules) and add
   tests in `tests/Sonolocal.Core.Tests/` (100 % line coverage of new
   lines).
2. Provisioned local tooling (whisper/llama) is invoked via subprocess/env at
   runtime, never as a NuGet dependency of Core.
3. Update `README.md` (and `CHANGELOG.md` via the conventional commit).
4. Use a Conventional Commit message.

## Toolchain notes (this machine / CI)

* .NET 11 SDK; Windows App SDK 2.7.0 + `Microsoft.Windows.SDK.BuildTools
  10.0.26100.4654`; TFM `net11.0-windows10.0.26100.0` (App only). NAudio 2.2.1
  provides per-sample audio playback in the speaker-naming dialog.
* The app ships as a **Microsoft Store MSIX** only (there is no distributed
  MSI; `installer/` + `scripts/Build-Msi.ps1` build a local development MSI
  from `dist/`, per user, that is never a release asset). The
  package identity Partner Center assigned (`JohannesHolzhuer.Sonolocal`,
  publisher `CN=B79B145E-3F1C-4DB9-8004-4F127DA99547`) is checked in.
  Always clean the App obj directory and publish output before a
  framework-dependent publish: a stale self-contained `includedFrameworks`
  runtime config must never replace the required `frameworks` section (the
  apphost then asks for an already installed .NET runtime). CI's packaging
  validation enforces this.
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
  `dist/Sonolocal.exe` (plain `dotnet build`) bundles both the .NET and
  Windows App runtimes and starts without installing either runtime. Keep the
  generated DLLs beside the exe and copy the full `dist/` folder for an
  unpackaged development run. Verifying the UI without a screenshot: query the UI Automation
  tree (PrintWindow renders WinUI 3 client areas black).
* MSIX packaging: `dotnet build` does NOT produce the MSIX; you need
  `dotnet publish -p:PublishAppxPackage=true` (output in `dist/AppPackages/`).
  CI MSIX publishes pass `-r win-x64 -p:SelfContained=false
  -p:WindowsAppSDKSelfContained=false`, so the package declares the Windows
  App Runtime dependency instead of bundling it. The app references only the
  WinUI, Runtime, and DWrite Windows App SDK components; the all-in-one
  package would add unused AI/ML, Search, and Widgets payloads. Offline
  publishes explicitly set both self-contained properties to `true`. The
  Store submission package is the same publish plus
  `-p:UapAppxPackageBuildMode=StoreUpload -p:AppxPackageSigningEnabled=false`
  (the identity is checked in, so no identity properties exist). The
  `.msixupload` store container bundles the package with its symbol package,
  so the symbol conversion (needs `mspdbcmf.exe`, shipped with Visual Studio
  on `windows-latest`) must run - a bare .NET SDK machine can build the
  sideload MSIX but not the container. The unpacked StoreUpload layout is
  `dist/Upload/`; the container itself lands in `dist/AppPackages/`.
* **Keep `WindowsAppSdkDeploymentManagerInitialize` off** (set in
  `Sonolocal.csproj`): the app uses no Main/Singleton packages, and the
  default auto-initializer runs a WinRT call in a module initializer before
  `Main`'s `[STAThread]` takes effect, initializing COM in the MTA so
  `Application.Start` fails with `RPC_E_WRONG_THREAD` (0x8001010E) and the
  packaged app exits immediately (the self-contained unpackaged build
  defaults it off and starts fine, so only a packaged launch reproduces it).
* **The manifest's `Application` must use
  `EntryPoint="Windows.FullTrustApplication"`** (with
  `uap10:TrustLevel="mediumIL"` / `RuntimeBehavior="packagedClassicApp"`
  and the `runFullTrust` `rescap:Capability`): an activatable-class
  entry point such as `Sonolocal.App.App` makes Windows treat the
  package as a UWP app, and `Application.Start` fails with
  `RPC_E_WRONG_THREAD` (0x8001010E) before the first window - the
  Store builds 0.21.3-0.22.1 all crashed this way, with `runFullTrust`
  already present and the apartment STA at module load. CI and the
  release workflow validate the packaged manifest for both. The
  unpackaged build needs no package identity, so only a packaged
  launch reproduces the failure.
