"""Tests for the provisioner (check / download / build from source)."""

from __future__ import annotations

import hashlib
import io
import json
import os
import tarfile
import urllib.error
import zipfile
from collections.abc import Callable, Sequence
from pathlib import Path

import pytest

from transcribe.doctor.provisioner import (
    Provisioner,
    ProvisionError,
    _default_download,
    _default_fetch_json,
    _human_size,
    extract_archive,
    find_binary,
)
from transcribe.doctor.tools import LLAMA, WHISPER, tool_by_name

# -- small helpers -----------------------------------------------------------


def make_zip(path: Path, entries: dict[str, bytes]) -> None:
    with zipfile.ZipFile(path, "w") as zf:
        for name, data in entries.items():
            zf.writestr(name, data)


def make_targz(path: Path, entries: dict[str, bytes]) -> None:
    with tarfile.open(path, "w:gz") as tf:
        for name, data in entries.items():
            info = tarfile.TarInfo(name)
            info.size = len(data)
            tf.addfile(info, io.BytesIO(data))


def fake_release(tag: str = "b5907", assets: list[tuple[str, int]] | None = None) -> dict:
    if assets is None:
        assets = [("whisper-bin-win-cuda-12.4.0-x64.zip", 48 * 1024 * 1024)]
    return {
        "tag_name": tag,
        "assets": [
            {"name": name, "size": size, "browser_download_url": f"https://github.com/dl/{name}"}
            for name, size in assets
        ],
    }


def cuda_asset(name: str = "whisper-bin-win-cuda-12.4.0-x64.zip") -> tuple[str, int]:
    return (name, 10)


@pytest.fixture
def prov(tmp_path) -> Provisioner:
    return Provisioner(
        base_dir=tmp_path / "base",
        build_area=tmp_path / "buildarea",
        milestone=lambda text: None,
    )


# -- extraction / binary lookup ----------------------------------------------


def test_extract_zip(tmp_path) -> None:
    archive = tmp_path / "x.zip"
    make_zip(archive, {"main.exe": b"MZ", "bin/llama-cli.exe": b"MZ"})
    extract_archive(archive, tmp_path / "out")
    assert (tmp_path / "out" / "main.exe").read_bytes() == b"MZ"


def test_extract_targz(tmp_path) -> None:
    archive = tmp_path / "x.tar.gz"
    make_targz(archive, {"main": b"ELF"})
    extract_archive(archive, tmp_path / "out")
    assert (tmp_path / "out" / "main").read_bytes() == b"ELF"


def test_extract_skips_traversal_entries(tmp_path) -> None:
    archive = tmp_path / "x.zip"
    make_zip(archive, {"ok.txt": b"ok", "../evil.txt": b"evil"})
    extract_archive(archive, tmp_path / "out")
    assert (tmp_path / "out" / "ok.txt").is_file()
    assert not (tmp_path / "evil.txt").exists()


def test_extract_unsupported(tmp_path) -> None:
    archive = tmp_path / "x.rar"
    archive.write_bytes(b"")
    with pytest.raises(ProvisionError, match="unsupported archive"):
        extract_archive(archive, tmp_path / "out")


def test_extract_targz_skips_traversal_entries(tmp_path) -> None:
    archive = tmp_path / "x.tar.gz"
    make_targz(archive, {"ok.txt": b"ok", "../evil.txt": b"evil"})
    extract_archive(archive, tmp_path / "out")
    assert (tmp_path / "out" / "ok.txt").is_file()
    assert not (tmp_path / "evil.txt").exists()


def test_find_binary(tmp_path: Path) -> None:
    (tmp_path / "main.exe").write_bytes(b"MZ")
    assert find_binary(tmp_path, ("whisper-cli", "main")) == tmp_path / "main.exe"
    # posix executable
    sub = tmp_path / "sub"
    sub.mkdir()
    binary = sub / "whisper-cli"
    binary.write_bytes(b"ELF")
    binary.chmod(binary.stat().st_mode | 0o111)
    assert find_binary(tmp_path, ("whisper-cli",)) == binary
    assert find_binary(tmp_path, ("missing",)) is None


def test_human_size() -> None:
    assert _human_size(5) == "5 B"
    assert _human_size(2048) == "2.0 KB"
    assert _human_size(5 * 1024 * 1024) == "5.0 MB"
    assert _human_size(3 * 1024**3) == "3.0 GB"


# -- checks -------------------------------------------------------------------


def test_check_not_installed(prov: Provisioner) -> None:
    status = prov.check(WHISPER)
    assert status.ok is False
    assert status.detail == "not installed"
    assert status.describe().startswith("[FAIL]")


def test_check_ok_roundtrip(prov: Provisioner) -> None:
    tool_dir = prov.tool_dir(WHISPER)
    tool_dir.mkdir(parents=True)
    (tool_dir / "main.exe").write_bytes(b"MZ")
    (tool_dir / "manifest.json").write_text(json.dumps({"version": "b5907"}), encoding="utf-8")
    status = prov.check(WHISPER)
    assert status.ok is True
    assert status.version == "b5907"
    assert status.path == "tools/whisper/main.exe"


def test_check_unreadable_manifest(prov: Provisioner) -> None:
    tool_dir = prov.tool_dir(WHISPER)
    tool_dir.mkdir(parents=True)
    (tool_dir / "manifest.json").write_text("{bad", encoding="utf-8")
    assert prov.check(WHISPER).detail == "manifest unreadable"


def test_check_binary_missing(prov: Provisioner) -> None:
    tool_dir = prov.tool_dir(WHISPER)
    tool_dir.mkdir(parents=True)
    (tool_dir / "manifest.json").write_text(json.dumps({"version": "v1"}), encoding="utf-8")
    status = prov.check(WHISPER)
    assert status.ok is False
    assert status.detail == "binary missing"


def test_check_all_and_environment_ready(prov: Provisioner) -> None:
    names = [
        s.spec.name for s in prov.check_all(tuple(tool_by_name(n) for n in ("whisper", "llama")))
    ]
    assert names == ["whisper", "llama"]
    assert prov.environment_ready() is False


# -- releases -----------------------------------------------------------------


def test_find_release_and_asset_skips_empty_releases(prov: Provisioner) -> None:
    # version tags carry no assets; the b<build> release does
    prov.fetch_json = lambda url: [fake_release("v1.9.5", []), fake_release("b5907")]
    release, asset = prov.find_release_and_asset(WHISPER, "cuda", "windows", "x86_64")
    assert release["tag_name"] == "b5907"
    assert asset == "whisper-bin-win-cuda-12.4.0-x64.zip"


def test_find_release_and_asset_no_match(prov: Provisioner) -> None:
    prov.fetch_json = lambda url: [fake_release("v1.9.5", []), fake_release("b5907")]
    # no windows x64 CPU asset in this fake release
    release, asset = prov.find_release_and_asset(WHISPER, "cpu", "windows", "x86_64")
    assert release["tag_name"] == "v1.9.5"  # newest release, used as source tag
    assert asset is None


def test_find_release_and_asset_skips_drafts(prov: Provisioner) -> None:
    draft = fake_release("b99999")
    draft["draft"] = True
    prov.fetch_json = lambda url: [draft, fake_release("b5907")]
    release, asset = prov.find_release_and_asset(WHISPER, "cuda", "windows", "x86_64")
    assert release["tag_name"] == "b5907"
    assert asset is not None


def test_releases_fetch_error(prov: Provisioner) -> None:
    def broken(url: str) -> dict:
        raise urllib.error.URLError("offline")

    prov.fetch_json = broken
    with pytest.raises(ProvisionError, match="could not fetch"):
        prov.find_release_and_asset(WHISPER, "cuda", "windows", "x86_64")


def test_releases_bad_payload(prov: Provisioner) -> None:
    prov.fetch_json = lambda url: {"assets": []}
    with pytest.raises(ProvisionError, match="unexpected releases payload"):
        prov.find_release_and_asset(WHISPER, "cuda", "windows", "x86_64")


def test_releases_empty(prov: Provisioner) -> None:
    prov.fetch_json = lambda url: []
    with pytest.raises(ProvisionError, match="no usable releases"):
        prov.find_release_and_asset(WHISPER, "cuda", "windows", "x86_64")


def test_asset_url(prov: Provisioner) -> None:
    release = fake_release()
    url = prov.asset_url(release, "whisper-bin-win-cuda-12.4.0-x64.zip")
    assert url.endswith(".zip")
    with pytest.raises(ProvisionError, match="not in release"):
        prov.asset_url(release, "missing.zip")


# -- ensure: download flow ------------------------------------------------------


def test_ensure_downloads_prebuilt(prov: Provisioner, tmp_path) -> None:
    release = fake_release("b5907", [cuda_asset()])
    prov.fetch_json = lambda url: [release]
    downloaded: list[str] = []

    def fake_download(url: str, dest: Path, progress: Callable[[int], None] | None) -> str:
        downloaded.append(url)
        make_zip(dest, {"main.exe": b"MZ"})
        return hashlib.sha256(b"payload").hexdigest()

    prov.download_file = fake_download
    status = prov.ensure(WHISPER, "cuda", "windows", "x86_64")
    assert status.ok is True
    assert status.version == "b5907"
    assert downloaded == ["https://github.com/dl/whisper-bin-win-cuda-12.4.0-x64.zip"]
    # archive from the build area is cleaned up
    assert not (prov.build_area / "whisper-bin-win-cuda-12.4.0-x64.zip").exists()
    # manifest written, state can be recorded
    manifest = json.loads((prov.tool_dir(WHISPER) / "manifest.json").read_text(encoding="utf-8"))
    assert manifest["source"] == "release:whisper-bin-win-cuda-12.4.0-x64.zip"
    assert manifest["backend"] == "cuda"
    state = prov.record_environment("cuda", [status])
    assert state["tools"]["whisper"]["version"] == "b5907"
    assert prov.environment_ready() is True


def test_ensure_missing_binary_in_archive(prov: Provisioner) -> None:
    release = fake_release("b5907", [cuda_asset()])
    prov.fetch_json = lambda url: [release]

    def fake_download(url: str, dest: Path, progress: Callable[[int], None] | None) -> str:
        make_zip(dest, {"README.md": b"no binary here"})
        return "0" * 64

    prov.download_file = fake_download
    status = prov.ensure(WHISPER, "cuda", "windows", "x86_64")
    assert status.ok is False
    assert "not found in" in status.detail


def test_state_path(prov: Provisioner, tmp_path) -> None:
    assert prov.state_path == tmp_path / "base" / "environment.json"


def test_plan_download_without_size_entry(prov: Provisioner) -> None:
    # asset found by name but missing from the release payload -> unknown size
    prov.find_release_and_asset = lambda spec, backend, os_name, arch: (
        {"tag_name": "b1", "assets": [{"name": "other.zip", "size": 5}]},
        "missing-entry.zip",
    )
    assert prov.plan(WHISPER, "cpu", "windows", "x86_64") == ("download", "?")


def test_ensure_replaces_existing_tool_dir_and_survives_stuck_archive(
    prov: Provisioner, monkeypatch: pytest.MonkeyPatch
) -> None:
    # a stale tool dir is removed before extraction
    tool_dir = prov.tool_dir(WHISPER)
    tool_dir.mkdir(parents=True)
    stale = tool_dir / "stale.dll"
    stale.write_bytes(b"stale")

    # the downloaded archive cannot be unlinked -> install still succeeds
    def stuck_unlink(self, *args, **kwargs):
        raise OSError("locked")

    monkeypatch.setattr(Path, "unlink", stuck_unlink)
    release = fake_release("b5907", [cuda_asset()])
    prov.fetch_json = lambda url: [release]

    def fake_download(url: str, dest: Path, progress: Callable[[int], None] | None) -> str:
        make_zip(dest, {"main.exe": b"MZ"})
        return "1" * 64

    prov.download_file = fake_download
    status = prov.ensure(WHISPER, "cuda", "windows", "x86_64")
    assert status.ok is True, status.detail
    assert not stale.exists()


def test_ensure_source_reuses_existing_checkout_dirs(prov: Provisioner) -> None:
    # stale source checkout + stale tool dir are both replaced
    src = prov.build_area / WHISPER.build_dir
    src.mkdir(parents=True)
    (src / "junk.txt").write_text("junk", encoding="utf-8")
    tool_dir = prov.tool_dir(WHISPER)
    tool_dir.mkdir(parents=True)
    (tool_dir / "stale.dll").write_bytes(b"stale")

    prov.fetch_json = lambda url: [fake_release("v1.9.5", [])]

    def runner(cmd: Sequence[str]) -> tuple[int, str]:
        if cmd[0] == "git" and "clone" in cmd:
            Path(cmd[-1]).mkdir(parents=True, exist_ok=True)
            return 0, ""
        if cmd[0] == "cmake" and "-S" in cmd:
            Path(cmd[cmd.index("-B") + 1] + "/bin").mkdir(parents=True, exist_ok=True)
            return 0, ""
        if cmd[0] == "cmake" and "--build" in cmd:
            build = Path(cmd[cmd.index("--build") + 1])
            (build / "bin" / "main.exe").write_bytes(b"MZ")
            return 0, ""
        return 0, ""

    prov.runner = runner
    status = prov.ensure(WHISPER, "cpu", "windows", "x86_64")
    assert status.ok is True, status.detail
    assert not (tool_dir / "stale.dll").exists()


def test_ensure_already_installed_short_circuits(prov: Provisioner) -> None:
    tool_dir = prov.tool_dir(WHISPER)
    tool_dir.mkdir(parents=True)
    (tool_dir / "main.exe").write_bytes(b"MZ")
    (tool_dir / "manifest.json").write_text(json.dumps({"version": "v0"}), encoding="utf-8")
    status = prov.ensure(WHISPER, "cpu", "windows", "x86_64")
    assert status.ok is True
    assert status.version == "v0"  # untouched, no download attempted


def test_ensure_dry_run_plans_download(prov: Provisioner) -> None:
    prov.fetch_json = lambda url: [
        fake_release("b5907", [("whisper-bin-win-cuda-12.4.0-x64.zip", 48_000_000)])
    ]
    status = prov.ensure(WHISPER, "cuda", "windows", "x86_64", dry_run=True)
    assert status.ok is False
    assert status.plan == ("download", "45.8 MB")
    assert not prov.tool_dir(WHISPER).exists()


def test_ensure_dry_run_plans_build(prov: Provisioner) -> None:
    # only an arm64 asset is available, but the machine is x86_64 -> source build
    prov.fetch_json = lambda url: [
        fake_release("v1.9.5", []),
        fake_release("b5907", [("whisper-bin-win-cuda-13.5-arm64.zip", 10)]),
    ]
    status = prov.ensure(WHISPER, "cuda", "windows", "x86_64", dry_run=True)
    assert status.plan == ("build from source", "requires git + cmake + a C compiler")


# -- ensure: build-from-source flow ---------------------------------------------


def test_ensure_builds_from_source(prov: Provisioner) -> None:
    prov.fetch_json = lambda url: [
        fake_release("v1.9.5", []),
        fake_release("b5907", [("whisper-bin-win-cuda-13.5-arm64.zip", 10)]),
    ]
    calls: list[Sequence[str]] = []

    def runner(cmd: Sequence[str]) -> tuple[int, str]:
        calls.append(cmd)
        if cmd[0] == "git" and "clone" in cmd:
            Path(cmd[-1]).mkdir(parents=True, exist_ok=True)
            return 0, ""
        if cmd[0] == "cmake" and "-S" in cmd:
            Path(cmd[cmd.index("-B") + 1] + "/bin").mkdir(parents=True, exist_ok=True)
            return 0, ""
        if cmd[0] == "cmake" and "--build" in cmd:
            build = Path(cmd[cmd.index("--build") + 1])
            (build / "bin" / "main.exe").write_bytes(b"MZ")
            (build / "bin" / "ggml-base.dll").write_bytes(b"DLL")
            return 0, ""
        return 0, ""

    prov.runner = runner

    # no x64 asset available -> falls back to the source build
    status = prov.ensure(WHISPER, "cuda", "windows", "x86_64")
    assert status.ok is True, status.detail
    # the newest release's tag is used for the clone, even when only older
    # releases ship prebuilt binaries
    assert status.version == "src-v1.9.5"
    # the whole bin/ dir (binary + DLLs) is in the tools dir
    tool_dir = prov.tool_dir(WHISPER)
    assert (tool_dir / "main.exe").is_file()
    assert (tool_dir / "ggml-base.dll").is_file()
    manifest = json.loads((tool_dir / "manifest.json").read_text(encoding="utf-8"))
    assert manifest["source"] == "build:cuda"
    # cuda flag passed to cmake
    assert any("-DGGML_CUDA=ON" in cmd for cmd in calls if cmd[0] == "cmake")


def test_ensure_source_backend_flags(prov: Provisioner) -> None:
    releases = [
        fake_release("b5907", [("whisper-bin-win-cuda-13.5-arm64.zip", 10)]),
        fake_release("b12651", [("llama-b12651-bin-win-cuda-13.5-arm64.zip", 10)]),
    ]
    prov.fetch_json = lambda url: releases
    seen: dict[str, list] = {}

    def runner(cmd):
        if cmd[0] == "git":
            Path(cmd[-1]).mkdir(parents=True, exist_ok=True)
        if cmd[0] == "cmake" and "-S" in cmd:
            seen["flags"] = list(cmd)
            Path(cmd[cmd.index("-B") + 1] + "/bin").mkdir(parents=True, exist_ok=True)
        if cmd[0] == "cmake" and "--build" in cmd:
            Path(cmd[cmd.index("--build") + 1] + "/bin").mkdir(parents=True, exist_ok=True)
            (Path(cmd[cmd.index("--build") + 1]) / "bin" / "main.exe").write_bytes(b"MZ")
        return 0, ""

    prov.runner = runner
    # vulkan: no vulkan asset in the fake releases -> source build
    assert prov.ensure(WHISPER, "vulkan", "windows", "x86_64").ok is True
    assert "-DGGML_VULKAN=ON" in seen["flags"]
    # cpu: the only asset is a cuda/arm64 one -> source build, no cuda flag
    assert prov.ensure(LLAMA, "cpu", "windows", "x86_64").ok is True
    assert "-DGGML_CUDA=ON" not in seen["flags"]


@pytest.mark.parametrize("fail_at", ["git/clone", "cmake/configure", "cmake/build"])
def test_ensure_source_failure(prov: Provisioner, fail_at: str) -> None:
    prov.fetch_json = lambda url: [fake_release("v1.9.5", [])]

    def runner(cmd):
        if cmd[0] == "git" and "clone" in cmd:
            Path(cmd[-1]).mkdir(parents=True, exist_ok=True)
            if fail_at == "git/clone":
                return 1, "clone failed"
            return 0, ""
        if cmd[0] == "cmake" and "-S" in cmd:
            if fail_at == "cmake/configure":
                return 1, "configure exploded"
            Path(cmd[cmd.index("-B") + 1] + "/bin").mkdir(parents=True, exist_ok=True)
            return 0, ""
        if cmd[0] == "cmake" and "--build" in cmd:
            if fail_at == "cmake/build":
                return 1, "build exploded"
            Path(cmd[cmd.index("--build") + 1] + "/bin").mkdir(parents=True, exist_ok=True)
            (Path(cmd[cmd.index("--build") + 1]) / "bin" / "main.exe").write_bytes(b"MZ")
            return 0, ""
        return 0, ""

    prov.runner = runner
    status = prov.ensure(WHISPER, "cpu", "windows", "x86_64")
    assert status.ok is False
    assert "failed" in status.detail


def test_ensure_source_missing_toolchain(
    prov: Provisioner, monkeypatch: pytest.MonkeyPatch
) -> None:
    prov.fetch_json = lambda url: [fake_release("v1.9.5", [])]
    monkeypatch.setattr("shutil.which", lambda name: None)
    status = prov.ensure(WHISPER, "cpu", "windows", "x86_64")
    assert status.ok is False
    assert "git and cmake" in status.detail


def test_ensure_source_binary_not_found(prov: Provisioner) -> None:
    prov.fetch_json = lambda url: [fake_release("v1.9.5", [])]

    def runner(cmd):
        if cmd[0] == "git":
            Path(cmd[-1]).mkdir(parents=True, exist_ok=True)
        if cmd[0] == "cmake" and "-S" in cmd:
            Path(cmd[cmd.index("-B") + 1]).mkdir(parents=True, exist_ok=True)
        # build succeeds but produces no binary
        return 0, ""

    prov.runner = runner
    status = prov.ensure(WHISPER, "cpu", "windows", "x86_64")
    assert status.ok is False
    assert "not found in build output" in status.detail


def test_default_build_area(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("TEMP", str(tmp_path))
    assert str(Provisioner(base_dir=tmp_path).build_area).endswith(os.path.join("transcribe"))


# -- network defaults (urlopen monkeypatched) -----------------------------------


class _FakeResponse:
    def __init__(self, data: bytes) -> None:
        self._buf = io.BytesIO(data)

    def read(self, n: int = -1) -> bytes:
        return self._buf.read(n)

    def __enter__(self) -> _FakeResponse:
        return self

    def __exit__(self, *args) -> bool:
        return False


def test_default_download(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    payload = b"binary-payload"
    from transcribe.doctor import provisioner as prov_mod

    monkeypatch.setattr(prov_mod.urllib.request, "urlopen", lambda *a, **k: _FakeResponse(payload))
    dest = tmp_path / "out.zip"
    progress_calls: list[int] = []
    digest = _default_download("https://x", dest, progress_calls.append)
    assert digest == hashlib.sha256(payload).hexdigest()
    assert dest.read_bytes() == payload
    assert progress_calls[-1] == len(payload)


def test_default_download_no_progress(tmp_path, monkeypatch: pytest.MonkeyPatch) -> None:
    from transcribe.doctor import provisioner as prov_mod

    monkeypatch.setattr(prov_mod.urllib.request, "urlopen", lambda *a, **k: _FakeResponse(b"x"))
    digest = _default_download("https://x", tmp_path / "out.zip", None)
    assert digest == hashlib.sha256(b"x").hexdigest()


def test_default_fetch_json(monkeypatch: pytest.MonkeyPatch) -> None:
    from transcribe.doctor import provisioner as prov_mod

    monkeypatch.setattr(
        prov_mod.urllib.request, "urlopen", lambda *a, **k: _FakeResponse(b'{"tag_name": "v1"}')
    )
    assert _default_fetch_json("https://x") == {"tag_name": "v1"}
