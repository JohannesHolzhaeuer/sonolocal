"""Plaud Note access: list and download recordings via the plaude CLI."""

from transcribe.plaud.client import (
    BACKENDS,
    PlaudClient,
    PlaudError,
    Recording,
    find_plaud,
    is_downloaded,
    parse_recordings,
)
from transcribe.plaud.plaud import (
    PlaudDownloadArgs,
    PlaudListArgs,
    run_plaud_download,
    run_plaud_list,
)
from transcribe.plaud.state import default_recordings_dir, load_state, save_state

__all__ = [
    "BACKENDS",
    "PlaudClient",
    "PlaudDownloadArgs",
    "PlaudError",
    "PlaudListArgs",
    "Recording",
    "default_recordings_dir",
    "find_plaud",
    "is_downloaded",
    "load_state",
    "parse_recordings",
    "run_plaud_download",
    "run_plaud_list",
    "save_state",
]
