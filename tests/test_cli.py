"""Tests for the transcribe CLI skeleton."""

from __future__ import annotations

import pytest

from transcribe import __version__, cli


def test_version_flag(capsys: pytest.CaptureFixture[str]) -> None:
    with pytest.raises(SystemExit) as excinfo:
        cli.main(["--version"])
    assert excinfo.value.code == 0
    captured = capsys.readouterr()
    assert f"transcribe {__version__}" in captured.out


def test_no_subcommands_yet(capsys: pytest.CaptureFixture[str]) -> None:
    assert cli.main([]) == 0
    captured = capsys.readouterr()
    assert "no subcommands implemented yet" in captured.out


def test_parser_metadata() -> None:
    parser = cli.build_parser()
    assert parser.prog == "transcribe"
