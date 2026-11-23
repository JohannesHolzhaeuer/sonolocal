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


def test_plaud_list_wires_arguments(monkeypatch: pytest.MonkeyPatch) -> None:
    seen: dict = {}

    def fake_run_plaud_list(args, print_fn=print) -> int:
        seen["args"] = args
        return 7

    monkeypatch.setattr(cli, "run_plaud_list", fake_run_plaud_list)
    assert cli.main(["plaud", "list", "--backend", "usb", "--mount", "/mnt/plaud", "--json"]) == 7
    args = seen["args"]
    assert isinstance(args, cli.PlaudListArgs)
    assert args.backend == "usb"
    assert args.mount == "/mnt/plaud"
    assert args.as_json is True


def test_plaud_defaults_to_ble(monkeypatch: pytest.MonkeyPatch) -> None:
    seen: dict = {}

    def fake_run_plaud_list(args, print_fn=print) -> int:
        seen["args"] = args
        return 0

    monkeypatch.setattr(cli, "run_plaud_list", fake_run_plaud_list)
    assert cli.main(["plaud", "list"]) == 0
    assert seen["args"].backend == "ble"
    assert seen["args"].mount is None
    assert seen["args"].as_json is False


def test_plaud_download_wires_arguments(monkeypatch: pytest.MonkeyPatch) -> None:
    seen: dict = {}

    def fake_run_plaud_download(args, print_fn=print, input_fn=None) -> int:
        seen["args"] = args
        seen["input_fn"] = input_fn
        return 3

    monkeypatch.setattr(cli, "run_plaud_download", fake_run_plaud_download)
    monkeypatch.setattr(cli.sys.stdin, "isatty", lambda: False)
    code = cli.main(
        [
            "plaud",
            "download",
            "--backend",
            "usb",
            "--mount",
            "/mnt/plaud",
            "--dir",
            "/tmp/recs",
            "--yes",
        ]
    )
    assert code == 3
    args = seen["args"]
    assert isinstance(args, cli.PlaudDownloadArgs)
    assert args.backend == "usb"
    assert args.mount == "/mnt/plaud"
    assert args.dir == "/tmp/recs"
    assert args.yes is True
    # non-tty stdin never prompts
    assert seen["input_fn"] is None


def test_plaud_download_defaults(monkeypatch: pytest.MonkeyPatch) -> None:
    seen: dict = {}

    def fake_run_plaud_download(args, print_fn=print, input_fn=None) -> int:
        seen["args"] = args
        seen["input_fn"] = input_fn
        return 0

    monkeypatch.setattr(cli, "run_plaud_download", fake_run_plaud_download)
    monkeypatch.setattr(cli.sys.stdin, "isatty", lambda: True)
    assert cli.main(["plaud", "download"]) == 0
    args = seen["args"]
    assert args.backend == "ble"
    assert args.mount is None
    assert args.dir is None
    assert args.yes is False
    # a tty stdin gets interactive input
    assert seen["input_fn"] is input


def test_plaud_without_subcommand_prints_help(capsys: pytest.CaptureFixture[str]) -> None:
    with pytest.raises(SystemExit) as excinfo:
        cli.main(["plaud"])
    assert excinfo.value.code == 0
    out = capsys.readouterr().out
    assert "list" in out
    assert "download" in out
