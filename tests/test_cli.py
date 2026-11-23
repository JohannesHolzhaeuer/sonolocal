"""Tests for the transcribe CLI entry point."""

from __future__ import annotations

import pytest

from transcribe import __version__, cli


def test_version_flag(capsys: pytest.CaptureFixture[str]) -> None:
    with pytest.raises(SystemExit) as excinfo:
        cli.main(["--version"])
    assert excinfo.value.code == 0
    captured = capsys.readouterr()
    assert f"transcribe {__version__}" in captured.out


def test_no_command_prints_help(capsys: pytest.CaptureFixture[str]) -> None:
    assert cli.main([]) == 0
    captured = capsys.readouterr()
    assert "doctor" in captured.out


def test_parser_metadata() -> None:
    parser = cli.build_parser()
    assert parser.prog == "transcribe"


def test_doctor_wires_arguments(
    monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    seen: dict = {}

    def fake_run_doctor(args, print_fn=print, input_fn=None) -> int:
        seen["args"] = args
        seen["input_fn"] = input_fn
        return 42

    monkeypatch.setattr(cli, "run_doctor", fake_run_doctor)
    monkeypatch.setattr(cli.sys.stdin, "isatty", lambda: False)

    assert (
        cli.main(["doctor", "--dir", "x", "--backend", "cuda", "--check", "--dry-run", "--yes"])
        == 42
    )
    args = seen["args"]
    assert args.dir == "x"
    assert args.backend == "cuda"
    assert args.check_only is True
    assert args.dry_run is True
    assert args.assume_yes is True
    assert seen["input_fn"] is None


def test_doctor_error_reports_and_exits_2(
    monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    def fake_run_doctor(args, print_fn=print, input_fn=None) -> int:
        raise cli.DoctorError("boom")

    monkeypatch.setattr(cli, "run_doctor", fake_run_doctor)
    monkeypatch.setattr(cli.sys.stdin, "isatty", lambda: False)
    assert cli.main(["doctor"]) == 2
    assert "error: boom" in capsys.readouterr().err
