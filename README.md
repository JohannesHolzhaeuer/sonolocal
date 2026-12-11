# transcribe

`transcribe` is a Windows desktop app built with WinUI 3. It imports **audio
files from this machine**, transcribes them with **Whisper** and summarizes the
result with **Llama or Qwen**. Inference runs locally by default. As an explicit
opt-in, Whisper and the LLM can independently use an OpenAI-compatible API on
another machine.

## Installation and release asset

Releases contain exactly one asset:

```text
transcribe-<version>-windows-x64.msi
```

The MSI installs the app per machine to Program Files and creates Start Menu
and desktop shortcuts. It is framework-dependent: the **.NET Desktop Runtime
11** and **Windows App Runtime 2** must be installed on the target machine. MSI
code signing is a separate deployment step.

To build the same artifact locally, run:

```powershell
pwsh installer/msi/build-msi.ps1
# → dist\transcribe-<version>-windows-x64.msi
```

The installer uses **WiX Toolset 7.0.0**. Its build passes
`-p:AcceptEula=wix7`, accepting the required WiX EULA explicitly. Review the
WiX Open Source Maintenance Fee terms for revenue-generating organizations;
details are in [`installer/msi/README.md`](installer/msi/README.md).

Runtime tools are provisioned to `%APPDATA%\transcribe`; model downloads default
to its `models` subdirectory and can be moved to a custom directory. Build
scratch goes only to `%TEMP%\transcribe` or `%TEMP%\transcribe-build`.

## Setup wizard

The first start checks the environment and provisions missing components:

1. **System** detects CPU, RAM and GPUs and selects the compute backend per
   tool: CUDA for NVIDIA, Intel SYCL for supported llama.cpp setups, Vulkan or
   CPU for other hardware.
2. **Tools** installs whisper.cpp and llama.cpp from matching prebuilt binaries
   or builds them from source with a self-provisioned toolchain. Tool builds
   are tied to their backend. Local Qwen4 requires **llama.cpp b12969 / v1.1.1
   or newer**; the environment page offers a targeted update when necessary.
3. **Models & inference** selects local models or OpenAI-compatible providers
   separately for Whisper and the LLM, sets the local model directory and
   selects the default recording language.
4. **Recordings** chooses the directory into which local sources are imported
   as FLAC and where their transcripts and summaries are stored.
5. **Speakers** optionally enables local speaker attribution using a pinned,
   torch-free ONNX Runtime pipeline. CUDA/DirectML is used where available,
   with CPU fallback.

Later starts check installed whisper.cpp and llama.cpp releases in the background.
A dialog offers each available update with its installed and latest versions;
**Update now** uses the tool's existing backend and shows progress in Environment,
while **Not now** leaves the offer available there. The startup check never blocks
the library and does not offer updates during inference. The pinned ffmpeg and
speaker-attribution dependencies are not moved to unverified upstream versions.

### Local models and Qwen4 quantizations

Whisper and language-specific multilingual models are recommended from the
available RAM. Models run sequentially, never concurrently, so each only needs
to fit on its own. The recommendation reserves 8 GiB for Windows and the app.
Qwen4 additionally accounts for its resident weights plus context/runtime
reserve; the large n-gram table stays lazy-loaded on SSD.

| Qwen4 35B-A3B quantization | Approximate working-set estimate | Intended use |
| --- | ---: | --- |
| `IQ2_XXS` | 13.1 GiB | strongest compression; noticeable quality loss |
| `IQ2_XS` | 14.1 GiB | memory-constrained hybrid/GPU runs |
| `IQ3_XXS` | 18.0 GiB | 3-bit quality/memory balance |
| `IQ4_XS` | 21.1 GiB | recommended balance; default on typical 32 GiB systems |
| `Q4_K_XL` | 25.0 GiB | highest-quality 4-bit option with more free RAM |

These are estimates, not runtime measurements. Every required GGUF shard is
downloaded before local inference starts. Existing shards are reused, missing
ones resume individually. Qwen4 summaries and spelling corrections use
non-reasoning settings and the n-gram table is kept off the resident heap.

### Optional OpenAI-compatible APIs

Whisper and LLM inference are configured independently. Each provider accepts:

* an HTTP(S) base URL, normally ending in `/v1`;
* a remote model name;
* an optional API key stored locally in `transcribe.json`.

Use different machines or ports when needed. **Load models** calls
`GET /models` and offers every returned model ID, deduplicated and sorted.
Model names can also be entered manually, which remains useful for servers that
do not implement `/models`.

* Whisper uses `POST /audio/transcriptions` with `verbose_json`. Segment times
  are converted to the local TSV format, so the optional local speaker
  attribution continues to work.
* The LLM uses `POST /chat/completions` for summaries and optional spelling
  correction. Qwen4 model names receive the non-reasoning chat option.

API keys are not printed in logs. **Privacy:** local inference is the default.
Enabling API Whisper sends the selected audio to its endpoint; enabling the API
LLM sends transcripts and prompts. The processing page states the active
endpoints and which data is transferred. No local model or tool is started for
an API-enabled step.

## Local recordings workbench

The recordings library is the start view. It lists every imported recording,
whether processing is finished and the next pending step. **Add audio files ...**
opens the local input list.

The following input methods are available:

* multi-file picker: WAV, FLAC, MP3, M4A, AAC, OGG, Opus and AIFF;
* drag and drop of audio files;
* an optional input directory whose audio files are added automatically.

Imports move sources into the recordings directory as FLAC: already-FLAC files
move directly, other formats are converted with a self-provisioned ffmpeg
build. Conversion output replaces the source only after success. Existing
library entries keep their paths and can resume from the first unfinished step.

Before starting, select the files and optional per-file profile. The live run
shows model downloads, milestones, tool output, transcription percentage and
indeterminate progress for unmeasurable steps. Cancellation keeps completed
recordings and deletes only incomplete step outputs so reruns remain safe.

Example output layout:

```text
<recordingsDir>/
├── meeting/
│   ├── meeting.flac
│   ├── meeting.enhanced.flac
│   ├── transcript.tsv
│   ├── transcript.txt
│   ├── transcript.raw.txt
│   ├── speakers.rttm
│   └── summary.md
└── interview/
    ├── interview.flac
    ├── transcript.txt
    ├── transcript.raw.txt
    └── summary.md
```

### Profiles, audio enhancement and spelling correction

Profiles can select the recording language, Whisper prompt hints, local speaker
attribution, optional audio enhancement, optional spelling correction, custom
summary instructions and Voice Activity Detection (VAD) settings. Model and
provider selection remains environment-wide rather than profile-specific.

Audio enhancement applies a high-pass filter and loudness normalization and
writes an enhanced 16 kHz / 16-bit FLAC next to the original. VAD uses the small
Silero model with configurable speech thresholds. Spelling correction keeps
wording, language, punctuation and speaker labels intact; the uncorrected text
is preserved as `transcript.raw.txt`.

Every processing step is idempotent. Existing non-empty outputs are skipped,
and transcripts older than a speaker relabel are corrected again when needed.
The speaker-naming dialog supports playback, seek, pause/resume, WASAPI output
selection and saved per-recording names.

## Development

Logic that can be unit-tested lives in `src/Transcribe.Core`. The WinUI layer
is in `src/Transcribe.App`. The xUnit v3 tests enforce 100% minimum line
coverage of Core, and partially covered new lines must have every branch
covered for the Codecov patch gate.

```powershell
dotnet build Transcribe.slnx
& .\dist\Transcribe.App.exe

dotnet test tests/Transcribe.Core.Tests/Transcribe.Core.Tests.csproj
dotnet test tests/Transcribe.Core.Tests/Transcribe.Core.Tests.csproj -p:CollectCoverage=true

pwsh installer/msi/build-msi.ps1
```

Commits and PR titles use Conventional Commits. Pull requests are squash-merged;
never push directly to `main`. See [`AGENTS.md`](AGENTS.md) and
[`CONTRIBUTING.md`](CONTRIBUTING.md) for repository and release conventions.

## Status

Local file import, local Whisper/Llama/Qwen inference, Qwen4 quant selections,
optional OpenAI-compatible APIs, profiles, speaker attribution and the WiX v7
MSI are implemented in the current development tree. CI builds and tests the
solution; the release workflow uploads only the validated MSI asset.
