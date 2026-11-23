"""Command line entry point for transcribe.

This is the CLI skeleton: only ``--version`` works so far. Subcommands
(``doctor`` for the requirement check/provisioning, then transcription and
summarization) are added in later steps.
"""

from __future__ import annotations

import argparse

from transcribe.version import __version__


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="transcribe",
        description=(
            "Transcribe audio files locally with whisper and summarize the "
            "result locally with llama."
        ),
    )
    parser.add_argument("--version", action="version", version=f"transcribe {__version__}")
    return parser


def main(argv: list[str] | None = None) -> int:
    build_parser().parse_args(argv)
    print("transcribe: no subcommands implemented yet (see README.md).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
