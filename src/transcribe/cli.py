"""Command line entry point for transcribe.

Subcommands:

* ``doctor`` - check the local environment and download/build the missing
  tools (whisper.cpp, llama.cpp). See the module docstring of
  :mod:`transcribe.doctor.doctor`.
* ``plaud`` - work with a Plaud Note voice recorder through the plaude CLI
  (``plaud list`` lists the recordings stored on the device). See the
  module docstring of :mod:`transcribe.plaud.plaud`.

Transcription and summarization subcommands are added in later steps.
"""

from __future__ import annotations

import argparse
import sys

from transcribe import __version__
from transcribe.doctor.backends import BACKENDS as DOCTOR_BACKENDS
from transcribe.doctor.doctor import DoctorArgs, DoctorError, run_doctor
from transcribe.plaud.client import BACKENDS as PLAUD_BACKENDS
from transcribe.plaud.plaud import PlaudListArgs, run_plaud_list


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
        choices=("auto", *DOCTOR_BACKENDS),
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

    plaud = sub.add_parser(
        "plaud",
        help="work with a Plaud Note voice recorder (via the plaude CLI)",
        description=(
            "Talk to a Plaud Note voice recorder through the plaude CLI "
            "(Bluetooth Low Energy or USB). The device is offline; nothing "
            "goes through the Plaud cloud or a phone."
        ),
    )
    plaud_sub = plaud.add_subparsers(dest="plaud_command", metavar="command")
    plaud_list = plaud_sub.add_parser(
        "list",
        help="list the recordings stored on the device",
    )
    plaud_list.add_argument(
        "--backend",
        choices=PLAUD_BACKENDS,
        default="ble",
        help="transport to the device (default: ble)",
    )
    plaud_list.add_argument(
        "--mount",
        default=None,
        metavar="DIR",
        help="USB mount point of the device (required with --backend usb)",
    )
    plaud_list.add_argument(
        "--json",
        dest="plaud_json",
        action="store_true",
        help="print the recordings as JSON",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    if args.command == "plaud":
        if getattr(args, "plaud_command", None) != "list":
            # `transcribe plaud` without a subcommand: print its help (exit 0)
            parser.parse_args(["plaud", "--help"])
        return run_plaud_list(
            PlaudListArgs(
                backend=args.backend,
                mount=args.mount,
                as_json=args.plaud_json,
            )
        )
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
