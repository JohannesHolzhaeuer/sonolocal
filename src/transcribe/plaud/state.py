"""Persistent plaud state (``plaud.json``) in the shared transcribe directory.

Remembers where Plaud Note recordings are saved, so only the first start
asks. The state file lives next to the doctor's ``environment.json``
(``%APPDATA%\\transcribe`` or ``$XDG_DATA_HOME/transcribe``).
"""

from __future__ import annotations

import json
import os
import tempfile
from datetime import UTC, datetime
from pathlib import Path

STATE_NAME = "plaud.json"
SCHEMA_VERSION = 1

#: Name of the recordings subfolder created in the user's Documents folder.
RECORDINGS_DIR_NAME = "transcribe"


def _is_windows() -> bool:
    return os.name == "nt"


def default_base_dir() -> Path:
    """``%APPDATA%\\transcribe`` on Windows, ``$XDG_DATA_HOME`` (or
    ``~/.local/share``) elsewhere - the same place the doctor uses."""
    home = Path(os.path.expanduser("~"))
    if _is_windows():
        root = Path(os.environ.get("APPDATA", str(home / "AppData" / "Roaming")))
    else:
        root = Path(os.environ.get("XDG_DATA_HOME", str(home / ".local" / "share")))
    return root / "transcribe"


def default_recordings_dir() -> Path:
    """The ``transcribe`` subfolder of the user's Documents folder."""
    return Path(os.path.expanduser("~")) / "Documents" / RECORDINGS_DIR_NAME


def state_file(base_dir: str | Path | None = None) -> Path:
    return Path(base_dir or default_base_dir()) / STATE_NAME


def load_state(base_dir: str | Path | None = None) -> dict | None:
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


def save_state(recordings_dir: str | Path, base_dir: str | Path | None = None) -> dict:
    """Write the state file atomically and return the stored document."""
    base = Path(base_dir or default_base_dir())
    base.mkdir(parents=True, exist_ok=True)
    now = datetime.now(UTC).isoformat(timespec="seconds")
    document = {
        "schema": SCHEMA_VERSION,
        "created_at": now,
        "updated_at": now,
        "recordings_dir": str(Path(recordings_dir).expanduser()),
    }
    fd, tmp = tempfile.mkstemp(dir=base, prefix=".plaud-", suffix=".json")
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
