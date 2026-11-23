"""Access a Plaud Note voice recorder through the external ``plaude`` CLI.

transcribe talks to a Plaud Note device *only* through the ``plaude`` binary
(https://github.com/Sumatoshi-tech/plaude-cli, MIT). That tool connects to the
device over Bluetooth Low Energy (default) or USB mass storage and lists the
recordings stored on it. It is user-provisioned (Rust toolchain; Linux with
BlueZ for the BLE backend), invoked via subprocess, and never imported - see
AGENTS.md, golden rule 1.

All I/O is injectable (a ``runner`` callable), so the whole module is
unit-testable offline, the same way the doctor's provisioner is.
"""

from __future__ import annotations

import json
import shutil
import subprocess
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path

#: ``plaude`` exit codes (see the plaude-cli user guide, "Exit Codes").
EXIT_OK = 0
EXIT_DEVICE_UNREACHABLE = 69
EXIT_AUTH_REQUIRED = 77
EXIT_TOKEN_REJECTED = 78

PLAUD_REPO = "https://github.com/Sumatoshi-tech/plaude-cli"

#: Transports a user can select. ``sim`` (in-process simulator) exists in
#: plaude for its own tests and is deliberately not surfaced here.
BACKENDS: tuple[str, ...] = ("ble", "usb")

#: One plaude invocation: ``(returncode, stdout, stderr)``.
Runner = Callable[[Sequence[str]], tuple[int, str, str]]

_INSTALL_HINT = (
    f"install the plaude CLI from {PLAUD_REPO} (Rust toolchain, and Linux "
    "with BlueZ for the BLE backend): clone the repo and run `make install`"
)


class PlaudError(RuntimeError):
    """A plaude/device problem, with a user-facing message and optional hint."""

    def __init__(self, message: str, hint: str = "") -> None:
        super().__init__(message)
        self.hint = hint


@dataclass(frozen=True)
class Recording:
    """One recording on the device.

    Mirrors the JSON object ``plaude files list --output json`` emits per
    entry; sizes are 0 for the file kind the backend does not deliver.
    """

    id: str
    kind: str
    started_at_unix_seconds: int
    wav_size: int
    asr_size: int

    @property
    def started_at(self) -> datetime:
        """Local time the recording started on the device."""
        return datetime.fromtimestamp(self.started_at_unix_seconds)

    @property
    def duration_seconds(self) -> float:
        """Estimated duration, using the same rules as plaude's own table.

        BLE delivers Opus ASR (an 80-byte frame is 20 ms of audio); USB
        delivers 16-bit mono 16 kHz PCM WAV (32000 B/s, minus a ~512-byte
        header). 0.0 when neither size is known.
        """
        if self.asr_size > 0:
            return (self.asr_size / 80.0) * 0.02
        if self.wav_size > 0:
            return max(self.wav_size - 512, 0) / 32000.0
        return 0.0

    def size_label(self) -> str:
        """Human-readable size of the file(s) available for this recording."""
        if self.wav_size > 0 and self.asr_size > 0:
            return f"{format_bytes(self.wav_size)} wav, {format_bytes(self.asr_size)} asr"
        if self.wav_size > 0:
            return f"{format_bytes(self.wav_size)} wav"
        if self.asr_size > 0:
            return f"{format_bytes(self.asr_size)} asr"
        return "—"


def format_bytes(num_bytes: int) -> str:
    """``5 B`` / ``26.4 KB`` / ``1.2 MB`` (binary units, one decimal)."""
    if num_bytes >= 1_048_576:
        return f"{num_bytes / 1_048_576:.1f} MB"
    if num_bytes >= 1024:
        return f"{num_bytes / 1024:.1f} KB"
    return f"{num_bytes} B"


def format_duration(seconds: float) -> str:
    """``6s`` / ``1m 04s``; ``—`` when the duration is unknown."""
    if seconds <= 0:
        return "—"
    total = int(seconds)
    if total >= 60:
        return f"{total // 60}m {total % 60:02d}s"
    return f"{total}s"


def parse_recordings(payload: str) -> list[Recording]:
    """Parse the JSON array printed by ``plaude files list --output json``."""
    try:
        data = json.loads(payload)
    except ValueError:
        raise PlaudError(f"plaude did not print JSON: {payload.strip()[:120]!r}") from None
    if not isinstance(data, list):
        raise PlaudError(
            f"unexpected plaude output (expected a JSON array, got {type(data).__name__})"
        )
    recordings: list[Recording] = []
    for index, entry in enumerate(data):
        recordings.append(_parse_entry(entry, index))
    return recordings


def _parse_entry(entry: object, index: int) -> Recording:
    if not isinstance(entry, dict):
        raise PlaudError(f"recording #{index} is not a JSON object")
    required = ("id", "kind", "started_at_unix_seconds", "wav_size", "asr_size")
    missing = [key for key in required if key not in entry]
    if missing:
        raise PlaudError(f"recording #{index} is missing keys: {', '.join(missing)}")
    try:
        return Recording(
            id=str(entry["id"]),
            kind=str(entry["kind"]),
            started_at_unix_seconds=int(entry["started_at_unix_seconds"]),
            wav_size=int(entry["wav_size"]),
            asr_size=int(entry["asr_size"]),
        )
    except (TypeError, ValueError) as exc:
        raise PlaudError(f"recording #{index} has an invalid value: {exc}") from None


def describe_failure(returncode: int, stderr: str) -> PlaudError:
    """Map a non-zero ``plaude`` exit code to a PlaudError with a hint."""
    detail = stderr.strip().splitlines()[-1].strip() if stderr.strip() else ""
    if returncode == EXIT_DEVICE_UNREACHABLE:
        message = "the Plaud Note is unreachable"
        if detail:
            message += f" ({detail})"
        return PlaudError(
            message,
            hint="is the device switched on, in Bluetooth range, and not connected to a phone?",
        )
    if returncode == EXIT_AUTH_REQUIRED:
        return PlaudError(
            "no plaude auth token is stored",
            hint="one-time setup: run `plaude auth bootstrap` (with the Plaud app) "
            "or `plaude auth set-token <32-hex-token>`",
        )
    if returncode == EXIT_TOKEN_REJECTED:
        return PlaudError(
            "the stored plaude token was rejected by the device",
            hint="run `plaude auth bootstrap` again to capture a fresh token",
        )
    message = f"plaude failed with exit code {returncode}"
    if detail:
        message += f": {detail}"
    return PlaudError(message)


def find_plaud() -> str | None:
    """Path of the ``plaude`` binary on PATH, or ``None`` when not installed."""
    return shutil.which("plaude")


def is_downloaded(rec_dir: str | Path, rec_id: str) -> bool:
    """True when at least one file of the recording is in the directory."""
    base = Path(rec_dir)
    return (base / f"{rec_id}.wav").is_file() or (base / f"{rec_id}.asr").is_file()


def default_runner(cmd: Sequence[str], timeout: float = 120.0) -> tuple[int, str, str]:
    """Run one plaude command; expected failures are reported, never raised."""
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout)
    except (OSError, subprocess.SubprocessError):
        return 1, "", "plaude could not be started"
    return proc.returncode, proc.stdout, proc.stderr


#: One streaming plaude invocation: stdout/stderr go to the console
#: (so plaude's progress bar is visible), the return code comes back.
StreamRunner = Callable[[Sequence[str]], int]


def default_stream_runner(cmd: Sequence[str]) -> int:
    """Run one plaude command with inherited stdio.

    Used for downloads: BLE transfers run at ~500 B/s, so a 1 MB recording
    takes ~30 minutes and the user needs to see plaude's progress bar.
    """
    try:
        proc = subprocess.run(cmd)
    except (OSError, subprocess.SubprocessError):
        return 1
    return proc.returncode


class PlaudClient:
    """Runs ``plaude`` commands; the runner is injectable for offline tests."""

    def __init__(
        self,
        plaude: str | None = None,
        runner: Runner | None = None,
        stream_runner: StreamRunner | None = None,
        timeout: float = 120.0,
    ) -> None:
        self.plaud = plaude or find_plaud()
        if self.plaud is None:
            raise PlaudError("the plaude CLI is not installed", hint=_INSTALL_HINT)
        self._timeout = timeout
        self._runner = runner or (lambda cmd: default_runner(cmd, self._timeout))
        self._stream_runner = stream_runner or default_stream_runner

    def list_recordings(self, backend: str = "ble", mount: str | None = None) -> list[Recording]:
        """List the recordings on the device.

        Note: over BLE only *unsynced* recordings are reported; use the USB
        backend for the complete listing.
        """
        if backend not in BACKENDS:
            raise PlaudError(
                f"unknown plaude backend {backend!r}; expected one of {', '.join(BACKENDS)}"
            )
        cmd = [self.plaud, "--backend", backend]
        if mount:
            cmd += ["--mount", str(mount)]
        cmd += ["files", "list", "--output", "json"]
        returncode, stdout, stderr = self._runner(cmd)
        if returncode != EXIT_OK:
            raise describe_failure(returncode, stderr)
        return parse_recordings(stdout)

    def download_recording(
        self,
        rec_id: str,
        dest_dir: str | Path,
        backend: str = "ble",
        mount: str | None = None,
    ) -> None:
        """Download one recording (``<id>.wav`` + ``<id>.asr``) into ``dest_dir``.

        plaude creates the directory if needed, shows its own progress bar
        (inherited stdio), and decodes the Opus payload to a playable WAV.
        Raises :class:`PlaudError` on failure.
        """
        if backend not in BACKENDS:
            raise PlaudError(
                f"unknown plaude backend {backend!r}; expected one of {', '.join(BACKENDS)}"
            )
        cmd = [self.plaud, "--backend", backend]
        if mount:
            cmd += ["--mount", str(mount)]
        cmd += ["files", "pull-one", str(rec_id), "-o", str(dest_dir)]
        returncode = self._stream_runner(cmd)
        if returncode != EXIT_OK:
            raise describe_failure(returncode, "")
