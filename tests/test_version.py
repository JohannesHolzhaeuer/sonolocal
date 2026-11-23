"""Tests for the transcribe version mirror."""

from __future__ import annotations

import re
from pathlib import Path

from transcribe.version import VERSION_TUPLE, __version__

ROOT = Path(__file__).resolve().parents[1]


def _pyproject_version() -> str:
    text = (ROOT / "pyproject.toml").read_text(encoding="utf-8")
    match = re.search(r'^version\s*=\s*"([^"]+)"\s*$', text, re.M)
    assert match, "no [project].version found in pyproject.toml"
    return match.group(1)


def test_version_matches_pyproject() -> None:
    # The runtime mirror must track the release-please source of truth.
    assert __version__ == _pyproject_version()


def test_version_tuple_matches_string() -> None:
    assert VERSION_TUPLE == tuple(int(p) for p in __version__.split("."))
