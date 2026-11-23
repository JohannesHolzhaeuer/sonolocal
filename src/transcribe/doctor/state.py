"""Persistent doctor state (``environment.json``) in the chosen base directory.

The state records which backend was selected and where each tool's binary
lives, so later starts can skip the (slow) re-check when nothing moved.
"""

from __future__ import annotations

import json
import os
import tempfile
from collections.abc import Mapping
from datetime import UTC, datetime
from pathlib import Path

STATE_NAME = "environment.json"
SCHEMA_VERSION = 1


def state_file(base_dir: str | Path) -> Path:
    return Path(base_dir) / STATE_NAME


def load_state(base_dir: str | Path) -> dict | None:
    """Read the state file; ``None`` when missing or unreadable/corrupt."""
    path = state_file(base_dir)
    if not path.is_file():
        return None
    try:
        with open(path, encoding="utf-8") as handle:
            data = json.load(handle)
    except (OSError, ValueError):
        return None
    if not isinstance(data, dict) or data.get("schema") != SCHEMA_VERSION:
        return None
    return data


def save_state(base_dir: str | Path, backend: str, tools: Mapping[str, dict]) -> dict:
    """Write the state file atomically and return the stored document."""
    base = Path(base_dir)
    base.mkdir(parents=True, exist_ok=True)
    now = datetime.now(UTC).isoformat(timespec="seconds")
    document = {
        "schema": SCHEMA_VERSION,
        "created_at": now,
        "updated_at": now,
        "backend": backend,
        "tools": dict(tools),
    }
    fd, tmp = tempfile.mkstemp(dir=base, prefix=".environment-", suffix=".json")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            json.dump(document, handle, indent=2)
            handle.write("\n")
        os.replace(tmp, state_file(base))
    except BaseException:
        try:
            os.unlink(tmp)
        except OSError:
            pass
        raise
    return document


def state_is_current(state: dict, base_dir: str | Path) -> bool:
    """True when every recorded tool binary still exists on disk."""
    base = Path(base_dir)
    tools = state.get("tools")
    if not isinstance(tools, dict) or not tools:
        return False
    for entry in tools.values():
        binary = entry.get("binary") if isinstance(entry, dict) else None
        if not binary or not (base / binary).is_file():
            return False
    return True
