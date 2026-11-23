"""Required local tools and prebuilt binary selection.

The doctor provisions exactly two tools, both from ``ggerganov`` GitHub
releases (prebuilt assets when available, source build as fallback):

* **whisper** - ``whisper.cpp`` (transcription), binary ``whisper-cli``/``main``
* **llama**   - ``llama.cpp`` (summarization), binary ``llama-cli``/``main``

Prebuilt asset *names* drift between upstream releases (and version tags like
``v1.9.5``/``v1.0.0`` currently ship no assets at all - the binaries live in
the ``b<build>`` releases), so :func:`select_asset` matches on stable marker
substrings, filters by architecture, and falls back to ``None`` (= build
from source) when nothing matches.
"""

from __future__ import annotations

from dataclasses import dataclass

#: The most recent 30 releases are enough to find a build with assets.
RELEASES_API = "https://api.github.com/repos/{repo}/releases?per_page=30"

OS_TAG = {"windows": "win", "linux": "linux", "darwin": "macos"}

#: markers that identify GPU/alternate builds (never a plain CPU asset)
_GPU_MARKERS = ("cuda", "vulkan", "opencl", "openvino", "rocm", "sycl", "zdnn")
#: markers that identify non-CLI or foreign-OS assets
_MISC_MARKERS = ("blas", "cublas", "android", "snapdragon", "ios", "xcframework", "ui")


@dataclass(frozen=True)
class ToolSpec:
    """A tool the doctor checks and provisions."""

    name: str  # "whisper" | "llama"
    repo: str  # GitHub "owner/repo" providing releases
    binary_names: tuple[str, ...]  # acceptable executable base names
    #: directory for source checkouts inside the build (temp) area
    build_dir: str

    def releases_api(self) -> str:
        return RELEASES_API.format(repo=self.repo)


WHISPER = ToolSpec(
    name="whisper",
    repo="ggerganov/whisper.cpp",
    binary_names=("whisper-cli", "main"),
    build_dir="whisper.cpp",
)

LLAMA = ToolSpec(
    name="llama",
    repo="ggerganov/llama.cpp",
    binary_names=("llama-cli", "main"),
    build_dir="llama.cpp",
)

TOOLS: tuple[ToolSpec, ...] = (WHISPER, LLAMA)


def tool_by_name(name: str) -> ToolSpec:
    for spec in TOOLS:
        if spec.name == name:
            return spec
    raise KeyError(f"unknown tool {name!r}")


def arch_tag(arch: str) -> str | None:
    """Architecture tag used in release asset names (``None`` = unsupported)."""
    if arch == "x86_64":
        return "x64"
    if arch == "aarch64":
        return "arm64"
    return None


def asset_candidates(backend: str, os_name: str, arch: str) -> list[tuple[str, tuple[str, ...]]]:
    """(marker, excluded markers) pairs in priority order for one backend/OS/arch.

    An asset name matches when it contains the marker, contains none of the
    excluded markers, contains the architecture tag, and has a supported
    archive extension (all enforced by :func:`select_asset`).
    """
    os_t = OS_TAG.get(os_name)
    a_t = arch_tag(arch)
    if os_t is None or a_t is None:
        return []
    if backend == "cuda":
        # "cudart" variants bundle CUDA runtimes for other consumers
        return [
            (f"{os_t}-cuda-", ("cudart",)),
            ("ubuntu-cuda-", ()),
        ]
    if backend == "vulkan":
        return [
            (f"{os_t}-vulkan-", ()),
            ("ubuntu-vulkan-", ()),
        ]
    # cpu: prefer explicit cpu builds, then the plain per-OS/arch assets
    candidates = [
        (f"{os_t}-cpu-avx2-", ()),
        (f"{os_t}-cpu-", ()),
        (f"bin-{os_t}-{a_t}", _GPU_MARKERS + _MISC_MARKERS),
    ]
    if os_name == "windows":
        # legacy whisper plain builds drop the OS tag ("whisper-bin-x64.zip"),
        # but never accept linux/macos assets on Windows
        candidates.append((f"bin-{a_t}", _GPU_MARKERS + _MISC_MARKERS + ("ubuntu", "macos")))
    elif os_name == "linux":
        # both projects ship the plain linux build as the "ubuntu" asset
        candidates.append((f"ubuntu-{a_t}", _GPU_MARKERS + _MISC_MARKERS))
    else:
        candidates.append((f"macos-{a_t}", _GPU_MARKERS + _MISC_MARKERS))
    return candidates


def select_asset(asset_names: list[str], backend: str, os_name: str, arch: str) -> str | None:
    """Pick the prebuilt asset for the backend/OS/arch, or ``None``.

    ``asset_names`` is the list of asset file names of one release.
    ``None`` means "no matching prebuilt binary; build from source".
    """
    a_t = arch_tag(arch)
    if a_t is None:
        return None  # unsupported architecture: never trust a prebuilt binary
    for marker, excluded in asset_candidates(backend, os_name, arch):
        for name in asset_names:
            low = name.lower()
            if marker not in low:
                continue
            if any(ex in low for ex in excluded):
                continue
            if a_t not in low:
                continue  # architecture must match
            if not low.endswith((".zip", ".tar.gz", ".tgz")):
                continue
            return name
    return None
