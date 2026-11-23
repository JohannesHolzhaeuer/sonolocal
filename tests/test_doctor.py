"""Tests for the doctor flow (run_doctor, directory resolution, defaults)."""

from __future__ import annotations

import os
from pathlib import Path

import pytest

from transcribe.doctor import doctor as doctor_flow
from transcribe.doctor.doctor import (
    DoctorArgs,
    DoctorError,
    default_base_dir,
    resolve_base_dir,
    run_doctor,
)
from transcribe.doctor.provisioner import ToolStatus
from transcribe.doctor.state import save_state
from transcribe.doctor.system_info import Gpu, SystemInfo


def host(ram_gb: float = 24) -> SystemInfo:
    return SystemInfo("windows", "x86_64", 8, int(ram_gb * 1024**3))


def ok_status(spec) -> ToolStatus:
    return ToolStatus(spec=spec, ok=True, path=f"tools/{spec.name}/main.exe", version="v1")


class FakeProvisioner:
    def __init__(self, ok: bool = False, ensure_ok: bool = True):
        self.ok = ok
        self.ensure_ok = ensure_ok
        self.milestones: list[str] = []
        self.plans: list = []
        self.records: list = []

    def check_all(self, specs):
        return [
            ToolStatus(
                spec=s,
                ok=self.ok,
                path=None if not self.ok else f"tools/{s.name}/main.exe",
                version="v1" if self.ok else None,
                detail="" if self.ok else "not installed",
            )
            for s in specs
        ]

    def plan(self, spec, backend, os_name, arch):
        self.plans.append(spec.name)
        return ("download", "42.0 MB")

    def ensure(self, spec, backend, os_name, arch, dry_run=False):
        return ToolStatus(
            spec=spec,
            ok=self.ensure_ok,
            path=f"tools/{spec.name}/main.exe",
            version="v1" if self.ensure_ok else None,
            detail="" if self.ensure_ok else "download failed",
        )

    def record_environment(self, backend, statuses):
        self.records.append((backend, list(statuses)))
        return {}


def run(args, prov, lines, answers=None, system=None) -> int:
    input_fn = _answers(*answers) if answers else None
    return run_doctor(
        args, print_fn=lines.append, input_fn=input_fn, system=system or host(), provisioner=prov
    )


def _answers(*values: str):
    """Build a callable input_fn that replays ``values`` (then EOFs)."""
    it = iter(values)

    def input_fn(prompt: str) -> str:
        try:
            return next(it)
        except StopIteration:
            raise EOFError from None

    return input_fn


# -- base directory resolution --------------------------------------------------


def test_default_base_dir_windows(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(doctor_flow, "_is_windows", lambda: True)
    monkeypatch.setenv("APPDATA", str(tmp_path))
    assert default_base_dir() == tmp_path / "transcribe"


def test_default_base_dir_posix(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(doctor_flow, "_is_windows", lambda: False)
    monkeypatch.setenv("XDG_DATA_HOME", str(tmp_path))
    assert default_base_dir() == tmp_path / "transcribe"
    monkeypatch.delenv("XDG_DATA_HOME")
    assert default_base_dir() == Path(os.path.expanduser("~")) / ".local" / "share" / "transcribe"


def test_resolve_base_dir_explicit(tmp_path) -> None:
    assert resolve_base_dir(DoctorArgs(dir=str(tmp_path))) == tmp_path


def test_resolve_base_dir_existing_state(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("APPDATA", str(tmp_path))
    monkeypatch.setattr(doctor_flow, "_is_windows", lambda: True)
    default = default_base_dir()
    binary = default / "tools" / "whisper" / "main.exe"
    binary.parent.mkdir(parents=True)
    binary.write_bytes(b"x")
    save_state(default, "cpu", {"whisper": {"binary": "tools/whisper/main.exe"}})
    # no prompt even with an input function available
    assert (
        resolve_base_dir(DoctorArgs(), print_fn=lambda *a: None, input_fn=lambda p: "2") == default
    )


def test_resolve_base_dir_non_interactive_default(
    tmp_path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setenv("APPDATA", str(tmp_path))
    monkeypatch.setattr(doctor_flow, "_is_windows", lambda: True)
    assert resolve_base_dir(DoctorArgs(), print_fn=lambda *a: None) == default_base_dir()
    # check-only never prompts either
    args = DoctorArgs(check_only=True)
    assert (
        resolve_base_dir(args, print_fn=lambda *a: None, input_fn=lambda p: "2")
        == default_base_dir()
    )


def test_resolve_base_dir_prompts(
    monkeypatch: pytest.MonkeyPatch, tmp_path, capsys: pytest.CaptureFixture[str]
) -> None:
    monkeypatch.setenv("APPDATA", str(tmp_path / "appdata"))
    monkeypatch.setattr(doctor_flow, "_is_windows", lambda: True)
    lines: list[str] = []

    assert (
        resolve_base_dir(DoctorArgs(), print_fn=lines.append, input_fn=lambda p: "2") == Path.cwd()
    )
    assert (
        resolve_base_dir(DoctorArgs(), print_fn=lines.append, input_fn=lambda p: "")
        == default_base_dir()
    )
    assert (
        resolve_base_dir(
            DoctorArgs(),
            print_fn=lines.append,
            input_fn=_answers("3", str(tmp_path / "custom")),
        )
        == tmp_path / "custom"
    )
    # invalid choice, then a valid one
    assert (
        resolve_base_dir(DoctorArgs(), print_fn=lines.append, input_fn=_answers("9", "1"))
        == default_base_dir()
    )
    # empty custom path loops back to the menu, then default
    assert (
        resolve_base_dir(DoctorArgs(), print_fn=lines.append, input_fn=_answers("3", "", "1"))
        == default_base_dir()
    )

    # EOF on the menu falls back to the default
    def eof_input(prompt: str) -> str:
        raise EOFError

    assert (
        resolve_base_dir(DoctorArgs(), print_fn=lines.append, input_fn=eof_input)
        == default_base_dir()
    )
    assert any("Where should transcribe" in line for line in lines)


def test_resolve_base_dir_custom_path_eof(monkeypatch: pytest.MonkeyPatch, tmp_path) -> None:
    monkeypatch.setenv("APPDATA", str(tmp_path))
    monkeypatch.setattr(doctor_flow, "_is_windows", lambda: True)
    lines: list[str] = []
    # "3" (custom) is chosen, but the path prompt hits EOF -> default
    assert (
        resolve_base_dir(DoctorArgs(), print_fn=lines.append, input_fn=_answers("3"))
        == default_base_dir()
    )


def test_is_windows() -> None:
    assert doctor_flow._is_windows() is (os.name == "nt")


# -- run_doctor flows -------------------------------------------------------------


def test_all_ready(tmp_path) -> None:
    prov = FakeProvisioner(ok=True)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path), check_only=False), prov, lines)
    assert rc == 0
    text = "\n".join(lines)
    assert "Environment ready - nothing to do." in text
    assert "Recommended models for this machine:" in text
    assert "whisper: medium" in text  # 24 GiB tier
    assert "llama:   Llama 3.1 8B" in text
    assert "tiny" in text and "Llama 3.1 70B" in text  # full catalog shown
    assert prov.records == []  # nothing re-recorded


def test_check_only_reports_missing(tmp_path) -> None:
    prov = FakeProvisioner(ok=False)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path), check_only=True), prov, lines)
    assert rc == 1
    text = "\n".join(lines)
    assert "2 tool(s) missing" in text
    assert "re-run without --check" in text


def test_dry_run_plans(tmp_path) -> None:
    prov = FakeProvisioner(ok=False)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path), dry_run=True), prov, lines)
    assert rc == 0
    text = "\n".join(lines)
    assert "Plan (dry run, nothing downloaded or built):" in text
    assert "whisper: download (42.0 MB)" in text
    assert "llama: download (42.0 MB)" in text
    assert prov.plans == ["whisper", "llama"]


def test_confirm_and_install(tmp_path) -> None:
    prov = FakeProvisioner(ok=False, ensure_ok=True)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path)), prov, lines, answers=["yes"])
    assert rc == 0
    assert "Environment ready at" in "\n".join(lines)
    assert len(prov.records) == 1
    backend, statuses = prov.records[0]
    assert backend == "cpu"
    assert {s.spec.name for s in statuses} == {"whisper", "llama"}


def test_confirm_abort(tmp_path) -> None:
    prov = FakeProvisioner(ok=False)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path)), prov, lines, answers=["n"])
    assert rc == 1
    assert "Aborted." in "\n".join(lines)
    assert prov.records == []


def test_confirm_eof_aborts(tmp_path) -> None:
    prov = FakeProvisioner(ok=False)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path)), prov, lines)  # input_fn=None
    assert rc == 1
    assert "Use --yes" in "\n".join(lines)


def test_confirm_eof_input_aborts(tmp_path) -> None:
    prov = FakeProvisioner(ok=False)
    lines: list[str] = []

    def eof_input(prompt: str) -> str:
        raise EOFError

    rc = run_doctor(
        DoctorArgs(dir=str(tmp_path)),
        print_fn=lines.append,
        input_fn=eof_input,
        system=host(),
        provisioner=prov,
    )
    assert rc == 1
    assert "Aborted (no confirmation)." in "\n".join(lines)
    assert prov.records == []


def test_assume_yes_skips_prompt(tmp_path) -> None:
    prov = FakeProvisioner(ok=False, ensure_ok=True)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path), assume_yes=True), prov, lines)
    assert rc == 0
    assert prov.records != []


def test_install_failure_reports(tmp_path) -> None:
    prov = FakeProvisioner(ok=False, ensure_ok=False)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path), assume_yes=True), prov, lines)
    assert rc == 1
    assert "could not be set up" in "\n".join(lines)
    assert prov.records == []


def test_partial_install_records_only_ok(tmp_path) -> None:
    class Partial(FakeProvisioner):
        def ensure(self, spec, backend, os_name, arch, dry_run=False):
            ok = spec.name == "whisper"
            return ToolStatus(
                spec=spec,
                ok=ok,
                path=f"tools/{spec.name}/main.exe" if ok else None,
                version="v1" if ok else None,
                detail="" if ok else "no asset",
            )

    prov = Partial(ok=False)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path), assume_yes=True), prov, lines)
    assert rc == 1
    assert prov.records == []  # nothing recorded when not everything is ok


def test_invalid_backend_raises(tmp_path) -> None:
    with pytest.raises(DoctorError, match="unknown backend"):
        run(DoctorArgs(dir=str(tmp_path), backend="metal"), FakeProvisioner(ok=True), [])


def test_backend_override_cuda(tmp_path) -> None:
    prov = FakeProvisioner(ok=True)
    lines: list[str] = []
    rc = run(DoctorArgs(dir=str(tmp_path), backend="cuda"), prov, lines)
    assert rc == 0
    assert "Backend:   cuda" in "\n".join(lines)


def test_system_description_shown(tmp_path) -> None:
    prov = FakeProvisioner(ok=True)
    lines: list[str] = []
    custom = SystemInfo(
        "linux", "x86_64", 16, 32 * 1024**3, gpus=(Gpu("A100", 40 * 1024**3, "550"),)
    )
    rc = run(DoctorArgs(dir=str(tmp_path)), prov, lines, system=custom)
    assert rc == 0
    text = "\n".join(lines)
    assert "32.0 GiB" in text
    assert "A100" in text
    assert "Backend:   cuda" in text  # nvidia detected
    assert "whisper: large-v3" in text  # 32 GiB tier
