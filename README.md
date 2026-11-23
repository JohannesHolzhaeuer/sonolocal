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

## Status

In progress — the repository is freshly set up. The first implementation step
is the requirement check and provisioning ("doctor"): detect the system,
verify what is installed, and download/build the missing tools. Transcription
and summarization come after.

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
