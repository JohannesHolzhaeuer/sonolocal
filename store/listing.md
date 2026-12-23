# Sonolocal - Microsoft Store listing (English, en-US)

The texts of the Store listing, in the order of the Partner Center pages. The
limits in brackets are Partner Center's; the field values are plain text (the
Store renders no HTML or Markdown). Keep this file the source of the listing:
copy the blocks into the matching fields, as described in `README.md`.

## Store listings - Description (required, up to 10,000 characters)

Sonolocal turns recordings into structured notes - entirely on your own PC.

Import a meeting, lecture, interview, phone call, doctor's visit or voice memo
and Sonolocal transcribes it with Whisper, tells the speakers apart, corrects
spelling and summarizes the result with a local Llama or Qwen model into a
clear summary card. No audio, transcript or prompt ever leaves your machine:
there is no account, no cloud and no API key.

HOW IT WORKS

1. Import audio: pick files, drop them onto the app or point it at a folder
(WAV, FLAC, MP3, M4A, AAC, OGG, Opus, AIFF). Every file is converted to FLAC
and kept in its own subdirectory of your recordings folder.
2. Local processing: Whisper (whisper.cpp) or Cohere Transcribe 2
transcribes, pyannote tells the speakers apart, an optional
spelling-correction pass cleans names and technical terms, and a local
Llama/Qwen model writes the summary.
3. The summary card: a title, tinted sections, badges, key figures, tasks
with assignees, next steps, open points and tags - rendered as Markdown, an
image, a PDF and an editable PowerPoint slide.
4. Share: copy the card to OneNote as a picture, export the PDF, or open the
files right from the app.

YOUR LIBRARY

The start page lists every recording as a tile with its status. Finished
recordings show their summary card; all others show the next step (transcribe,
attribute speakers, correct spelling or summarize), and one click continues
exactly there. Search across titles, file names, transcripts and summaries
(a word starting with # finds a tag), filter by tag buttons and by finished or
open, or pick a day in the calendar to show only that day's recordings.

PROFILES

A profile bundles the settings for one kind of recording: the language, the
speech recognition engine (Whisper or Cohere Transcribe 2), a transcription
hint (doctor appointment, team meeting, interview, lecture, phone call),
speaker attribution, audio enhancement, spelling correction and a pool of
speaker names. A recording picks its profile from its tile or its details
view.

SPEAKERS

With speaker attribution on, the speakers are told apart automatically. The
naming dialog plays each speaker's longest lines so you can assign a name from
the profile's pool or type a new one; renaming a speaker relabels the whole
transcript at once.

YOU STAY IN CONTROL

- Runs on NVIDIA (CUDA), AMD or Intel graphics (Vulkan) or on the CPU. The
setup wizard detects what your machine can do and recommends the largest model
that fits in your RAM, showing the estimated RAM and speed of every model in
the catalog.
- The processing page shows CPU, GPU, RAM and VRAM usage with a two-minute
history, the temperatures, and a run clock with the estimated time left.
- An optional temperature limit steps the processor's power down at the limit
and pauses the work 5 C above it.
- Cancel any run: finished steps are kept, and the next run continues where it
stopped. Reset a recording from any step, or delete it to the Recycle Bin.
- Recordings, transcripts and summaries are plain files in a folder you
choose - open them with any tool, back them up or move them.

Built for Windows 11 and Windows 10 (x64). Open source (MIT).

## What's new (up to 1,500 characters)

(Update at every release with the user-facing changes since the previous
Store version, in plain text.)

NEW
- Calendar in the recordings library: a dot marks every day that has recordings, and a click on a day shows only that day's recordings.
- Cohere Transcribe 2 is available as an alternative speech recognition engine; a profile selects it for one kind of recording. It runs locally through llama.cpp, like everything else.
- The Python runtime of the speaker attribution updates itself when a newer one is needed.

IMPROVEMENTS AND FIXES
- The setup wizard now offers the folder picker and the Hugging Face sign-in.
- The tiles of the recordings library fill the window width and are spaced evenly.
- Every button is named for UI Automation, which improves screen reader and automation support.
- Only final llama.cpp releases are installed, never prerelease builds.
- The time estimates of Whisper and Transcribe 2 are shown on the same scale.

## Short description (required, up to 1,000 characters; the first ~270 are shown in search results)

Transcribe and summarize your recordings entirely on your own PC. Sonolocal
imports audio files, transcribes them with Whisper, names the speakers and
summarizes each recording with a local Llama/Qwen model into a structured
summary card with tasks, key figures and tags - ready for OneNote, PDF and
PowerPoint. No cloud, no account; nothing leaves your machine.

## Product features (up to 20 bullets, up to 200 characters each)

- Local transcription with Whisper (whisper.cpp) of meetings, lectures, interviews, phone calls, doctor's visits and voice memos.
- Cohere Transcribe 2 as an alternative speech recognition engine per profile, running locally through llama.cpp.
- Structured summary cards from a local Llama or Qwen model: sections, key figures, tasks, next steps, open points and tags.
- Automatic speaker attribution with a naming dialog that plays each speaker's lines; names are reused from the profile.
- Nothing leaves your PC: no cloud, no account, no API key; audio, transcripts and prompts stay on your machine.
- Recordings library with search across titles, transcripts and summaries, tag buttons, a finished/open filter and a calendar.
- Profiles bundle language, transcription hint, speaker attribution, audio enhancement and spelling correction per kind of recording.
- Continue, reset or delete from any step: finished steps are kept and a cancelled run resumes where it stopped.
- Copy the summary card to OneNote as a picture, or export it as PNG, PDF or an editable PowerPoint slide.
- NVIDIA CUDA, Vulkan (AMD/Intel) or CPU: the wizard detects your hardware and recommends the largest model that fits.
- Live CPU, GPU, RAM and VRAM usage with a two-minute history, temperatures and a run clock with the time left.
- Optional temperature limit that steps the processor's power down at the limit and pauses the work 5 C above it.
- Plain files in a folder you choose: FLAC audio, transcript and summary next to each other - open, back up or move them freely.

## Search keywords (up to 7 terms, up to 40 characters each, no more than 21 words in total)

transcribe, whisper, meeting notes, local AI, speech to text, voice memo, summary

(12 words in total.)

## Copyright and trademark info (optional, up to 200 characters)

© 2026 Johannes Holzhaeuer. Sonolocal is open source under the MIT license.

## Additional license terms

(Leave empty: the app is licensed to customers under the Microsoft Store's
Standard Application License Terms. The MIT license covers the source code;
it is linked from the repository and the copyright line above.)

## Developed by (optional, up to 255 characters)

(Leave empty; the listing shows the publisher display name of the Partner
Center account as "Published by".)

## Additional system requirements (up to 11 rows each; the Windows version comes from the package)

| | Minimum | Recommended |
|---|---|---|
| Memory | 8 GB (small models, CPU) | 32 GB (Whisper large-v3 and Qwen3 14B) |
| Processor | x64, 4 cores | x64, 8 cores or more |
| Graphics | Any (runs on the CPU) | NVIDIA RTX with 8 GB VRAM (CUDA) or AMD/Intel with Vulkan |
| Storage | 10 GB free (tools and small models) | 50 GB free on an SSD (larger models) |

## Screenshots (desktop: PNG, 1366x768 up to 3840x2160, up to 10, caption up to 200 characters each)

| File | Caption |
|---|---|
| `screenshots/01-library.png` | The recordings library: every recording as a tile with its status, tags and next step - finished ones show their summary card. |
| `screenshots/02-summary-card.png` | The details view: the structured summary card with its sections, key figures, tasks, next steps and open points, next to the transcript. |
| `screenshots/03-processing.png` | While processing: CPU, GPU, RAM and VRAM usage with a two-minute history, the temperatures and a run clock with the time left. |
| `screenshots/04-speaker-names.png` | Name the speakers: listen to each speaker's longest lines and pick a name from the profile's pool or type a new one. |
| `screenshots/05-profile-dialog.png` | Change the profile of a recording from its tile: the profile carries the language, the transcription hint and the speaker names. |
| `screenshots/06-settings-profiles.png` | Settings: the profiles bundle language, transcription hint, speaker attribution, audio enhancement and spelling correction. |
| `screenshots/07-settings-info.png` | Settings: the version, the folders, the detected hardware and the installed tools and models at a glance. |
| `screenshots/08-wizard-models.png` | The setup wizard recommends the model that fits your hardware and shows the estimated RAM and speed of every model. |

## Images

| File | Partner Center field | Spec |
|---|---|---|
| `images/app-icon-300x300.png` | Store logos - App tile icon (1:1, 300 x 300) | 300 x 300 px PNG |
| `images/store-logo-9x16-1440x2160.png` | Store logos - Poster art (9:16) | 1440 x 2160 px PNG, with the app name in the top two-thirds |
| `images/store-logo-1x1-2160x2160.png` | Store logos - Box art (1:1) | 2160 x 2160 px PNG, with the app name in the top two-thirds |
| `images/hero-1920x1080.png` | Windows 10/11 and Xbox image - Hero art (16:9) | 1920 x 1080 px PNG, no text |

## Notes for certification (Submission options; optional, up to 2,000 characters)

Plain text, no formatting - paste as is (about 1,460 characters).

```
Sonolocal transcribes and summarizes local audio files entirely on the user's own PC, using Whisper and Llama/Qwen models. The app is free and has no account, no in-app purchases, no ads and no telemetry.

How to test:
1. On first start, a setup wizard opens (Welcome, System, Tools, Models, Recordings, Speakers, Done). Internet access is needed here: the app downloads its open-source tools (whisper.cpp, llama.cpp and, on demand, ffmpeg, from their official GitHub releases) and the selected AI models (from huggingface.co) into %APPDATA%\sonolocal. Nothing is uploaded: audio, transcripts and summaries never leave the PC. No sign-in is required. (The optional Hugging Face sign-in in the settings is only for models under a gated license; none of the models below needs it.)
2. For a quick test, pick the smallest models in the Models step: Whisper "tiny" (about 40 MB) and "Llama 3.2 1B" (about 1 GB). The other models are several GB each.
3. Import any short audio file (WAV, FLAC, MP3, M4A, AAC, OGG, Opus or AIFF) with the file picker, by dragging it onto the window, or through an input folder, then start processing. Transcription and summarization run locally; on a machine without a supported GPU this takes a few minutes.
4. The Settings button in the title bar shows the detected hardware, the installed tools and models, and the optional Hugging Face sign-in.

The package declares the internetClient capability only for these downloads.
```
