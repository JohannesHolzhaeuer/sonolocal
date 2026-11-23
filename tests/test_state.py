"""Tests for the persistent doctor state file."""

from __future__ import annotations

import json

import pytest

from transcribe.doctor.state import (
    SCHEMA_VERSION,
    STATE_NAME,
    load_state,
    save_state,
    state_file,
    state_is_current,
)


def test_state_file_path(tmp_path) -> None:
    assert state_file(tmp_path) == tmp_path / STATE_NAME


def test_save_and_load_roundtrip(tmp_path) -> None:
    tools = {"whisper": {"binary": "tools/whisper/main.exe", "version": "v1.7"}}
    document = save_state(tmp_path, "cuda", tools)
    assert document["schema"] == SCHEMA_VERSION
    assert document["backend"] == "cuda"
    assert document["tools"] == tools

    loaded = load_state(tmp_path)
    assert loaded == document


def test_load_state_missing(tmp_path) -> None:
    assert load_state(tmp_path) is None


def test_save_state_cleans_up_temp_file_on_failure(
    tmp_path, monkeypatch: pytest.MonkeyPatch
) -> None:
    from transcribe.doctor import state as state_mod

    def broken_replace(src, dst):
        raise OSError("disk full")

    monkeypatch.setattr(state_mod.os, "replace", broken_replace)
    with pytest.raises(OSError, match="disk full"):
        save_state(tmp_path, "cpu", {})
    # the temp file is cleaned up when the write/replace fails
    assert not list(tmp_path.glob(".environment-*"))


def test_save_state_survives_cleanup_failure(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    from transcribe.doctor import state as state_mod

    def broken_replace(src, dst):
        raise OSError("disk full")

    def broken_unlink(path):
        raise OSError("stuck file")

    monkeypatch.setattr(state_mod.os, "replace", broken_replace)
    monkeypatch.setattr(state_mod.os, "unlink", broken_unlink)
    # the original error (not the cleanup error) propagates
    with pytest.raises(OSError, match="disk full"):
        save_state(tmp_path, "cpu", {})


def test_load_state_corrupt(tmp_path) -> None:
    (tmp_path / STATE_NAME).write_text("{not json", encoding="utf-8")
    assert load_state(tmp_path) is None


def test_load_state_wrong_schema(tmp_path) -> None:
    (tmp_path / STATE_NAME).write_text(json.dumps({"schema": 99}), encoding="utf-8")
    assert load_state(tmp_path) is None


def test_state_is_current() -> None:
    state = {"tools": {"whisper": {"binary": "tools/whisper/main.exe"}}}
    assert state_is_current(state, "/nonexistent") is False

    state = {"tools": {}}
    assert state_is_current(state, "/nonexistent") is False

    state = {"tools": "nope"}
    assert state_is_current(state, "/nonexistent") is False

    state = {"tools": {"whisper": {"binary": None}}}
    assert state_is_current(state, "/nonexistent") is False


def test_state_is_current_with_existing_binary(tmp_path) -> None:
    binary = tmp_path / "tools" / "whisper" / "main.exe"
    binary.parent.mkdir(parents=True)
    binary.write_bytes(b"exe")
    state = {"tools": {"whisper": {"binary": "tools/whisper/main.exe"}}}
    assert state_is_current(state, tmp_path) is True
    binary.unlink()
    assert state_is_current(state, tmp_path) is False
