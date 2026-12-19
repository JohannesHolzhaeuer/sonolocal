# Sonolocal

`Sonolocal` is a Windows desktop app built with WinUI 3. It imports **audio
files from this machine**, transcribes them with **Whisper** and summarizes the
result with **Llama or Qwen**. Everything runs locally on this machine; nothing
leaves it.

## Installation

Sonolocal is available in the **Microsoft Store**:
[apps.microsoft.com/detail/9NDH3W46PZLR](https://apps.microsoft.com/detail/9NDH3W46PZLR).
The Store installs it per user and keeps it up to date; no code-signing
certificate has to be trusted by hand, because the Store signs the package
during certification. With winget, install it from the Store source:

```powershell
winget install 9NDH3W46PZLR --source msstore
```

The package is framework-dependent: it declares the **Windows App Runtime 2**
framework package as a dependency, which Windows resolves on install; the
**.NET Desktop Runtime 11** must be installed on the machine.

GitHub releases carry the release notes only — there is no separate installer
or MSIX download.

### Building the Store submission package

The `release-artifact` workflow builds the Store submission package for a
release: an unsigned `.msixupload` (the framework-dependent package with its
symbol package) that the release workflow validates and uploads as a workflow
artifact (`sonolocal-store-<tag>`). The package identity Partner Center
assigned on the app-name reservation is checked in (`Package.appxmanifest`);
there is no build-time identity swap. To publish a version, download the
artifact and upload it in Partner Center (Submission > Packages). The Store
listing itself (the texts, the screenshots and the images of the Store
listings page) is filled in by hand; its source is the `store/` folder (see
`store/README.md`).

Runtime tools are provisioned to `%APPDATA%\sonolocal`; model downloads default
to its `models` subdirectory and can be moved to a custom directory. Build
scratch goes only to `%TEMP%\sonolocal` or `%TEMP%\sonolocal-build`.

## Setup wizard

The first start checks the environment and provisions missing components:

1. **System** detects CPU, RAM and GPUs and selects the compute backend per
   tool: CUDA for NVIDIA, Intel SYCL for supported llama.cpp setups, Vulkan or
   CPU for other hardware.
2. **Tools** installs whisper.cpp and llama.cpp from matching prebuilt binaries
   or builds them from source with a self-provisioned toolchain. Tool builds
   are tied to their backend. Local Qwen4 requires **llama.cpp b12969 / v1.1.1
   or newer**; the Llama section of the settings offers a targeted update when necessary.
3. **Models & inference** selects the local Whisper and Llama/Qwen models and
   quantizations, sets the local model directory and the language the summary
   is written in (the operating system's language by default). The language of
   the recordings is a profile setting (see below): without a profile, whisper
   detects it. The model recommendation follows the profiles: the English-centric
   Llama 3.2 models are skipped as soon as a profile is for a non-English
   language. **Find a model on Hugging Face** searches the Hugging Face Hub
   for GGUF LLM models the way Magnitude does (an empty search lists the
   trending repositories, otherwise the most downloaded matches; each
   repository's quantizations are listed with their size and whether they
   fit the machine's RAM) and downloads the chosen one into the models
   directory, checked against the Hub's SHA-256; the downloaded model is
   offered and selected as the Llama model (see **Huggingface** under
   Settings for the sign-in).
4. **Recordings** chooses the directory into which local sources are imported
   as FLAC and where their transcripts and summaries are stored.
5. **Speakers** optionally enables local speaker attribution using a pinned,
   torch-free ONNX Runtime pipeline. CUDA/DirectML is used where available,
   with CPU fallback.

Later starts check installed whisper.cpp and llama.cpp releases in the background.
A dialog offers each available update with its installed and latest versions;
**Update now** uses the tool's existing backend and shows progress in the tool's
section of the settings, while **Not now** leaves the offer available there
(the gear button's dot). The startup check never blocks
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
non-reasoning settings and the n-gram table is kept off the resident heap. The
selected model and quantization are used exactly as configured, including for
non-English recordings; only an English-centric Llama fallback is replaced by a
multilingual recommendation. Model downloads use resumable `.part` files. Network
interruptions retry automatically (three attempts total) without discarding
received bytes. After a persistent failure or cancellation, **Retry** keeps the
selected recordings and completed steps and resumes the partial download. Short
response bodies are rejected, and a server that ignores a range request causes a
safe fresh write instead of appending duplicate bytes. Saved representation tags
use `If-Range`; resumed responses must match both the requested offset and the
announced complete range. If Vulkan/CUDA model loading runs out of GPU memory,
local summaries and spelling corrections automatically retry the same model on
the CPU (`-ngl 0`), without another download. The microphone button in the
title bar (the app icon) returns to the recordings library from every page,
including after a crash; during inference it waits for cancellation and file
cleanup to finish before a new run can be selected. The run's buttons (details,
speakers, profile, start again, cancel) sit in the heading row at the top of the
processing page. Once a run has ended, **Show details** opens the details view
of the recording whose step ran last (the card shown below the output).
**Retry** resumes the same run with the current settings, and
**Change profile ...** next to it picks the profile (language, attribution,
spelling correction, enhancement, summary instructions) the leftover steps run
with - completed steps are kept. A resumed run does not ask for speaker names
again when every speaker is already named; the saved names are kept, and the
spelling correction already made for them is kept too (only changed names
correct the relabeled transcript again). If CPU
memory is also insufficient, open **Settings** (the gear button), go to the
Llama section and choose a smaller IQ2 quantization.

## Settings

The gear button in the title bar opens the settings, laid out like the Windows
Settings app: the sections in a list on the left, each with its icon, and the
selected section's content on the right.

* **Info**: the Sonolocal version and its folders, the detected hardware with
  the compute backends picked for it, and every installed component (whisper.cpp,
  llama.cpp, ffmpeg, the speaker attribution) with the selected models. **Run the
  setup wizard again** restarts the first-start setup.
* **Directories**: the recordings directory (the imported audio and everything
  made from it) and the models directory, each with a folder picker and Save.
* **Whisper** / **Llama**: the status of the tool (version, backend, folder), the
  model to use (saved with the selection; the machine's recommendation is
  preselected), **Set up / update whisper.cpp** or **llama.cpp** (offered when
  the tool is missing or a newer release is available), **Download model** for
  the selected model and **Test model**, which runs the model once where it
  will run (whisper transcribes a few seconds of silence, llama answers a
  one-line prompt) and reports how long it took. A download shows its exact
  progress: the bytes received of the file's size, the percentage, the speed
  and the estimated time left (the bar spins only while the server does not
  tell the size). The Llama section also has **Find a model on Hugging Face**
  (see the setup wizard's Models step): a model downloaded there is offered,
  selected and saved as the model to use.
* **Huggingface**: the Hugging Face account sign-in and the access token.
  **Sign in with Hugging Face** runs the device code flow: the code to enter
  at huggingface.co/devices is shown, the page opens in the browser and the
  app waits for the sign-in; the token stays in sonolocal.json, renews
  itself shortly before it expires and can be revoked at
  huggingface.co/settings/tokens. Signed-in model searches also see private
  and gated repositories, and gated models download once their terms were
  accepted on Hugging Face. As the alternative, a personal access token with
  read access can be pasted by hand (shown masked once saved) - it is never
  renewed and replaces a sign-in. The speaker attribution uses the token to
  download pyannote's models.
* **Pyannote**: the status of the speaker attribution, whether recordings
  without a profile get speaker labels, and **Set up / update pyannote**.
* **Temperature**: the CPU and GPU temperatures as they are read right now
  (refreshed every two seconds while the section is shown) and the
  **temperature limit** the processing keeps the machine below by stepping
  the APU's power down at it (see below); the processing view's limit list
  shows the same value.
* **Profiles**: the profile selection and management (see below).

## Local recordings workbench

The recordings library is the start view. It lists every imported recording
as a tile: the rendered summary card as its picture (an audio glyph until
there is one), the title (the summary card's title once there is a card, else
the recording id), the audio file's name, the date and the status — the next
pending step, or "Imported". The date is the recording's start; a date picker
in the details view sets another day (the recording keeps its time of day),
and the library is sorted by that date, newest first. Finished recordings are light green, the others
grey. Clicking anywhere on a tile opens its details; each tile also shows
the profile saved for the recording ("No profile" without one) and carries
four icon-only buttons (tooltips and screen reader names describe them):
**Details**, **Open folder**, **Change profile** and **Resume processing**
(see below; the recording keeps its saved settings). **Change profile** opens
the profile dialog: the saved profiles with the recording's one preselected
and a line with its settings; Save keeps the choice for the recording, whose
next run takes the profile's settings for the steps that still run (finished
steps are kept); **Manage profiles ...** opens the profiles settings.
**Add audio files ...** opens the local input list.

Above the tiles, the library has a **search box**: every word of the search
text must occur in a recording's title, its audio file's name or its full
text (the readable summary and the transcript), ignoring case. A word that
starts with `#` matches the recording's **tags** by their start (`#ruecken`
finds `Rueckenschmerzen`); plain words also match tags that occur in the
full text. The **tag buttons** below list every tag of the library with the
number of recordings carrying it (the most used first); a pressed button
keeps only the recordings with that tag (several buttons and `#` words must
all match). The **status** box narrows the result to finished or open
recordings. A line names the number of recordings shown ("3 of 12
recordings") or that nothing matches; an empty search shows every recording.
Each tile names its tags in a line ("Tags: ...") under the profile.

The **mouse Back button** (the side button many mice have) goes back like
the nav bar's **Back** button: from the audio file list and from a
recording's details to the recordings library, from the settings page to
the page underneath and in the setup wizard to the previous page. The
recordings library and the processing page have nothing to go back to, so
the button does nothing there — a running transcription is never
interrupted by it.

The **details view** of a recording shows the summary card as a picture next
to the readable summary, the recording's profile next to the buttons, with
icon-only buttons to **export the summary to
OneNote** (the card's picture on the clipboard, a plain summary as text), **open the PDF** (`summary.pdf`), **open the folder** in Explorer,
**change the profile** (the same dialog as the tile's), **Resume processing**
(the same as the tile's button) and — after a
confirmation — **Reset** and **Delete**. **Reset** moves the
recording's generated files (transcript, speaker attribution, summary, card)
to the Recycle Bin and forgets its saved speaker names, so the next run starts
at the first step; the audio and the applied profile stay. **Delete** moves
the recording's folder (audio, transcript and summary) to the Recycle Bin and
forgets its saved per-recording settings.

**Resume processing** first asks where the run is to start: **where it
stopped** (the finished steps stay; the default) or at one of the steps the
recording's settings enable — improving the audio, the transcription, the
speaker attribution, the spelling correction or the summary (each marked as
done or not done). A step moves the outputs of that step and of every later
one to the Recycle Bin first (the audio and the applied profile stay): a new
transcription keeps the diarization and the saved speaker names, while a new
speaker attribution computes the diarization again and asks for the names
again; resuming at the spelling correction puts the uncorrected copy back as
the transcript first, so it corrects the original text again. Resuming where
it stopped keeps every finished step and runs the missing ones; it also
completes a summary that stopped half-way: a summary whose text is the
model's card JSON without its card outputs (an interrupted run, or an earlier
version) gets them rendered, and a summary that was cut off before the card
was complete is summarized again. A generation that runs out of tokens anyway
keeps the complete part of its card.

The following input methods are available:

* multi-file picker: WAV, FLAC, MP3, M4A, AAC, OGG, Opus and AIFF;
* drag and drop of audio files;
* an optional input directory whose audio files are added automatically.

Imports move sources into the recordings directory as FLAC: already-FLAC files
move directly, other formats are converted with a self-provisioned ffmpeg
build. Conversion output replaces the source only after success. Existing
library entries keep their paths and can resume from the first unfinished step.

Before starting, select the files and optional per-file profile. The
processing page shows the **current step only**: its title and the model
estimate, a status line with the newest milestone, and the step's output —
the live text (the transcript while it is transcribed, attributed or
corrected; the summary while it is written) or, for a step without a text
output (the import, the audio improvement), the tool's lines. The progress
card also shows the machine's usage, refreshed every two seconds while the
page is open: CPU and GPU utilization, RAM in use and total, and the GPU
memory (dedicated VRAM with its capacity, or the shared system memory an
integrated GPU uses). Each value is shown with its current reading and as a
bar strip of its last two minutes — one bar per sample, the newest at the
right edge, a sample that could not be read leaving a gap. The clock line
shows the time the run has taken so far and — as long as steps are still
estimated — the estimated total and the time left. A step that reports its
progress (the transcription, the audio improvement, the speaker attribution,
the spelling correction) sets the time left of it from its own pace, and the
steps after it count as much slower than their estimates as the run has been
so far (up to five times) — a machine that runs one step slower than the
estimates assume runs the others slower too. Where the machine
exposes temperature sensors (the ACPI thermal zones of the CPU and the
graphics device, or the NVIDIA/AMD driver's GPU sensor, which also covers
integrated AMD graphics; all read without
administrator rights) the temperatures join the CPU and GPU readings, and a
**temperature limit** can be set. When the hottest sensor reaches it, the app
first lowers the APU's power budget with the power settings Windows lets an
app change (no driver, no administrator rights): the power mode switches to
"Best power efficiency", the processor boost is disabled and the energy
preference goes to maximum efficiency — the tool keeps running, slower and
cooler, and the full power returns once the temperature dropped a few
degrees below the limit. Your own power settings are kept in a recovery file
while they are changed and put back when the run ends (or, after a crash, at
the next start); they are machine-wide, so other programs run on less power
too during that time. Only when the temperature still rises 5 °C above the
limit does the tool of the current step pause until it cooled down. The limit
is watched for the whole run, whichever page is shown; it is picked in the
processing view or in the settings' Temperature section. Without a readable
sensor the limit says so. A progress
percentage is shown for every step that can be measured: ffmpeg conversion
and enhancement report the encoded position over the source's duration,
Whisper reports its own percentage, and the spelling correction counts the
corrected characters against the transcript's length. A model that has to
be downloaded first shows the download's exact progress instead: the bar
fills with the file's bytes and the line under it names the bytes received
of the size, the percentage, the speed and the estimated time left (the bar
spins only while the server does not tell the size). While the spelling
correction runs, the corrected part of the transcript is highlighted in light
green and the not yet corrected rest follows below it; the pane keeps that
boundary in view while the model writes, and the errors found so far (the
transcript's text and its correction, one line per error) are listed above
the transcript. Steps without a
measurable total (speaker attribution and summarization)
show an indeterminate bar while their output still streams live: local Whisper
adds each completed segment and local llama adds tokens without waiting for a
newline. The text remains selectable and the pane follows the newest output
automatically. The rendering of the summary card's picture and PDF that
follows the summary is reported the same way: the status line names the stage
(starting the renderer, loading the card page, capturing the picture, printing
the PDF) and the bar fills with it. A rendering that fails or does not finish
within a minute is skipped — the status line says so and the summary stays
valid without the picture — so a hung WebView2 cannot block the run. Model
downloads are
reported above the output. Cancellation keeps completed recordings and deletes
only incomplete inference outputs. Model `.part` files are retained, and
**Retry** resumes the same run safely.

The summary is a **summary card**: the LLM is asked for a structured card (a
title, an overview, tinted sections with optional badges and sub-items, key
figures, open tasks, the next steps in order - each with the person responsible
for it when the transcript names one - and the open points) instead of
free-form prose. The standard prompt states what the card does in so many
words: summarize the recording, name the speakers (in the overview), list the
important points (the sections), the todos (the tasks) and the open questions
(the open points). The card also carries the recording's **tags**: 3 to 6
short tags of one to three words naming what the recording is about, what
kind of recording it is and who takes part (written in the summary
language); they are shown on the card image, in the summary text and on the
library tile, and the library's search box and tag buttons find recordings
by them. The readable `summary.md` is rendered from that card, which
is also kept as `summary.json`. The card is written in the **summary language**
chosen on the wizard's Models page — the operating system's language by
default — including the headings of the next-steps and open-points blocks.
When the model output does not parse as a card, the plain text is kept as the
summary instead. A
profile's *additional summarization instructions* are appended to the card
schema.

In the details view, **OneNote** copies the summary card's picture to the
clipboard (a plain summary is copied as text) without any message; a hint
under the buttons says how it goes on: switch to OneNote and paste it there
with Ctrl+V to insert the picture. The picture shown there (and on the
recording's tile) is `summary.png`, created offline with WebView2 right after
the summary and rendered again on demand when it is missing; **PDF** opens
`summary.pdf` with its default viewer (the PDF is rendered again first when
it is missing or older than the card). When the WebView2 runtime is not
installed, the summary stays valid without the image and the status line
reports the skipped image.

The card is also written as **`summary.pptx`** (an editable PowerPoint slide:
every element is a native shape, no picture) and **`summary.pdf`** (the same
page as the picture, printed with selectable text, one page the size of the
card). The processing page shows the card picture under the output once a
run is done.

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
│   ├── summary.json
│   ├── summary.md
│   ├── summary.png
│   ├── summary.pptx
│   └── summary.pdf
└── interview/
    ├── interview.flac
    ├── transcript.txt
    ├── transcript.raw.txt
    └── summary.md
```

### Profiles, audio enhancement and spelling correction

Profiles can select the recording language, Whisper prompt hints, optional
audio enhancement, Voice Activity Detection (VAD), local speaker attribution,
optional spelling correction and custom summary instructions. Model
selection remains environment-wide rather than profile-specific (the Whisper
and Llama sections of the settings). Profiles are managed in the Profiles
section of the settings, which the file list's **Profiles** button opens: the
profiles on the left, and the selected profile's settings on the right, one
card per setting below the others (its icon, the name and note in front, the
switch at the end of the row).

Audio enhancement applies a high-pass filter and loudness normalization and
writes an enhanced 16 kHz / 16-bit FLAC next to the original. VAD uses the small
Silero model with whisper.cpp's default thresholds; a profile only switches it
on or off (custom values in `sonolocal.json` are kept). Spelling correction
keeps wording, language, punctuation and speaker labels intact; the uncorrected
text is preserved as `transcript.raw.txt`.

Whisper runs without carried-over text context (`--max-context 0`): the decoder
can lock into a repetition loop on quiet or noisy stretches (repeating one
line, or alternating a few, hundreds of times), and the carried context would
reinforce the loop across windows. Repetition loops that still occur are
collapsed after the run — a run of three or more repeats of one cycle (a
single line or an alternating set) is reduced to one cycle.

Speaker attribution (pyannote) guesses the number of speakers by default. A
profile can set the expected **number of speakers** instead: the clustering
then looks for exactly that many, which keeps it from merging acoustically
similar voices into one speaker. The progress bar follows the pipeline's
stages: it advances while the audio is segmented (the longest step) and while
the speaker embeddings are computed (one pass per speech chunk and speaker
candidate; without a count from the pipeline it stays at the stage boundary),
then shows the clustering and the speaker timeline as the run advances.

Every processing step is idempotent. Existing non-empty outputs are skipped,
and transcripts older than a speaker relabel are corrected again when needed.
The speaker-naming dialog supports playback, seek, pause/resume, WASAPI output
selection and saved per-recording names. A resumed run only asks for names
while at least one speaker is still unnamed; a recording whose speakers are all
named keeps its saved names without another dialog. Resuming from the library
keeps the recording's saved settings; **Change profile** on the tile or in the
details view (and **Change profile ...** on the processing page) re-picks the
profile before the leftover steps run.

## Development

Logic that can be unit-tested lives in `src/Sonolocal.Core`. The WinUI layer
is in `src/Sonolocal`. The xUnit v3 tests enforce 100% minimum line
coverage of Core, and partially covered new lines must have every branch
covered for the Codecov patch gate.

```powershell
dotnet build Sonolocal.slnx
& .\dist\Sonolocal.exe

dotnet test tests/Sonolocal.Core.Tests/Sonolocal.Core.Tests.csproj
dotnet test tests/Sonolocal.Core.Tests/Sonolocal.Core.Tests.csproj -p:CollectCoverage=true
```

Commits and PR titles use Conventional Commits. Pull requests are squash-merged;
never push directly to `main`. See [`AGENTS.md`](AGENTS.md) and
[`CONTRIBUTING.md`](CONTRIBUTING.md) for repository and release conventions.

## License and privacy

Sonolocal is open source under the [MIT license](LICENSE); the app package
carries the license and the [third-party notices](THIRD-PARTY-NOTICES.md) of
the components it bundles. The app works entirely on your own PC: it
collects no data and sends none anywhere - the
[privacy policy](PRIVACY.md) describes what stays on the machine and what the
app downloads.

## Status

Local file import, local Whisper/Llama/Qwen inference, Qwen4 quant selections,
profiles, speaker attribution and the Microsoft Store MSIX are implemented in
the current development tree. CI builds and tests the solution; the release
workflow builds and validates the Store submission package and publishes the
release notes with a link to the Store.
