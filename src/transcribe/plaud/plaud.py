"""The ``transcribe plaud`` flow: connect to a Plaud Note and list or
download recordings.

Glues the :class:`transcribe.plaud.client.PlaudClient` to the CLI,
mirroring how :mod:`transcribe.doctor.doctor` glues the doctor pieces
together: all output and all interactive input go through injectable
callables so the flow is testable (and never blocks non-tty stdin).
"""

from __future__ import annotations

import json
import re
from collections.abc import Callable
from dataclasses import asdict, dataclass
from pathlib import Path

from transcribe.plaud.client import (
    BACKENDS,
    PlaudClient,
    PlaudError,
    Recording,
    format_duration,
    is_downloaded,
)
from transcribe.plaud.state import (
    default_recordings_dir,
    load_state,
    save_state,
)

InputFn = Callable[[str], str]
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

#: Header for the download selection table (adds the row number).
_SELECTION_HEADER = f"{'#':>2}  " + _TABLE_HEADER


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


# -- download -------------------------------------------------------------------


@dataclass
class PlaudDownloadArgs:
    """Normalized ``transcribe plaud download`` arguments."""

    backend: str = "ble"
    mount: str | None = None
    dir: str | None = None
    yes: bool = False


def resolve_recordings_dir(
    explicit_dir: str | None,
    print_fn: PrintFn = print,
    input_fn: InputFn | None = None,
    state: dict | None = None,
) -> tuple[Path, bool]:
    """Decide the recordings directory: explicit flag > saved state > prompt.

    On first run (no state) the user is shown the default location - a
    ``transcribe`` subfolder of the Documents folder - and may type any
    other path; <Enter> accepts the default. Without interactive input the
    default is used without asking.

    Returns ``(directory, persist)``; ``persist`` is True only when the
    choice was made now (prompt or first-run default), so callers should
    :func:`save_state` exactly then. A ``--dir`` override is per-invocation.
    """
    if explicit_dir:
        return Path(explicit_dir).expanduser(), False
    saved = state if state is not None else load_state()
    if isinstance(saved, dict) and isinstance(saved.get("recordings_dir"), str):
        return Path(saved["recordings_dir"]), False
    default = default_recordings_dir()
    if input_fn is None:
        return default, True
    print_fn("First run: where should transcribe save the Plaud recordings?")
    try:
        answer = input_fn(f"Recordings directory [{default}]: ").strip()
    except (EOFError, OSError):
        print_fn("No interactive input; using the default location.")
        return default, True
    return (Path(answer).expanduser() if answer else default), True


def parse_selection(raw: str, count: int) -> list[int] | None:
    """Parse the selection prompt answer into 1-based indexes.

    <Enter> (or ``d``) yields ``None`` = the default (all not yet
    downloaded); ``a``/``all`` yields every index. Anything else must be
    numbers separated by commas and/or spaces; raises ValueError for
    unparseable answers or out-of-range numbers.
    """
    text = raw.strip().lower()
    if text in ("", "d", "default"):
        return None
    if text in ("a", "all"):
        return list(range(1, count + 1))
    parts = [part for part in re.split(r"[,\s]+", text) if part]
    try:
        numbers = [int(part) for part in parts]
    except ValueError:
        raise ValueError(
            f"expected 'all', numbers separated by commas (e.g. 1,3), or just <Enter>: {raw!r}"
        ) from None
    if not numbers:
        return None
    out_of_range = [n for n in numbers if not 1 <= n <= count]
    if out_of_range:
        raise ValueError(f"{', '.join(str(n) for n in out_of_range)} is out of range (1-{count})")
    return sorted(set(numbers))


def format_selection_row(index: int, recording: Recording, downloaded: bool) -> str:
    """One numbered table row; already-downloaded recordings get a marker."""
    row = f"{index:>2}  {format_recording(recording)}"
    return row + "  [downloaded]" if downloaded else row


def _choose_selection(
    pending: list[int],
    count: int,
    args: PlaudDownloadArgs,
    print_fn: PrintFn,
    input_fn: InputFn | None,
) -> list[int]:
    """Ask which recordings to download; ``pending`` = 1-based indexes of
    the not-yet-downloaded ones, ``count`` = total recordings on the
    device. ``--yes`` or no interactive input selects all pending without
    asking."""
    if args.yes or input_fn is None:
        return pending
    while True:
        try:
            raw = input_fn(
                "Which recordings to download? "
                "numbers (e.g. 1,3), 'all', or <Enter> for all not yet downloaded: "
            )
        except (EOFError, OSError):
            print_fn("No interactive input; downloading all not yet downloaded.")
            return pending
        try:
            selection = parse_selection(raw, count)
        except ValueError as exc:
            print_fn(f"Invalid selection: {exc}")
            continue
        return pending if selection is None else selection


def run_plaud_download(
    args: PlaudDownloadArgs,
    print_fn: PrintFn = print,
    input_fn: InputFn | None = None,
    client: PlaudClient | None = None,
) -> int:
    """Connect to the device, let the user pick recordings, download them.

    Already-downloaded recordings are marked in the selection table and
    skipped. On first run the user is asked where to save the recordings
    (default: a ``transcribe`` subfolder of the Documents folder); the
    choice is remembered in ``plaud.json``.

    Exit codes: 0 on success (including "nothing to download"), 1 when the
    device or plaude fails, 2 for invalid arguments or a missing plaude CLI.
    """
    if args.backend not in BACKENDS:
        print_fn(f"error: unknown backend {args.backend!r}; expected one of {', '.join(BACKENDS)}")
        return 2
    if args.mount and args.backend != "usb":
        print_fn("error: --mount is only used with --backend usb")
        return 2

    rec_dir, persist = resolve_recordings_dir(args.dir, print_fn, input_fn)
    if persist:
        save_state(rec_dir)
    try:
        rec_dir.mkdir(parents=True, exist_ok=True)
    except OSError as exc:
        print_fn(f"error: cannot create recordings directory {rec_dir}: {exc}")
        return 2

    try:
        plaud = client or PlaudClient()
    except PlaudError as exc:
        print_fn(f"error: {exc}")
        print_fn(f"hint: {exc.hint}")
        return 2

    try:
        recordings = plaud.list_recordings(args.backend, args.mount)
    except PlaudError as exc:
        print_fn(f"error: {exc}")
        if exc.hint:
            print_fn(f"hint: {exc.hint}")
        return 1

    if not recordings:
        print_fn("No recordings on the device.")
        if args.backend == "ble":
            print_fn(_BLE_NOTE)
        return 0

    downloaded_flags = [is_downloaded(rec_dir, rec.id) for rec in recordings]
    pending = [i for i, done in enumerate(downloaded_flags, start=1) if not done]
    print_fn("")
    print_fn(f"Recordings will be saved to {rec_dir}")
    print_fn("")
    print_fn(_SELECTION_HEADER)
    for index, (rec, done) in enumerate(zip(recordings, downloaded_flags, strict=True), start=1):
        print_fn(format_selection_row(index, rec, done))

    if not pending:
        print_fn("\nNothing to download.")
        return 0
    selection = _choose_selection(pending, len(recordings), args, print_fn, input_fn)
    saved = skipped = failed = 0
    for index in selection:
        rec = recordings[index - 1]
        if downloaded_flags[index - 1]:
            print_fn(f"{rec.id} already downloaded; skipping")
            skipped += 1
            continue
        print_fn(f"Downloading {rec.id} ...")
        try:
            plaud.download_recording(rec.id, rec_dir, args.backend, args.mount)
        except PlaudError as exc:
            failed += 1
            print_fn(f"error: {exc}")
            if exc.hint:
                print_fn(f"hint: {exc.hint}")
            continue
        saved += 1

    if failed:
        print_fn(f"\n{failed} download(s) failed; see the errors above.")
        return 1
    if saved:
        print_fn(f"\nSaved {saved} recording(s) to {rec_dir}")
    return 0
