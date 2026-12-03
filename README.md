# transcribe

A Windows desktop app (WinUI 3) that takes recordings — from a
[Plaud Note] voice recorder, from the Plaud cloud, or from audio files that
are already on the machine — and **transcribes them locally with [Whisper]**
and **summarizes the result locally with a Llama model**. Transcription and
summarization never leave the machine: no cloud APIs for the audio or the
transcript (the cloud source only fetches your own recordings, when you ask).

> **Independent project:** transcribe is **not associated with Plaud**, and is
> not endorsed or sponsored by Plaud. Plaud and Plaud Note are trademarks of
> their respective owners. Plaud devices and the Plaud cloud are optional
> interoperability sources; local audio files can be used without any Plaud
> product or account.

[Plaud Note]: https://plaud.ai
[Whisper]: https://github.com/ggerganov/whisper.cpp

On first start the app walks you through a **setup wizard** that checks the
environment and provisions whatever is missing, so that afterwards
transcription and summarization run fully offline.

## Distribution & self-provisioning

The primary download is a **signed, framework-dependent Windows x64 MSIX**
(about 12 MiB). The app does not bundle the .NET Desktop Runtime or the
Windows App Runtime, so those two prerequisites are installed separately and
kept up to date by Windows/WinGet.

1. Download `transcribe-<version>-windows-x64.msix` and the matching
   `transcribe-<version>-windows-x64-install.ps1` into the same folder.
2. Run the installer in PowerShell:

   ```powershell
   powershell -NoProfile -File .\transcribe-<version>-windows-x64-install.ps1
   ```

   The script finds the MSIX, checks that it is signed, installs
   `Microsoft.DotNet.DesktopRuntime.11` and `Microsoft.WindowsAppRuntime.2`
   with WinGet, and then runs `Add-AppxPackage`. WinGet is supplied by the
   Microsoft **App Installer**; if it is missing, install App Installer first.
   The script never installs or trusts a certificate. The release signing
   certificate must already be trusted by Windows (or by your organization’s
   normal certificate-deployment process).

The prerequisites can also be installed manually before opening the MSIX:

```powershell
winget install --exact --id Microsoft.DotNet.DesktopRuntime.11
winget install --exact --id Microsoft.WindowsAppRuntime.2
Add-AppxPackage .\transcribe-<version>-windows-x64.msix
```

The MSIX is suitable for a WinGet `msix` manifest with those two package
dependencies. Publishing an app listing to the separate
`microsoft/winget-pkgs` repository is a release/submission step; the direct
installer above works without such a listing.

The package includes the Windows app-list, tile, Store, badge, and splash-screen
icon assets at their supported DPI sizes, together with package and application
descriptions in `src/Transcribe.App/Package.appxmanifest`. The descriptions
retain the Plaud independence notice. Microsoft Store screenshots, promotional
artwork, and the optional 300×300 Store listing icon are uploaded separately in
Partner Center; they are not MSIX manifest assets.

For offline or advanced installations, each release also retains two
self-contained downloads (no runtime installation or certificate required):

* **`transcribe-<version>-windows-x64.zip`** — a folder with
  `Transcribe.App.exe` plus the .NET and Windows App SDK runtimes: extract
  and run.
* **`transcribe-<version>-windows-x64-singlefile.zip`** — a single
  `Transcribe.App.exe` without any DLLs next to it (slightly slower start,
  simplest to handle).

On first start the app detects the system and checks whether
all needed tools are available,
downloading or building whatever is missing (Whisper with GPU support, a Llama
runtime, ...). Runtime tools live in `%APPDATA%\transcribe`; models default to
its `models` subdirectory but can be stored in a custom directory. Files needed
to *build* anything go to `%TEMP%\transcribe` only.

At runtime the app uses system-specific binaries and builds:

* **GPU backends** (per tool, since whisper.cpp and llama.cpp do not support
  the same runtimes): NVIDIA (CUDA) when an NVIDIA GPU is present; on Intel
  systems llama.cpp uses the Intel SYCL backend (the prebuilt binaries ship
  their oneAPI runtime) while whisper.cpp runs on Vulkan or the CPU (whisper.cpp
  has no SYCL build); otherwise Vulkan when the runtime is available, CPU
  otherwise.
* **Model recommendations**: Whisper and Llama model sizes are recommended
  based on the machine (e.g. one set for < 16 GB RAM, another for < 32 GB RAM),
  with a variety of models listed together with their estimated execution time
  and RAM usage.

## Setup wizard

The first start opens a guided wizard that mirrors what the old
`transcribe doctor` command did, plus the Plaud Note setup:

1. **System** — detects OS, CPU, RAM and GPUs (NVIDIA via `nvidia-smi`,
   Intel via the video-adapter list) and lets you pick the runtime backend
   per tool (`auto`, `cuda`, `sycl`, `vulkan`, `cpu`; default: auto-detect;
   the SYCL option is only offered for llama).
2. **Tools** — checks whether
   [whisper.cpp](https://github.com/ggerganov/whisper.cpp) and
   [llama.cpp](https://github.com/ggerganov/llama.cpp) are installed, and
   downloads the matching prebuilt binary into the base directory. When
   upstream ships none for the OS/arch/backend, the tool builds from source
   with a fully self-provisioned, portable toolchain (a MinGW GCC compiler,
   Ninja and CMake are downloaded on the fly — no `git`, no system compiler
   or SDK needed; the CUDA backend still requires the NVIDIA CUDA toolkit).
   Tools are tied to the backend they were built for: when a later run picks
   a different backend, the wizard flags the stale builds and replaces them
   (on Windows, a Vulkan whisper means a source build, since upstream ships
   no Windows Vulkan prebuilts). Pinned downloads (ffmpeg, Node.js, Python,
   and the models) are verified against their SHA-256 checksums before they
   are used.
3. **Models** — recommends a Whisper and a Llama model for the machine (by RAM
   tier and GPU VRAM); any other model can be picked. The language of the
   recordings (default: auto-detect) is chosen here as well: it is passed to
   whisper (`-l`) instead of auto-detection, and it steers the recommendation
   - for a non-English language the English-centric Llama 3.2 models are
   skipped in favor of the multilingual Qwen3 models (all whisper models are
   multilingual, so the whisper choice is language-blind). The models run one
   after the other, never in parallel, so each only has to fit in the RAM on
   its own - the largest model that does wins (whisper large-v3 already on a
   32 GiB machine). The step shows the full model catalog with estimated
   runtime and RAM usage; the choices are the environment-wide defaults for
   every recording (profiles do not select models). The model directory can
   also be changed here (default: `%APPDATA%\transcribe\models`); Whisper and
   Llama subfolders are created below it. Changing it does not move existing
   models, so previously downloaded models can be copied over manually.
4. **Recordings** — chooses where recordings are saved (default: a
   `transcribe` subfolder of the Documents folder) and the pull backend
   (Bluetooth Low Energy or USB). The external
   [plaude](https://github.com/Sumatoshi-tech/plaude-cli) CLI is checked, and
   when it is missing it can be provisioned right there: a Rust toolchain
   (rustup) is installed into the temp area and plaude is built from source
   with small Windows patches (its Bluetooth `auth bootstrap` flow and its
   BlueZ/`bluer` dependency are Linux-only; `plaude auth set-token` is the
   cross-platform alternative).
   The same step also offers the optional **Plaud cloud CLI** (a pinned
   Node.js distribution plus the official
   [@plaud-ai/cli](https://www.npmjs.com/package/@plaud-ai/cli), about 90 MB)
   for the cloud recordings source.

5. **Speakers** — optional *speaker attribution*: when enabled, every
   transcript line is labeled with the speaker who talked then
   (`Speaker 1: ...`), using the pyannote speaker-diarization pipeline
   ([pyannote.audio](https://github.com/pyannote/pyannote-audio), the
   `speaker-diarization-community-1` model), which runs fully locally. The
   pipeline is self-provisioned on demand using pinned Python 3.14.7 and a clean
   virtual environment with ONNX Runtime and the torch-free
   `pyannote-onnx-community` pipeline (pinned source commit), including its
   VBx/PLDA clustering. No interpreter from `PATH` or PyTorch package is used.
   It selects **CUDA for NVIDIA** and **DirectML for Windows AMD/Intel GPUs**,
   with CPU fallback when no supported GPU is detected or the GPU run fails.
   Provisioning supplies the matching ONNX Runtime, including CUDA/cuDNN
   packages, to avoid a manual CUDA toolkit installation. The manifest records
   the provider, and a hardware/backend change or a legacy torch installation
   automatically provisions a clean ONNX environment. Because this is an
   independent port, long-form speaker counts can differ from the upstream
   PyTorch pipeline.
   The ONNX segmentation/embedding models download on first use. The gated
   community-1 PLDA artifacts still require a free Hugging Face token (stored in
   `transcribe.json`, only ever sent to Hugging Face to download the models;
   the model's terms of use must be accepted there). On a CPU the step takes roughly as long as the
   recording itself.

The base-directory layout after setup:

```
%APPDATA%\transcribe/
├── environment.json       # doctor state (backends, tool versions/paths)
├── transcribe.json        # recordings/model directories, backend/mount, chosen models
├── models/                # default model directory (a custom directory can be selected)
│   ├── whisper/           # cached Whisper models (.bin)
│   └── llama/             # cached Llama models (.gguf)
└── tools/
    ├── whisper/           # whisper.cpp binaries (+ DLLs) + manifest.json
    ├── llama/             # llama.cpp binaries (+ DLLs) + manifest.json
    ├── plaud/             # self-provisioned plaude CLI (optional)
    ├── plaud-cloud/       # Node.js + official Plaud cloud CLI (optional)
    ├── ffmpeg/            # pinned ffmpeg build, for local file imports (optional)
    └── pyannote/          # pinned Python + torch-free ONNX pipeline venv (optional)
```

The Plaud Note device is reached through the external `plaude` CLI — over
Bluetooth Low Energy (default) or USB, **fully offline**: no Plaud cloud, no
phone app. The Plaud cloud, by contrast, is an *optional* third source that
uses the official Plaud CLI (see below); it only ever fetches your own
recordings, and the transcription and summarization still run locally.

## Recordings workbench

When everything the app needs is already in place (whisper and llama built
for the picked backend, a saved recordings directory, and the plaude CLI),
the start skips the wizard and opens the recordings workbench directly. The
workbench is a short wizard-like flow — source, file list, run. Built-in
Fluent icons identify the source choices, page sections, and common actions;
no icon pack or network resource is needed.

**The start view is the recordings library.** Three import buttons sit above
it (Bluetooth/device, Plaud cloud, local files). Below, every imported
recording appears newest first with either **Imported** when complete or the
next pipeline step (enhance, transcribe, attribute speakers, correct spelling,
summarize), derived from the output files and the recording's current profile.
Each row offers **Resume processing** (always enabled; replay only the pending
steps), **Folder** (Explorer), **Summary** (the current default editor), and
**OneNote**, all with icons. The three import choices sit side by side above the
list and use tooltips for their descriptions. There are no Back/Next buttons on
the library: imports navigate directly, and file lists use Back to return.
OneNote sharing uses the Windows share pane with plain text;
if no share target is available, the summary is copied to the clipboard,
OneNote opens, and the text can be pasted. No cloud API or background upload
is involved.

1. **Source** — where do the recordings of this run come from: the Plaud
   Note device, the Plaud cloud, or audio files on this machine. With
   "Remember the selected source for the next import" ticked, the input choice
   is remembered (in `transcribe.json`) as a pre-selection. The recordings
   library is nevertheless the initial view at every start and after "Start
   again"; an imported source's file list is reached with Next.
2. **The file list** — for the *device*: the connection (BLE or USB) and
   the recordings on the device (over BLE only *unsynced* ones are
   reported; USB shows the complete list), pulled with the `plaude` CLI.
   For the *cloud*: "Set up" installs the official Plaud cloud CLI (a
   pinned Node.js distribution plus
   [@plaud-ai/cli](https://www.npmjs.com/package/@plaud-ai/cli)); "Log in"
   runs the one-time browser OAuth flow (the token is stored with the app,
   telemetry is disabled); afterwards the cloud recordings can be listed
   and downloaded — the CLI hands out a 24-hour presigned URL and this app
   fetches the audio itself. For *local files*: "Add audio files ..." opens
   a file picker (WAV, FLAC, MP3, M4A, AAC, OGG, Opus, AIFF) or the files
   can be dropped in; anything that is not already FLAC is converted to
   FLAC with a self-provisioned
   [ffmpeg](https://github.com/BtbN/FFmpeg-Builds) (downloaded once, ~90 MB)
   before the pipeline runs. An optional **input directory** can be set:
   its audio files are always added to the list. Every import moves the
   recording into the recordings directory as FLAC: FLAC sources are moved
   as-is, while other formats are converted first and removed only after the
   conversion succeeds. On all three pages the recordings appear as a
   list: each row has a checkbox (ticked by default when the recording has
   not been processed yet), the import status (already downloaded /
   already imported, where re-processing skips the steps that already
   completed: import, transcript, summary), and a **profile** box that
   assigns one of the settings profiles to the recording (see below;
   "No profile" runs with the wizard's defaults). "Profiles" opens the
   profile editor. "Transcribe" starts the run with the ticked rows.
3. **Processing** — the live run: a progress bar (the transcription reports
   its real percentage, the steps that cannot measure themselves run
   indeterminate), a timestamped log whose text can be selected and copied — milestones
   plus the verbose output of ffmpeg, whisper and llama. A missing model is
   downloaded right there with its own log line and a live status showing the
   model name, downloaded bytes, total size when known, and percentage — and an "Open
   recordings folder" button. When everything is done — or after an error — "Start
   again" goes back to the source selection for the next run.

Recordings from all three sources land in their own subdirectory and are
transcribed with Whisper and summarized with the Llama model — everything
local, everything next to the audio:

```
<recordingsDir>/
├── 1730000000/            # a device recording (one subdirectory per recording)
│   ├── 1730000000.wav     # audio (over BLE: decoded from Opus by plaude)
│   ├── 1730000000.asr     # raw Opus sidecar (BLE only)
│   ├── transcript.txt     # Whisper output
│   └── summary.md         # Llama output
├── Q3 planning/           # an imported file or a cloud recording
│   ├── Q3 planning.flac   # audio (local imports are stored as FLAC)
│   ├── transcript.txt     # with "Speaker N: " prefixes when attribution is on
│   ├── speakers.rttm      # raw diarization, when speaker attribution ran
│   └── summary.md
```

**Settings profiles** bundle the processing settings for one kind of
recording: the recording's language (auto-detect by default), the whisper
hints (see below), the speaker attribution, the pool of speaker names (the
suggestions the naming dialog offers, see below), the optional audio
preprocessing (see below), the optional spelling correction (see below), the
summarization prompt, and the voice activity detection settings (see below).
Whisper and Llama models
are selected only in environment setup and apply to every recording; they
are not profile settings. In the file list, every recording can pick a
profile; without one, the run-wide defaults apply (the wizard's language,
VAD on with the whisper.cpp Silero values). The profiles are saved in
`transcribe.json`, and each recording's choice (and the speaker names it picks
up) is saved per recording, so the same recording keeps its settings on the
next run. Legacy profile model keys are ignored when older settings load.
The profile editor keeps the speaker-name list, new-name field, and Add/Remove
controls together in a full-width section so they remain usable in a narrow
window.

A concrete language is passed to Whisper's `-l` flag instead of
auto-detection and steers the summarization of that recording: a concrete
non-English language is summarized with a multilingual model (the
English-centric Llama 3.2 models are skipped - see the wizard's Models
step).

Every recording also gets its **voice activity detection (VAD)** setting,
on by default (a profile can turn it off or tune it): whisper runs with the
small (~864 KB, downloaded once) Silero VAD model, which splits the audio
into speech segments before the transcription. VAD makes long recordings
with pauses or noise more reliable - without it, whisper can lock into a
repetition loop on quiet stretches - and keeps the silent parts out of the
decoder. The five settings (threshold, minimum speech duration, minimum
silence duration, speech padding, overlap) default to the values whisper.cpp
ships for Silero.

A profile can also carry two optional whisper hints: a **recording type**
(doctor appointment, team meeting, ...) that tells Whisper what kind of
talk it is hearing, and a **dictionary** (comma-separated words or phrases,
e.g. names or technical terms) that Whisper is nudged to prefer. Both are
combined into Whisper's `--prompt` initial state; without a profile (or a
profile without hints), Whisper runs without a prompt.

Each profile also has an editable **summarization prompt**. The default asks
for a 2–4 sentence overview followed by key points, plus decisions, action
items and open questions when present, in the transcript's language and
without inventing facts. The instructions can be replaced per profile (for
example, to focus on medical findings or a project's risks); the transcript is
appended automatically. Recordings without a profile use the same default.

A profile can also enable the optional **audio preprocessing**: the
recording is improved with ffmpeg first (a high-pass filter that cuts the
low-end rumble and a loudness normalization to a speech level), written next
to the audio as `<name>.enhanced.flac` in whisper's native 16 kHz / 16-bit
format, and that enhanced copy is what Whisper and the speaker attribution
then work on. It is idempotent like the other steps: an existing enhanced
file is kept as is. Each profile picks **On** or **Off**, with **On** as the
default. Recordings without a profile use the run-wide setting, which also
defaults to On; older profiles that followed the run-wide default migrate to
On unless they explicitly chose Off.

Each settings profile can also turn on the optional **spelling
correction**: after the transcription (and the speaker attribution, when
enabled) and before the summarization, a Llama model re-emits the
transcript with its spelling mistakes fixed - the wording, the language,
the speaker labels and the dictionary's terms (the words whisper was told
to prefer) stay as they are. The uncorrected text is kept next to it as
`transcript.raw.txt`, which makes the step idempotent: a transcript no
newer than its raw copy has already been corrected, and a re-transcription
(or a speaker re-label) triggers the correction again. Correction uses
the Llama model selected in environment setup; profiles only choose
whether the step runs.

The speaker attribution (see the wizard's Speakers step) can also be
picked per profile: when enabled, the pyannote pipeline runs on each
recording of that profile and every transcript line gets the speaker who
talked then as a prefix (`Speaker 1: ...`), language-agnostic. It needs the
Hugging Face token (the model is gated) and is self-provisioned on first
use; the runtime uses CUDA/DirectML as described above, with automatic
CPU fallback. On a CPU it takes roughly as long as the recording. The raw
diarization is stored once per recording as `speakers.rttm`, next to the
audio, so re-running the step re-labels the transcript instantly without
re-running the model; transcripts that predate the per-line timing output
are re-transcribed once first.

When attribution is enabled, the naming dialog opens immediately after the
"attributing speakers" step and before spelling correction and summarization:
per recording and per speaker it shows the speaking time and a few of the
speaker's lines (to recognize who is who), and a name box whose dropdown
offers the profile's pool of speaker names plus the names the recording
already has — a new name can be typed as well. Each sample also has a
Listen/Stop button for exactly that sentence's audio range (using the enhanced
file when it exists); each sentence is extracted to a mono 16 kHz PCM WAV clip
with ffmpeg and played through NAudio, so seeking works independently of the
source format. A permanently visible playback panel on the right offers Standard device or
All available devices (WASAPI), the last-used volume instead of resetting to
100% on each start, a seekable position slider, and Pause/Resume without
reloading the clip. Changing devices restarts only the player.
Playback stops at the end, when another sample starts,
or when the dialog closes. Saving names re-labels the
transcript before the next model reads it; dismissing the dialog keeps the
generic labels. The names are saved per recording (not in the profile), and
"Name speakers ..." remains available after a run for later edits without
re-running the diarization.

Every step is idempotent — a step is skipped when its output file already
exists — so an interrupted run can be started again and picks up where it
left off. BLE is slow (~500 B/s: an hour of audio needs roughly an hour);
USB finishes in seconds.

While the workbench runs, "Check environment" (top right) stays available
at any time: it shows the state of whisper, llama, the plaude CLI, the
recordings directory and the optional pyannote speaker attribution, and can
set up whatever is missing — or re-run the full setup wizard.

At startup the app quietly checks GitHub for newer stable releases of the
installed whisper/llama tools (prereleases and incomparable release-tag schemes
are ignored). If either has an update, a small dot appears on the gear
button and its tooltip lists the installed/latest versions. The check runs in
the background and offline, rate-limit, or API failures have no effect on
startup; it does not update tools automatically.

## Status

In progress. The **setup wizard** (requirement check and provisioning — the
GUI equivalent of the old `transcribe doctor` — plus the Plaud Note
recordings setup) and the **recordings workbench** (recordings from the
Plaud Note device, from local audio files, or from the Plaud cloud, with
local transcription and summarization) are implemented and ship as a signed
MSIX with a small prerequisite installer, plus self-contained offline zips
(see the
[releases](https://github.com/JohannesHolzhaeuer/transcribe-local/releases)).

## Development

See [CONTRIBUTING.md](CONTRIBUTING.md) for the development model (trunk-based,
squash-merge, Conventional Commits) and [AGENTS.md](AGENTS.md) for a
repository tour.

```powershell
dotnet build Transcribe.slnx                                                        # builds Core, App (x64), tests
& .\dist\Transcribe.App.exe                                                         # starts the self-contained development app
dotnet test tests/Transcribe.Core.Tests/Transcribe.Core.Tests.csproj                # Core test suite
dotnet publish src/Transcribe.App/Transcribe.App.csproj -c Release -p:Platform=x64 -r win-x64 -p:SelfContained=false -p:WindowsAppSDKSelfContained=false -p:PublishAppxPackage=true   # framework-dependent MSIX (release configuration)
dotnet publish src/Transcribe.App/Transcribe.App.csproj -c Release -p:Platform=x64 -r win-x64 -p:SelfContained=true -p:WindowsAppSDKSelfContained=true -p:WindowsPackageType=None -o publish   # self-contained offline exe folder
dotnet publish src/Transcribe.App/Transcribe.App.csproj -c Release -p:Platform=x64 -r win-x64 -p:SelfContained=true -p:WindowsAppSDKSelfContained=true -p:WindowsPackageType=None -p:PublishSingleFile=true -o publish-singlefile   # single offline exe, no DLLs
```

A normal **Build Solution** creates an unpackaged, self-contained development
app in `dist/`: both the .NET 11 and Windows App SDK runtimes are included, so
no separate runtime installation is needed. Keep the generated DLLs next to
`Transcribe.App.exe` when running it. The release MSIX remains intentionally
framework-dependent; use the explicit publish commands above for distribution
artifacts or a single-file offline executable.
