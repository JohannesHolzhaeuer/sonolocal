"""The ``transcribe plaud`` flow: connect to a Plaud Note and list recordings.

Glues the :class:`transcribe.plaud.client.PlaudClient` to the CLI, mirroring
how :mod:`transcribe.doctor.doctor` glues the doctor pieces together: all
output goes through an injectable ``print_fn`` so the flow is testable.
"""

from __future__ import annotations

import json
from collections.abc import Callable
from dataclasses import asdict, dataclass

from transcribe.plaud.client import (
    BACKENDS,
    PlaudClient,
    PlaudError,
    Recording,
    format_duration,
)

PrintFn = Callable[..., None]

#: One unsynced-vs-full-listing caveat, shown for the BLE backend.
_BLE_NOTE = (
    "note: over BLE only unsynced recordings are listed; use --backend usb for the complete listing"
)


@dataclass
class PlaudListArgs:
    """Normalized ``transcribe plaud list`` arguments."""

    backend: str = "ble"
    mount: str | None = None
    as_json: bool = False


_TABLE_HEADER = f"{'ID':<12} {'KIND':<5} {'STARTED':<19} {'DURATION':<10} SIZE"


def format_recording(recording: Recording) -> str:
    """One table row, aligned with :data:`_TABLE_HEADER`."""
    return (
        f"{recording.id:<12} {recording.kind:<5} "
        f"{recording.started_at:%Y-%m-%d %H:%M:%S}  "
        f"{format_duration(recording.duration_seconds):<10} {recording.size_label()}"
    )


def run_plaud_list(
    args: PlaudListArgs,
    print_fn: PrintFn = print,
    client: PlaudClient | None = None,
) -> int:
    """Connect to the device and list its recordings; returns the exit code.

    Exit codes: 0 on success (including an empty listing), 1 when the device
    or plaude fails, 2 when the plaude CLI is not installed.
    """
    if args.backend not in BACKENDS:
        print_fn(f"error: unknown backend {args.backend!r}; expected one of {', '.join(BACKENDS)}")
        return 2
    if args.mount and args.backend != "usb":
        print_fn("error: --mount is only used with --backend usb")
        return 2
    try:
        plaud = client or PlaudClient()
    except PlaudError as exc:
        print_fn(f"error: {exc}")
        print_fn(f"hint: {exc.hint}")
        return 2

    if not args.as_json:
        print_fn(f"Connecting to the Plaud Note ({args.backend}) ...")
    try:
        recordings = plaud.list_recordings(args.backend, args.mount)
    except PlaudError as exc:
        print_fn(f"error: {exc}")
        if exc.hint:
            print_fn(f"hint: {exc.hint}")
        return 1

    if args.as_json:
        print_fn(json.dumps([asdict(rec) for rec in recordings], indent=2))
        return 0

    if not recordings:
        print_fn("No recordings on the device.")
        if args.backend == "ble":
            print_fn(_BLE_NOTE)
        return 0

    print_fn("")
    print_fn(_TABLE_HEADER)
    for recording in recordings:
        print_fn(format_recording(recording))
    print_fn("")
    print_fn(f"{len(recordings)} recording(s) on the device.")
    if args.backend == "ble":
        print_fn(_BLE_NOTE)
    return 0
