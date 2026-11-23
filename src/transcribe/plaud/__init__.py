"""Plaud Note access: list recordings on the device via the plaude CLI."""

from transcribe.plaud.client import (
    BACKENDS,
    PlaudClient,
    PlaudError,
    Recording,
    find_plaud,
    parse_recordings,
)
from transcribe.plaud.plaud import PlaudListArgs, run_plaud_list

__all__ = [
    "BACKENDS",
    "PlaudClient",
    "PlaudError",
    "PlaudListArgs",
    "Recording",
    "find_plaud",
    "parse_recordings",
    "run_plaud_list",
]
