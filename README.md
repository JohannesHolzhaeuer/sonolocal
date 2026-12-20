# Sonolocal

Sonolocal is a Windows desktop app (WinUI 3) that transcribes and summarizes your
recordings on your own PC. It imports local audio files, transcribes them with
**Whisper**, optionally tells the speakers apart and corrects the spelling, and
summarizes the result with **Llama or Qwen** as a structured **summary card**.
Everything runs locally; nothing leaves the machine.

| The recordings library | A recording's summary card |
| --- | --- |
| ![The recordings library](store/screenshots/01-library.png) | ![The summary card next to the transcript](store/screenshots/02-summary-card.png) |

## Installation

Sonolocal is installed from the **Microsoft Store**:
[apps.microsoft.com/detail/9NDH3W46PZLR](https://apps.microsoft.com/detail/9NDH3W46PZLR)

```powershell
winget install 9NDH3W46PZLR --source msstore
```

It needs Windows 10 (1809) or newer on x64 and the **.NET Desktop Runtime 11** (the
Store installs the Windows App Runtime the package declares). On first start the
app needs internet access to download its tools and models. A NVIDIA, AMD or Intel
GPU speeds up the transcription and the summary; without one everything runs on
the CPU. 8 GB of RAM is enough for the small models, 32 GB for the large ones.

GitHub releases carry the release notes only; there is no separate installer
(a local MSI can be built from the source for development, see
[Development](#development)).

## How it works

1. **Import**: pick audio files (WAV, FLAC, MP3, M4A, AAC, OGG, Opus, AIFF), drop
   them onto the window, or point the app at an input folder. Every recording gets
   its own folder in the recordings directory, with the audio as FLAC.
2. **Transcribe**: the profile's speech recognition engine writes the
   transcript — Whisper (the default; it handles every language) or **Cohere
   Transcribe 2** through llama.cpp's server (see [Transcribe 2](#transcribe-2)).
   The language of a recording comes from its profile; without one, the model
   detects it.
3. **Attribute speakers** (optional): pyannote tells the speakers apart; you name
   them while listening to each speaker's lines.
4. **Correct spelling** (optional): the language model corrects the spelling of the
   transcript and keeps its wording, language and speaker labels.
5. **Summarize**: the language model writes the **summary card**: a title, an
   overview, tinted sections with badges, key figures, tasks, the next steps (with
   the person responsible for each when the transcript names one), open points and
   tags. The card becomes `summary.md`, `summary.json`, `summary.png`,
   `summary.pdf` and an editable `summary.pptx`, next to the audio.

Every step is idempotent: a run can be cancelled, retried and resumed at any step,
and the finished steps are kept. The card can be copied to OneNote as a picture from
the details view.

### The recordings library

The library is the start page. Every recording is a tile with its summary card, its
title, date, profile, tags and status (its next step, or finished). The search box
finds words in the title, the file name, the summary and the transcript (`#tag`
finds tags); tag buttons filter by tag and a status filter shows finished or open
recordings. The calendar button opens the monthly view as a popup (a dot on every
day that has recordings); a click on a day shows only that day's recordings, and
"Show all days" in the popup, a click on the chosen day or the clear button next
to the calendar button shows every recording again. A tile opens the details view
with the card, the readable summary and the transcript, and buttons to change the
profile, to resume processing from a chosen step, to reset the generated files or
to delete the recording to the Recycle Bin.

### Profiles

A profile bundles the settings of a recording: the language, the speech
recognition engine (Whisper or Transcribe 2), a transcription hint (for names
and technical terms), audio enhancement (a high-pass filter and loudness
normalization), voice activity detection, speaker attribution (with an optional
number of speakers), spelling correction and additional summarization
instructions. Profiles are managed in the settings; each recording keeps the
profile it was given.

### Transcribe 2

[Cohere Transcribe 2](https://huggingface.co/ggml-org/cohere-transcribe-2.0-GGUF)
is an optional speech recognition engine a profile selects instead of Whisper
(recordings without a profile use Whisper). It runs through llama.cpp's server
(`llama-server`, shipped with llama.cpp) on the loopback interface; nothing
leaves the machine. It speaks 14 languages (Arabic, Chinese, Dutch, English,
French, German, Greek, Italian, Japanese, Korean, Polish, Portuguese, Spanish,
Vietnamese); a profile in any other language stays with Whisper. It takes about
35 s of audio per request, so a recording is cut at pauses into chunks (an
energy VAD); every chunk is one request and its answer one line of the
transcript, timed by the chunk for the speaker attribution. It has no
vocabulary or prompt: the transcription hint of a profile applies to Whisper
only. It needs llama.cpp `b13539` or `v1.2.0` or newer; the settings offer the
update. The model (Transcribe 2 or Transcribe 2 Nano) is chosen for the whole
environment in the settings, like the other models.

### While processing

The processing page shows the current step with its live output, the machine's
usage (CPU, GPU, RAM, VRAM and temperatures, each with a two-minute history), a
run clock with the time left and the spelling errors found so far. An optional
**temperature limit** keeps the machine cool: at the limit the app lowers the APU's
power through Windows' power settings (and restores them after the run); 5 °C
above it, the tool pauses until the machine has cooled down.

## Setup

The first start opens a setup wizard:

1. **System** detects the CPU, RAM and GPUs and picks the compute backend for each
   tool: CUDA for an NVIDIA GPU, SYCL for an Intel GPU (llama.cpp only), Vulkan
   otherwise, or the CPU.
2. **Tools** installs whisper.cpp and llama.cpp into `%APPDATA%\sonolocal`: a
   prebuilt binary for the machine, or one built from source — always the
   newest actual release (llama.cpp's rolling `b####` prereleases are never
   used).
3. **Models & inference** recommends the Whisper and Llama/Qwen models that fit in
   the RAM (each model only has to fit on its own; 8 GiB stay free for Windows) and
   lists every model with its estimated RAM and speed. **Find a model on Hugging
   Face** searches the Hugging Face Hub for GGUF models and downloads one into the
   models directory. The language the summary is written in is chosen here.
4. **Recordings** chooses the recordings directory (typed or picked with a folder dialog).
5. **Speakers** optionally sets up the speaker attribution: sign in to Hugging
   Face (or paste a token) for its gated models, then set up the pyannote pipeline.

Later starts check for tool updates in the background and offer them in a dialog
(the gear button's dot keeps the offer); this includes the Python of the speaker
attribution pipeline, which is kept on the newest release the pipeline's packages
support (verified against the Python Software Foundation's signature). The
models can live in a custom directory (Settings → Directories). The tools,
models and settings are in `%APPDATA%\sonolocal`; files needed to build a tool
go to `%TEMP%\sonolocal`.

| Whisper | RAM | Llama / Qwen | RAM |
| --- | ---: | --- | ---: |
| tiny | 0.5 GiB | Llama 3.2 1B | 1.5 GiB |
| base | 1.0 GiB | Llama 3.2 3B | 2.5 GiB |
| small | 2.0 GiB | Qwen3 8B | 7 GiB |
| medium | 5 GiB | Qwen3 14B | 11 GiB |
| large-v3 | 10 GiB | Qwen3 32B | 23 GiB |
| | | Qwen4 35B-A3B (`IQ2_XXS` to `Q4_K_XL`) | 13 to 25 GiB |

The optional Transcribe 2 engine has two models: Transcribe 2 (3.5 GiB RAM,
~2.1 GB download) and Transcribe 2 Nano (1 GiB RAM, ~450 MB download).

The RAM values are estimates of the working set (the weights plus the context),
not measurements. The recommendation is the largest model that fits; any model can
be picked.

## Output files

```text
<recordingsDir>/
└── meeting/
    ├── meeting.flac               the imported audio
    ├── meeting.enhanced.flac      with audio enhancement
    ├── transcript.tsv             the transcript's lines with their times
    ├── transcript.raw.txt         the transcript before the spelling correction
    ├── transcript.txt             the transcript (corrected, speakers named)
    ├── speakers.rttm              the speaker attribution
    ├── summary.json               the summary card
    ├── summary.md                 the card as readable text
    ├── summary.png                the card as a picture
    ├── summary.pdf                the card as a PDF page
    └── summary.pptx               the card as an editable PowerPoint slide
```

## Privacy

Sonolocal has no servers, no account and no telemetry. Recordings, transcripts
and summaries stay in the recordings directory; the app connects to the internet
only to download its tools (GitHub) and models (Hugging Face). Signing in with
Hugging Face is optional (for models under a gated license); the token stays in
the local settings file. Details: [PRIVACY.md](PRIVACY.md).

## Development

The testable logic is in `src/Sonolocal.Core` (plain .NET, no UI), the WinUI 3 app
is in `src/Sonolocal`, the tests (xunit v3; 100 % line coverage of Core is
enforced) in `tests/Sonolocal.Core.Tests`:

```powershell
dotnet build Sonolocal.slnx   # dist\Sonolocal.exe, a self-contained development build
dotnet test tests/Sonolocal.Core.Tests/Sonolocal.Core.Tests.csproj -p:CollectCoverage=true
```

A **local MSI** for development and testing (never a release asset: the app ships
as the Store MSIX only) is built with WiX from the self-contained `dist/` build.
It installs per user without administrator rights to `%LOCALAPPDATA%\Sonolocal`
with a Start Menu shortcut and shares the app's data in `%APPDATA%\sonolocal`
with the Store version (the uninstall leaves that data untouched):

```powershell
dotnet tool install -g wix   # once: the WiX 5 toolset
pwsh scripts/Build-Msi.ps1   # builds the solution, then dist\msi\Sonolocal_<version>_x64.msi
msiexec /i dist\msi\Sonolocal_<version>_x64.msi   # install; uninstall: msiexec /x <msi>
```

Commits and PR titles follow Conventional Commits; PRs are squash-merged, never
pushed to `main`. See [`CONTRIBUTING.md`](CONTRIBUTING.md) and [`AGENTS.md`](AGENTS.md).
Releases are prepared by release-please; the `release-artifact` workflow then builds
the Store submission package (`.msixupload`) and publishes the release notes with
the Store link. The Store listing (texts, screenshots, images) is kept in
[`store/`](store/README.md).

## License

[MIT](LICENSE). The third-party components the app bundles and the tools it
installs are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
