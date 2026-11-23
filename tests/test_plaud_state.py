"""Tests for the persistent plaud state file (``plaud.json``)."""

from __future__ import annotations

import json
import os
from pathlib import Path

import pytest

from transcribe.plaud import state as plaud_state
from transcribe.plaud.state import (
    RECORDINGS_DIR_NAME,
    SCHEMA_VERSION,
    STATE_NAME,
    default_base_dir,
    default_recordings_dir,
    load_state,
    save_state,
    state_file,
)


def test_state_file_path(tmp_path) -> None:
    assert state_file(tmp_path) == tmp_path / STATE_NAME


def test_save_and_load_roundtrip(tmp_path) -> None:
    document = save_state(tmp_path / "recs", tmp_path)
    assert document["schema"] == SCHEMA_VERSION
    assert document["recordings_dir"] == str(Path(tmp_path / "recs").expanduser())

    loaded = load_state(tmp_path)
    assert loaded == document


def test_load_state_missing(tmp_path) -> None:
    assert load_state(tmp_path) is None


def test_save_state_cleans_up_temp_file_on_failure(
    tmp_path, monkeypatch: pytest.MonkeyPatch
) -> None:
    def broken_replace(src, dst):
        raise OSError("disk full")

    monkeypatch.setattr(plaud_state.os, "replace", broken_replace)
    with pytest.raises(OSError, match="disk full"):
        save_state("recs", tmp_path)
    assert not list(tmp_path.glob(".plaud-*"))


def test_save_state_survives_cleanup_failure(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    def broken_replace(src, dst):
        raise OSError("disk full")

    def broken_unlink(path):
        raise OSError("stuck file")

    monkeypatch.setattr(plaud_state.os, "replace", broken_replace)
    monkeypatch.setattr(plaud_state.os, "unlink", broken_unlink)
    with pytest.raises(OSError, match="disk full"):
        save_state("recs", tmp_path)


def test_load_state_corrupt(tmp_path) -> None:
    (tmp_path / STATE_NAME).write_text("{not json", encoding="utf-8")
    assert load_state(tmp_path) is None


def test_load_state_wrong_schema(tmp_path) -> None:
    (tmp_path / STATE_NAME).write_text(json.dumps({"schema": 99}), encoding="utf-8")
    assert load_state(tmp_path) is None


def test_load_state_non_dict(tmp_path) -> None:
    (tmp_path / STATE_NAME).write_text(json.dumps([1, 2]), encoding="utf-8")
    assert load_state(tmp_path) is None


def test_default_base_dir_windows(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(plaud_state, "_is_windows", lambda: True)
    monkeypatch.setenv("APPDATA", str(tmp_path))
    assert default_base_dir() == tmp_path / "transcribe"


def test_default_base_dir_posix(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(plaud_state, "_is_windows", lambda: False)
    monkeypatch.setenv("XDG_DATA_HOME", str(tmp_path))
    assert default_base_dir() == tmp_path / "transcribe"
    monkeypatch.delenv("XDG_DATA_HOME")
    assert default_base_dir() == Path(os.path.expanduser("~")) / ".local" / "share" / "transcribe"


def test_default_recordings_dir(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(plaud_state.os.path, "expanduser", lambda p: "/home/u" if p == "~" else p)
    assert default_recordings_dir() == Path("/home/u/Documents/transcribe")
    assert default_recordings_dir().name == RECORDINGS_DIR_NAME


def test_is_windows() -> None:
    assert plaud_state._is_windows() is (os.name == "nt")
