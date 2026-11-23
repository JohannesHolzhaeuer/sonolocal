"""Runtime backend selection (NVIDIA CUDA > Vulkan > CPU)."""

from __future__ import annotations

from transcribe.doctor.system_info import SystemInfo

BACKENDS: tuple[str, ...] = ("cuda", "vulkan", "cpu")


class BackendError(ValueError):
    """Raised for an unknown backend name."""


def pick_backend(system: SystemInfo, override: str | None = None) -> str:
    """Pick the backend to build/download.

    * ``override`` wins when given (must be one of :data:`BACKENDS`).
    * otherwise: an NVIDIA GPU (detected via ``nvidia-smi``) means CUDA,
      a detected Vulkan runtime means Vulkan, and everything else is CPU.
    """
    if override:
        if override not in BACKENDS:
            raise BackendError(
                f"unknown backend {override!r}; expected one of {', '.join(BACKENDS)}"
            )
        return override
    if system.has_gpu:
        return "cuda"
    if system.vulkan_available:
        return "vulkan"
    return "cpu"
