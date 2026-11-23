"""Command line entry point for transcribe.

Subcommands:

* ``doctor`` - check the local environment and download/build the missing
  tools (whisper.cpp, llama.cpp). See the module docstring of
  :mod:`transcribe.doctor.doctor`.

Transcription and summarization subcommands are added in later steps.
"""

from __future__ import annotations

import argparse
import sys

from transcribe import __version__
from transcribe.doctor.backends import BACKENDS
from transcribe.doctor.doctor import DoctorArgs, DoctorError, run_doctor


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="transcribe",
        description=(
            "Transcribe audio files locally with whisper and summarize the "
            "result locally with llama."
        ),
    )
    parser.add_argument("--version", action="version", version=f"transcribe {__version__}")
    sub = parser.add_subparsers(dest="command", metavar="command")

    doctor = sub.add_parser(
        "doctor",
        help="check and set up the local environment (tools + model recommendations)",
        description=(
            "Detect the system (CPU/RAM/GPU), pick a runtime backend "
            "(CUDA/Vulkan/CPU), check whether whisper.cpp and llama.cpp are "
            "installed, and download or build whatever is missing into the "
            "chosen directory. Build files go to the temp area only."
        ),
    )
    doctor.add_argument(
        "--dir",
        default=None,
        metavar="DIR",
        help="base directory for tools and models (default: first-run prompt, "
        "then %%APPDATA%%\\transcribe or ~/.local/share/transcribe)",
    )
    doctor.add_argument(
        "--backend",
        choices=("auto", *BACKENDS),
        default="auto",
        help="runtime backend to provision (default: auto-detect)",
    )
    doctor.add_argument(
        "--check",
        action="store_true",
        help="only check the environment, do not download or build anything",
    )
    doctor.add_argument(
        "--dry-run",
        action="store_true",
        help="show what would be downloaded or built, then stop",
    )
    doctor.add_argument(
        "--yes",
        action="store_true",
        help="do not ask for confirmation before downloading",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    if args.command != "doctor":
        parser.print_help()
        return 0
    # Non-interactive stdin (pipes, CI, installed exe without a console) means
    # the doctor must not block on a prompt; it uses defaults or aborts safely.
    input_fn = input if sys.stdin.isatty() else None
    doctor_args = DoctorArgs(
        dir=args.dir,
        backend=args.backend,
        check_only=args.check,
        dry_run=args.dry_run,
        assume_yes=args.yes,
    )
    try:
        return run_doctor(doctor_args, input_fn=input_fn)
    except DoctorError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
