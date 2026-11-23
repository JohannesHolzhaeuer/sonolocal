"""Tests for tool specs and prebuilt asset selection.

The asset lists mirror the *real* GitHub release payloads (whisper.cpp
``b5907``-style and llama.cpp ``b12651``-style builds) so the matcher is
validated against the naming that actually ships today, not an idealized one.
"""

from __future__ import annotations

import pytest

from transcribe.doctor.tools import (
    LLAMA,
    TOOLS,
    WHISPER,
    arch_tag,
    asset_candidates,
    select_asset,
    tool_by_name,
)


def test_tool_by_name() -> None:
    assert tool_by_name("whisper") is WHISPER
    assert tool_by_name("llama") is LLAMA
    with pytest.raises(KeyError):
        tool_by_name("nope")


def test_tools_tuple() -> None:
    assert TOOLS == (WHISPER, LLAMA)


def test_releases_api_url() -> None:
    url = WHISPER.releases_api()
    assert "ggerganov/whisper.cpp" in url
    assert "releases" in url
    assert "ggerganov/llama.cpp" in LLAMA.releases_api()


def test_arch_tag() -> None:
    assert arch_tag("x86_64") == "x64"
    assert arch_tag("aarch64") == "arm64"
    assert arch_tag("riscv64") is None


def test_asset_candidates_unsupported_os_or_arch() -> None:
    assert asset_candidates("cpu", "freebsd", "x86_64") == []
    assert asset_candidates("cpu", "windows", "riscv64") == []


# Real whisper.cpp b5907 asset list (version tags carry no assets at all).
WHISPER_B5907 = [
    "whisper-b5907-xcframework.zip",
    "whisper-bin-ubuntu-arm64.tar.gz",
    "whisper-bin-ubuntu-x64.tar.gz",
    "whisper-bin-win-cpu-arm64.zip",
    "whisper-bin-win-cuda-11.8.0-x64.zip",
    "whisper-bin-win-cuda-12.4.0-x64.zip",
    "whisper-bin-win-cuda-13.5-arm64.zip",
    "whisper-bin-win-opencl-adreno-arm64.zip",
    "whisper-bin-Win32.zip",
    "whisper-bin-x64.zip",
    "whisper-blas-bin-Win32.zip",
    "whisper-blas-bin-x64.zip",
]

# Real llama.cpp b12651 asset list (subset, order as delivered by the API).
LLAMA_B12651 = [
    "cudart-llama-bin-win-cuda-12.4-x64.zip",
    "cudart-llama-bin-win-cuda-13.5-x64.zip",
    "llama-b12651-bin-android-arm64.tar.gz",
    "llama-b12651-bin-linux-arm64-snapdragon.tar.gz",
    "llama-b12651-bin-macos-arm64.tar.gz",
    "llama-b12651-bin-macos-x64.tar.gz",
    "llama-b12651-bin-ubuntu-arm64.tar.gz",
    "llama-b12651-bin-ubuntu-cuda-13.5-x64.tar.gz",
    "llama-b12651-bin-ubuntu-vulkan-x64.tar.gz",
    "llama-b12651-bin-ubuntu-x64.tar.gz",
    "llama-b12651-bin-win-cpu-arm64.zip",
    "llama-b12651-bin-win-cpu-x64.zip",
    "llama-b12651-bin-win-cuda-13.5-arm64.zip",
    "llama-b12651-bin-win-cuda-13.5-x64.zip",
    "llama-b12651-bin-win-opencl-adreno-arm64.zip",
    "llama-b12651-bin-win-vulkan-x64.zip",
    "llama-b12651-ui.tar.gz",
    "llama-b12651-xcframework.zip",
]

# Older release naming (still supported by the matcher).
WHISPER_LEGACY = [
    "whisper-bin-win-cuda-cu12.4-x64.zip",
    "whisper-bin-win-cpu-avx2-x64.zip",
    "whisper-bin-win-cpu-x64.zip",
    "whisper-bin-win-vulkan-x64.zip",
    "whisper.cpp.zip",
]
LLAMA_LEGACY = [
    "llama-b600-bin-win-cuda-x64.zip",
    "llama-b600-bin-win-vulkan-x64.zip",
    "llama-b600-bin-win-x64.zip",
]


@pytest.mark.parametrize(
    ("assets", "backend", "os_name", "arch", "expected"),
    [
        # whisper.cpp (current naming)
        (WHISPER_B5907, "cuda", "windows", "x86_64", "whisper-bin-win-cuda-11.8.0-x64.zip"),
        (WHISPER_B5907, "cuda", "windows", "aarch64", "whisper-bin-win-cuda-13.5-arm64.zip"),
        (WHISPER_B5907, "cpu", "windows", "x86_64", "whisper-bin-x64.zip"),
        (WHISPER_B5907, "cpu", "windows", "aarch64", "whisper-bin-win-cpu-arm64.zip"),
        (WHISPER_B5907, "cpu", "linux", "x86_64", "whisper-bin-ubuntu-x64.tar.gz"),
        (WHISPER_B5907, "cpu", "linux", "aarch64", "whisper-bin-ubuntu-arm64.tar.gz"),
        # no linux CUDA / no windows Vulkan build ships -> source build
        (WHISPER_B5907, "cuda", "linux", "x86_64", None),
        (WHISPER_B5907, "vulkan", "windows", "x86_64", None),
        # whisper.cpp (legacy naming)
        (WHISPER_LEGACY, "cuda", "windows", "x86_64", "whisper-bin-win-cuda-cu12.4-x64.zip"),
        (WHISPER_LEGACY, "vulkan", "windows", "x86_64", "whisper-bin-win-vulkan-x64.zip"),
        (WHISPER_LEGACY, "cpu", "windows", "x86_64", "whisper-bin-win-cpu-avx2-x64.zip"),
        (
            ["whisper-bin-win-cpu-x64.zip"],
            "cpu",
            "windows",
            "x86_64",
            "whisper-bin-win-cpu-x64.zip",
        ),
        # llama.cpp (current naming)
        (LLAMA_B12651, "cuda", "windows", "x86_64", "llama-b12651-bin-win-cuda-13.5-x64.zip"),
        (LLAMA_B12651, "cuda", "windows", "aarch64", "llama-b12651-bin-win-cuda-13.5-arm64.zip"),
        (LLAMA_B12651, "vulkan", "windows", "x86_64", "llama-b12651-bin-win-vulkan-x64.zip"),
        (LLAMA_B12651, "cpu", "windows", "x86_64", "llama-b12651-bin-win-cpu-x64.zip"),
        (LLAMA_B12651, "cuda", "linux", "x86_64", "llama-b12651-bin-ubuntu-cuda-13.5-x64.tar.gz"),
        (LLAMA_B12651, "vulkan", "linux", "x86_64", "llama-b12651-bin-ubuntu-vulkan-x64.tar.gz"),
        (LLAMA_B12651, "cpu", "linux", "x86_64", "llama-b12651-bin-ubuntu-x64.tar.gz"),
        (LLAMA_B12651, "cpu", "linux", "aarch64", "llama-b12651-bin-ubuntu-arm64.tar.gz"),
        (LLAMA_B12651, "cpu", "darwin", "x86_64", "llama-b12651-bin-macos-x64.tar.gz"),
        (LLAMA_B12651, "cpu", "darwin", "aarch64", "llama-b12651-bin-macos-arm64.tar.gz"),
        # llama.cpp (legacy naming)
        (LLAMA_LEGACY, "cuda", "windows", "x86_64", "llama-b600-bin-win-cuda-x64.zip"),
        (LLAMA_LEGACY, "vulkan", "windows", "x86_64", "llama-b600-bin-win-vulkan-x64.zip"),
        (LLAMA_LEGACY, "cpu", "windows", "x86_64", "llama-b600-bin-win-x64.zip"),
        # arch mismatch -> no match (never a prebuilt of the wrong architecture)
        (["whisper-bin-win-cuda-13.5-arm64.zip"], "cuda", "windows", "x86_64", None),
        (LLAMA_B12651, "cpu", "darwin", "riscv64", None),
        # non-archive files never match
        (["whisper-bin-x64"], "cpu", "windows", "x86_64", None),
    ],
)
def test_select_asset(assets, backend, os_name, arch, expected) -> None:
    assert select_asset(assets, backend, os_name, arch) == expected


def test_cuda_prefers_non_cudart_variant() -> None:
    # cudart-* assets bundle CUDA runtimes for other consumers; the plain
    # llama build must win.
    assets = [
        "cudart-llama-bin-win-cuda-12.4-x64.zip",
        "llama-b12651-bin-win-cuda-13.5-x64.zip",
    ]
    assert (
        select_asset(assets, "cuda", "windows", "x86_64")
        == "llama-b12651-bin-win-cuda-13.5-x64.zip"
    )


def test_cpu_never_picks_blas_or_android() -> None:
    assets = [
        "whisper-blas-bin-x64.zip",
        "llama-b12651-bin-android-arm64.tar.gz",
        "llama-b12651-bin-linux-arm64-snapdragon.tar.gz",
    ]
    assert select_asset(assets, "cpu", "windows", "x86_64") is None
    assert select_asset(assets, "cpu", "linux", "aarch64") is None
