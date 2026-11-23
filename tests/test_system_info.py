"""Tests for host system detection."""

from __future__ import annotations

import pytest

from transcribe.doctor import system_info
from transcribe.doctor.system_info import (
    Gpu,
    SystemInfo,
    detect_gpus,
    detect_system,
    detect_vulkan,
    normalize_arch,
    parse_meminfo,
    parse_nvidia_smi,
    total_ram_bytes,
)


def test_normalize_arch_aliases() -> None:
    assert normalize_arch("AMD64") == "x86_64"
    assert normalize_arch("x64") == "x86_64"
    assert normalize_arch("i686") == "x86_64"
    assert normalize_arch("arm64") == "aarch64"
    assert normalize_arch("riscv64") == "riscv64"


def test_parse_nvidia_smi_multi() -> None:
    out = (
        "NVIDIA GeForce RTX 3060, 12288, 555.85\n"
        "NVIDIA A100-SXM4-40GB, 40960, 550.54\n"
        "garbage line\n"
        ", , \n"
    )
    gpus = parse_nvidia_smi(out)
    assert gpus == (
        Gpu(name="NVIDIA GeForce RTX 3060", vram_bytes=12288 * 1024**2, driver_version="555.85"),
        Gpu(name="NVIDIA A100-SXM4-40GB", vram_bytes=40960 * 1024**2, driver_version="550.54"),
    )


def test_parse_nvidia_smi_missing_vram_and_driver() -> None:
    gpus = parse_nvidia_smi("Some GPU, unknown, \n")
    assert gpus == (Gpu(name="Some GPU", vram_bytes=None, driver_version=None),)


def test_parse_nvidia_smi_empty() -> None:
    assert parse_nvidia_smi("") == ()


def test_detect_gpus_no_driver() -> None:
    assert detect_gpus(lambda cmd: (1, "")) == ()


def test_detect_gpus_ok() -> None:
    def runner(cmd):
        return (0, "NVIDIA T4, 15360, 550.0")

    (gpu,) = detect_gpus(runner)
    assert gpu.name == "NVIDIA T4"
    assert gpu.vram_bytes == 15360 * 1024**2


def test_detect_vulkan() -> None:
    assert detect_vulkan(lambda cmd: (0, "deviceName: llvmpipe")) is True
    assert detect_vulkan(lambda cmd: (1, "")) is False
    assert detect_vulkan(lambda cmd: (0, "nothing useful")) is False


def test_system_info_properties() -> None:
    host = SystemInfo("windows", "x86_64", 8, 16 * 1024**3, gpus=(Gpu("X", 8 * 1024**3, "1.0"),))
    assert host.ram_gb == pytest.approx(16.0)
    assert host.has_gpu is True
    assert SystemInfo("linux", "x86_64", 4, 8 * 1024**3).has_gpu is False


def test_system_info_describe() -> None:
    host = SystemInfo(
        "windows",
        "x86_64",
        8,
        32 * 1024**3,
        gpus=(Gpu("RTX 4090", 24 * 1024**3, "560.0"),),
        vulkan_available=True,
    )
    text = host.describe()
    assert "32.0 GiB" in text
    assert "RTX 4090" in text
    assert "24.0 GiB VRAM" in text
    assert "Vulkan:      available" in text
    text = SystemInfo("linux", "x86_64", 4, 8 * 1024**3).describe()
    assert "Vulkan:      not detected" in text


def test_detect_system_with_overrides() -> None:
    def runner(cmd):
        if cmd[0] == "nvidia-smi":
            return (0, "RTX 3060, 12288, 555.85")
        if cmd[0] == "vulkaninfo":
            return (0, "deviceName: RADV")
        raise AssertionError(cmd)

    host = detect_system(
        runner=runner,
        ram_bytes=32 * 1024**3,
        os_name="linux",
        arch="AMD64",
        cpu_count=16,
    )
    assert host.os_name == "linux"
    assert host.arch == "x86_64"
    assert host.cpu_count == 16
    assert host.total_ram_bytes == 32 * 1024**3
    assert host.has_gpu
    assert host.vulkan_available


def test_parse_meminfo() -> None:
    text = "MemTotal:       32768000 kB\nMemFree:      1000 kB\n"
    assert parse_meminfo(text) == 32768000 * 1024
    assert parse_meminfo("MemFree: 5 kB\n") == 0
    assert parse_meminfo("MemTotal: notanumber kB\n") == 0


def test_linux_total_ram(monkeypatch: pytest.MonkeyPatch) -> None:
    import builtins
    import io

    real_open = builtins.open

    def fake_open(path, *args, **kwargs):
        if str(path) == "/proc/meminfo":
            return io.StringIO("MemTotal:      8388608 kB\n")
        return real_open(path, *args, **kwargs)

    monkeypatch.setattr(builtins, "open", fake_open)
    assert system_info._linux_total_ram() == 8388608 * 1024


def test_total_ram_bytes_dispatch(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(system_info.platform, "system", lambda: "linux")
    monkeypatch.setattr(system_info, "_linux_total_ram", lambda: 16777216 * 1024)
    assert total_ram_bytes() == 16777216 * 1024

    monkeypatch.setattr(system_info.platform, "system", lambda: "windows")
    monkeypatch.setattr(system_info, "_windows_total_ram", lambda: 12345)
    assert total_ram_bytes() == 12345

    class _Proc:
        returncode = 0
        stdout = " 17179869184 "

    monkeypatch.setattr(system_info.platform, "system", lambda: "darwin")
    monkeypatch.setattr(system_info.subprocess, "run", lambda *a, **k: _Proc())
    assert total_ram_bytes() == 17179869184

    class _ProcFail:
        returncode = 1
        stdout = ""

    monkeypatch.setattr(system_info.subprocess, "run", lambda *a, **k: _ProcFail())
    assert total_ram_bytes() == 0

    monkeypatch.setattr(system_info.platform, "system", lambda: "freebsd")
    assert total_ram_bytes() == 0


def test_total_ram_bytes_os_error(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(system_info.platform, "system", lambda: "linux")

    def broken() -> int:
        raise OSError("no /proc here")

    monkeypatch.setattr(system_info, "_linux_total_ram", broken)
    assert total_ram_bytes() == 0


def test_default_runner() -> None:
    import sys

    # success path: a real, always-available command
    rc, out = system_info._default_runner([sys.executable, "--version"])
    assert rc == 0
    assert "Python" in out
    # failure path: a command that does not exist
    rc, out = system_info._default_runner(["transcribe-definitely-not-a-real-command"])
    assert rc == 1
    assert out == ""
