# transcribe

A command line tool that reads audio files from a local path (or a cloud
storage location), **transcribes them locally with [Whisper]**, and
**summarizes the result locally with a Llama model**. Nothing leaves the
machine: no cloud APIs for the audio or the transcript.

## Distribution & self-provisioning

`transcribe` ships as an `exe` that places itself in a directory the user
chooses (`%APPDATA%`, the current directory, or any custom directory). On
first start it checks whether all needed tools are already available and
downloads or builds whatever is missing (Whisper with GPU support, a Llama
runtime, ...). Files needed to *build* anything go into `%TEMP%` only.

At runtime the tool uses system-specific binaries and builds:

* **GPU backends**: NVIDIA (CUDA) or Vulkan when a compatible GPU is present,
  CPU otherwise.
* **Model recommendations**: Whisper and Llama model sizes are recommended
  based on the machine (e.g. one set for < 16 GB RAM, another for < 32 GB),
  with a variety of models listed together with their estimated execution
  time and RAM usage.

## Usage

```bash
transcribe doctor              # check the environment and set up missing tools
transcribe doctor --check      # only check, download/build nothing
transcribe doctor --dry-run    # show what would be downloaded/built, stop
```

`doctor` detects the system (OS, CPU, RAM, GPUs), picks a runtime backend
(`--backend auto|cuda|vulkan|cpu`, default: auto-detect), verifies whether
[whisper.cpp](https://github.com/ggerganov/whisper.cpp) and
[llama.cpp](https://github.com/ggerganov/llama.cpp) are installed, and
downloads the matching prebuilt binary (or builds from source when upstream
ships none for the OS/arch/backend — this needs `git`, `cmake` and a C
compiler) into the base directory:

* `--dir DIR` — explicit base directory; otherwise on first run the tool
  offers `%APPDATA%\transcribe` (Windows) or `~/.local/share/transcribe`
  (POSIX), the current directory, or a custom path.
* `--yes` — skip the confirmation prompt (also required when stdin is not a
  terminal; the doctor never blocks on a prompt).

Layout in the base directory:

```
<base>/
├── environment.json       # doctor state (backend, tool versions/paths)
└── tools/
    ├── whisper/           # whisper.cpp binaries (+ DLLs) + manifest.json
    └── llama/             # llama.cpp binaries (+ DLLs) + manifest.json
```

Files needed to *build* anything go to the temp area
(`%TEMP%\transcribe` / `/tmp/transcribe`), never into the base directory.
At the end, the doctor recommends a whisper and a llama model for the
machine (by RAM tier and GPU VRAM) and prints the full model catalog with
estimated runtime and RAM usage.

### Plaud Note recordings

```bash
transcribe plaud list                            # list the device's recordings (Bluetooth)
transcribe plaud list --backend usb --mount DIR  # complete listing via USB mass storage
transcribe plaud list --json                     # machine-readable output
transcribe plaud download                        # choose which recordings to download
transcribe plaud download --yes                  # download everything new, no prompt
transcribe plaud download --dir DIR              # save the recordings into DIR
```

The recorder is reached through the external
[plaude](https://github.com/Sumatoshi-tech/plaude-cli) CLI — over Bluetooth
Low Energy (default) or USB, **fully offline**: no Plaud cloud, no phone
app. `plaude` is user-provisioned (Rust toolchain; Linux with BlueZ for the
BLE backend); after a one-time `plaude auth bootstrap` (or
`plaude auth set-token <32-hex>`), `transcribe plaud list` connects to the
device and lists the recordings stored on it. Over BLE only *unsynced*
recordings are reported; use `--backend usb` for the complete listing.

`transcribe plaud download` shows the same table with row numbers and marks
recordings that are already on disk as `[downloaded]`, then asks which ones
to pull (numbers, `all`, or just <Enter> for everything not yet downloaded).
Each recording is saved as `<id>.wav` (playable, 16-bit mono 16 kHz) plus an
`<id>.asr` sidecar. On first run the tool asks where to save the recordings
— default is a `transcribe` subfolder of the Documents folder — and
remembers the choice in `plaud.json` next to the doctor's `environment.json`
(`%APPDATA%\transcribe` / `~/.local/share/transcribe`). Already-downloaded
recordings are skipped automatically; `--dir DIR` overrides the saved
location for one invocation, and `--yes` selects all new recordings without
prompting (also used automatically when stdin is not a terminal). BLE
downloads are slow (~500 B/s); plaude's progress bar is shown while the
transfer runs.

## Status

In progress. The **doctor** (requirement check and provisioning) and the
**Plaud Note integration** are implemented: `transcribe doctor` detects the
system, picks the backend, checks/downloads/builds whisper.cpp and llama.cpp,
and recommends models; `transcribe plaud list` connects to a Plaud Note via
the plaude CLI and lists its recordings; `transcribe plaud download` lets the
user pick which recordings to download (already-downloaded ones are marked
and skipped). Transcribing the downloaded recordings and summarizing them
come in the next steps.

## Development

See [CONTRIBUTING.md](CONTRIBUTING.md) for the development model (trunk-based,
squash-merge, Conventional Commits) and [AGENTS.md](AGENTS.md) for a
repository tour.

```bash
pip install -e ".[dev]"
ruff check src tests build build.py
ruff format --check src tests build build.py
pytest --cov
python build.py            # builds + validates the source archive
python build/sync_version.py --check
```
