"""Tests for backend selection."""

from __future__ import annotations

import pytest

from transcribe.doctor.backends import BACKENDS, BackendError, pick_backend
from transcribe.doctor.system_info import Gpu, SystemInfo


def host(**kwargs) -> SystemInfo:
    base = dict(os_name="windows", arch="x86_64", cpu_count=8, total_ram_bytes=16 * 1024**3)
    base.update(kwargs)
    return SystemInfo(**base)


def test_pick_backend_auto_tiers() -> None:
    assert pick_backend(host()) == "cpu"
    assert pick_backend(host(vulkan_available=True)) == "vulkan"
    assert pick_backend(host(gpus=(Gpu("RTX 3060", 12 * 1024**3),))) == "cuda"
    # a GPU wins over Vulkan
    assert pick_backend(host(vulkan_available=True, gpus=(Gpu("RTX 3060"),))) == "cuda"


def test_pick_backend_override() -> None:
    plain = host()
    for backend in BACKENDS:
        assert pick_backend(plain, backend) == backend


def test_pick_backend_override_invalid() -> None:
    with pytest.raises(BackendError, match="unknown backend"):
        pick_backend(host(), "metal")
