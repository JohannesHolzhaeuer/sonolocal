# transcribe

A Windows desktop app (WinUI 3) that **transcribes audio locally with
[Whisper]** and **summarizes the result locally with a Llama model**. Nothing
leaves the machine: no cloud APIs for the audio or the transcript.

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
   `transcribe` subfolder of the Documents folder) and verifies the external
   [plaude](https://github.com/Sumatoshi-tech/plaude-cli) CLI is available.

The base-directory layout after setup:

```
%APPDATA%\transcribe/
├── environment.json       # doctor state (backend, tool versions/paths)
├── plaud.json             # remembered recordings directory
└── tools/
    ├── whisper/           # whisper.cpp binaries (+ DLLs) + manifest.json
    └── llama/             # llama.cpp binaries (+ DLLs) + manifest.json
```

The recorder is reached through the external `plaude` CLI — over Bluetooth
Low Energy (default) or USB, **fully offline**: no Plaud cloud, no phone app.

## Status

In progress. The **setup wizard** (requirement check and provisioning — the
GUI equivalent of the old `transcribe doctor` — plus the Plaud Note
recordings setup) is implemented and ships as a self-contained zip (see the
[releases](https://github.com/JohannesHolzhaeuer/transcribe-local/releases)).
Actually transcribing the recordings and summarizing them comes in the next
steps.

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
