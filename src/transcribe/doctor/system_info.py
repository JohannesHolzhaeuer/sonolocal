"""Host system detection.

Collects the facts the doctor needs to (a) pick a runtime backend
(CUDA / Vulkan / CPU), (b) select the right prebuilt binaries and
(c) recommend models that fit the machine: OS, architecture, CPU count,
total RAM and (best effort) the installed GPUs.

Everything runs through an injectable ``runner`` (``cmd -> (rc, stdout)``)
so the detection logic is unit-testable without any real GPU or OS.
"""

from __future__ import annotations

import os
import platform
import subprocess
from collections.abc import Callable, Sequence
from dataclasses import dataclass

#: ``cmd -> (returncode, stdout)``; failures (missing binary, timeout) yield (1, "").
Runner = Callable[[Sequence[str]], tuple[int, str]]

NVML_QUERY = "--query-gpu=name,memory.total,driver_version"
NVML_FORMAT = "--format=csv,noheader,nounits"

_ARCH_ALIASES = {
    "amd64": "x86_64",
    "x64": "x86_64",
    "i386": "x86_64",
    "i686": "x86_64",
    "arm64": "aarch64",
    "aarch64": "aarch64",
}


@dataclass(frozen=True)
class Gpu:
    """A GPU detected via ``nvidia-smi`` (the only reliable cross-OS probe)."""

    name: str
    vram_bytes: int | None = None
    driver_version: str | None = None


@dataclass(frozen=True)
class SystemInfo:
    """Facts about the host machine, collected by :func:`detect_system`."""

    os_name: str  # "windows" | "linux" | "darwin"
    arch: str  # "x86_64" | "aarch64" | raw platform.machine()
    cpu_count: int
    total_ram_bytes: int
    gpus: tuple[Gpu, ...] = ()
    vulkan_available: bool = False

    @property
    def ram_gb(self) -> float:
        return self.total_ram_bytes / (1024**3)

    @property
    def has_gpu(self) -> bool:
        return bool(self.gpus)

    def describe(self) -> str:
        lines = [
            f"OS:          {self.os_name} ({self.arch}, {self.cpu_count} CPUs)",
            f"RAM:         {self.ram_gb:.1f} GiB",
        ]
        if self.gpus:
            for gpu in self.gpus:
                vram = f", {gpu.vram_bytes / (1024**3):.1f} GiB VRAM" if gpu.vram_bytes else ""
                lines.append(
                    f"GPU:         {gpu.name}{vram} (NVIDIA, driver {gpu.driver_version or '?'})"
                )
        lines.append(f"Vulkan:      {'available' if self.vulkan_available else 'not detected'}")
        return "\n".join(lines)


def _default_runner(cmd: Sequence[str]) -> tuple[int, str]:
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=30)
    except (OSError, subprocess.SubprocessError):
        return 1, ""
    return proc.returncode, proc.stdout


def normalize_arch(machine: str) -> str:
    """Map ``platform.machine()`` values to the tags used for asset selection."""
    return _ARCH_ALIASES.get(machine.lower(), machine.lower())


def parse_nvidia_smi(stdout: str) -> tuple[Gpu, ...]:
    """Parse ``nvidia-smi --query-gpu=... --format=csv,noheader,nounits`` output."""
    gpus: list[Gpu] = []
    for line in stdout.splitlines():
        parts = [part.strip() for part in line.split(",")]
        if len(parts) < 2 or not parts[0]:
            continue
        name = parts[0]
        vram: int | None = None
        if parts[1].isdigit():
            vram = int(parts[1]) * 1024**2  # MiB -> bytes
        driver = parts[2] if len(parts) > 2 and parts[2] else None
        gpus.append(Gpu(name=name, vram_bytes=vram, driver_version=driver))
    return tuple(gpus)


def detect_gpus(runner: Runner) -> tuple[Gpu, ...]:
    """Detect NVIDIA GPUs via ``nvidia-smi``; empty tuple when not available."""
    rc, out = runner(["nvidia-smi", NVML_QUERY, NVML_FORMAT])
    if rc != 0:
        return ()
    return parse_nvidia_smi(out)


def detect_vulkan(runner: Runner) -> bool:
    """Best-effort Vulkan detection via ``vulkaninfo --summary`` (vulkan-tools)."""
    rc, out = runner(["vulkaninfo", "--summary"])
    return rc == 0 and "deviceName" in out


def detect_system(
    runner: Runner = _default_runner,
    ram_bytes: int | None = None,
    os_name: str | None = None,
    arch: str | None = None,
    cpu_count: int | None = None,
) -> SystemInfo:
    """Collect a :class:`SystemInfo` for the host.

    Individual facts can be overridden (mainly for tests); defaults come from
    the standard library / OS probes.
    """
    return SystemInfo(
        os_name=(os_name or platform.system().lower()),
        arch=normalize_arch(arch or platform.machine()),
        cpu_count=cpu_count if cpu_count is not None else (os.cpu_count() or 1),
        total_ram_bytes=ram_bytes if ram_bytes is not None else total_ram_bytes(),
        gpus=detect_gpus(runner),
        vulkan_available=detect_vulkan(runner),
    )


def parse_meminfo(text: str) -> int:
    """Total RAM in bytes from a ``/proc/meminfo``-style text (Linux)."""
    for line in text.splitlines():
        if line.startswith("MemTotal:"):
            fields = line.split()
            if len(fields) >= 2 and fields[1].isdigit():
                return int(fields[1]) * 1024  # kB -> bytes
    return 0


def _linux_total_ram() -> int:
    with open("/proc/meminfo", encoding="utf-8") as handle:
        return parse_meminfo(handle.read())


def total_ram_bytes() -> int:
    """Best-effort total system RAM; 0 when it cannot be determined."""
    system = platform.system().lower()
    try:
        if system == "linux":
            return _linux_total_ram()
        if system == "windows":
            return _windows_total_ram()
        if system == "darwin":
            proc = subprocess.run(
                ["sysctl", "-n", "hw.memsize"], capture_output=True, text=True, timeout=10
            )
            if proc.returncode == 0 and proc.stdout.strip().isdigit():
                return int(proc.stdout.strip())
    except (OSError, ValueError, subprocess.SubprocessError):
        return 0
    return 0


def _windows_total_ram() -> int:  # pragma: no cover - requires a Windows host
    import ctypes

    class _MEMORYSTATUSEX(ctypes.Structure):
        _fields_ = [
            ("dwLength", ctypes.c_ulong),
            ("dwMemoryLoad", ctypes.c_ulong),
            ("ullTotalPhys", ctypes.c_ulonglong),
            ("ullAvailPhys", ctypes.c_ulonglong),
            ("ullTotalPageFile", ctypes.c_ulonglong),
            ("ullAvailPageFile", ctypes.c_ulonglong),
            ("ullTotalVirtual", ctypes.c_ulonglong),
            ("ullAvailVirtual", ctypes.c_ulonglong),
            ("ullAvailExtendedVirtual", ctypes.c_ulonglong),
        ]

    status = _MEMORYSTATUSEX()
    status.dwLength = ctypes.sizeof(_MEMORYSTATUSEX)
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status))
    return int(status.ullTotalPhys)
