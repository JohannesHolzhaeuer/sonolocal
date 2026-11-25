# transcribe

A Windows desktop app (WinUI 3) that downloads recordings from a
[Plaud Note] voice recorder and **transcribes them locally with
[Whisper]** and **summarizes the result locally with a Llama model**.
Nothing leaves the machine: no cloud APIs for the audio or the transcript.

[Plaud Note]: https://plaud.ai
[Whisper]: https://github.com/ggerganov/whisper.cpp

On first start the app walks you through a **setup wizard** that checks the
environment and provisions whatever is missing, so that afterwards
transcription and summarization run fully offline.

## Distribution & self-provisioning

`transcribe` ships as a **self-contained Windows x64 download** (Windows App
SDK, unpackaged) — no installation and no certificate required. Each release
offers two forms:

* **`transcribe-<version>-windows-x64.zip`** — a folder with
  `Transcribe.App.exe` plus the Windows App SDK runtime: extract and run.
* **`transcribe-<version>-windows-x64-singlefile.zip`** — a single
  `Transcribe.App.exe` without any DLLs next to it (slightly slower start,
  simplest to handle).

On first start the app detects the system and checks whether
all needed tools are available,
downloading or building whatever is missing (Whisper with GPU support, a Llama
runtime, ...). Runtime tools and models live in `%APPDATA%\transcribe`; files
needed to *build* anything go to `%TEMP%\transcribe` only.

At runtime the app uses system-specific binaries and builds:

* **GPU backends**: NVIDIA (CUDA) or Vulkan when a compatible GPU is present,
  CPU otherwise.
* **Model recommendations**: Whisper and Llama model sizes are recommended
  based on the machine (e.g. one set for < 16 GB RAM, another for < 32 GB RAM),
  with a variety of models listed together with their estimated execution time
  and RAM usage.

## Setup wizard

The first start opens a guided wizard that mirrors what the old
`transcribe doctor` command did, plus the Plaud Note setup:

1. **System** — detects OS, CPU, RAM and GPUs and lets you pick a runtime
   backend (`auto`, `cuda`, `vulkan`, `cpu`; default: auto-detect).
2. **Tools** — checks whether
   [whisper.cpp](https://github.com/ggerganov/whisper.cpp) and
   [llama.cpp](https://github.com/ggerganov/llama.cpp) are installed, and
   downloads the matching prebuilt binary into the base directory. When
   upstream ships none for the OS/arch/backend, the tool builds from source
   with a fully self-provisioned, portable toolchain (a MinGW GCC compiler,
   Ninja and CMake are downloaded on the fly — no `git`, no system compiler
   or SDK needed; the CUDA backend still requires the NVIDIA CUDA toolkit).
3. **Models** — recommends a Whisper and a Llama model for the machine (by RAM
   tier and GPU VRAM) and shows the full model catalog with estimated runtime
   and RAM usage.
4. **Recordings** — chooses where Plaud Note recordings are saved (default: a
   `transcribe` subfolder of the Documents folder) and the pull backend
   (Bluetooth Low Energy or USB). The external
   [plaude](https://github.com/Sumatoshi-tech/plaude-cli) CLI is checked, and
   when it is missing it can be provisioned right there: a Rust toolchain
   (rustup) is installed into the temp area and plaude is built from source
   with a small Windows patch (its Bluetooth `auth bootstrap` flow is
   Linux-only; `plaude auth set-token` is the cross-platform alternative).

The base-directory layout after setup:

```
%APPDATA%\transcribe/
├── environment.json       # doctor state (backend, tool versions/paths)
├── plaud.json             # recordings directory, backend/mount, chosen models
├── models/
│   ├── whisper/           # cached Whisper models (.bin)
│   └── llama/             # cached Llama models (.gguf)
└── tools/
    ├── whisper/           # whisper.cpp binaries (+ DLLs) + manifest.json
    ├── llama/             # llama.cpp binaries (+ DLLs) + manifest.json
    └── plaud/             # self-provisioned plaude CLI (optional)
```

The recorder is reached through the external `plaude` CLI — over Bluetooth
Low Energy (default) or USB, **fully offline**: no Plaud cloud, no phone app.

## Recordings workbench

After setup the app opens the recordings workbench: it lists the recordings
on the device (over BLE only *unsynced* ones are reported; USB shows the
complete list), downloads each recording into its own subdirectory,
transcribes the audio with Whisper and summarizes the transcript with the
Llama model — everything local, everything next to the audio:

```
<recordingsDir>/
└── 1730000000/
    ├── 1730000000.wav     # audio (over BLE: decoded from Opus by plaude)
    ├── 1730000000.asr     # raw Opus sidecar (BLE only)
    ├── transcript.txt     # Whisper output
    └── summary.md         # Llama output
```

Every step is idempotent — a step is skipped when its output file already
exists — so "process all new" can be re-run after an interruption and picks
up where it left off. BLE is slow (~500 B/s: an hour of audio needs roughly
an hour); USB finishes in seconds.

## Status

In progress. The **setup wizard** (requirement check and provisioning — the
GUI equivalent of the old `transcribe doctor` — plus the Plaud Note
recordings setup) and the **recordings workbench** (download from the
Plaud Note, local transcription and summarization) are implemented and ship
as a self-contained zip (see the
[releases](https://github.com/JohannesHolzhaeuer/transcribe-local/releases)).

## Development

See [CONTRIBUTING.md](CONTRIBUTING.md) for the development model (trunk-based,
squash-merge, Conventional Commits) and [AGENTS.md](AGENTS.md) for a
repository tour.

```powershell
dotnet build Transcribe.slnx                                                        # builds Core, App (x64), tests
dotnet test tests/Transcribe.Core.Tests/Transcribe.Core.Tests.csproj                # Core test suite
dotnet publish src/Transcribe.App/Transcribe.App.csproj -c Release -p:Platform=x64 -p:PublishAppxPackage=true   # MSIX
dotnet publish src/Transcribe.App/Transcribe.App.csproj -c Release -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -o publish   # self-contained exe folder (a release artifact)
dotnet publish src/Transcribe.App/Transcribe.App.csproj -c Release -p:Platform=x64 -r win-x64 -p:SelfContained=true -p:WindowsAppSDKSelfContained=true -p:WindowsPackageType=None -p:PublishSingleFile=true -o publish-singlefile   # single exe, no DLLs (a release artifact)
```
