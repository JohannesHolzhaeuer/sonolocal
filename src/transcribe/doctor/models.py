"""Model catalog and per-system model recommendations.

Two model families:

* **whisper** models (``whisper.cpp`` ggml files) for transcription
* **llama** models (GGUF, Q4_K_M) for summarization

Every entry carries an estimated RAM footprint and a rule-based time
estimate (transcription speed for a 10-minute file, or tokens/second for
summarization) for CPU and for a typical mid-range GPU. The numbers are
heuristics, not measurements - they are meant to guide the choice, not to
promise a runtime.

The recommendation follows the memory tiers from the product spec:
one default for < 16 GiB RAM, another for < 32 GiB, and the largest
comfortable models for >= 32 GiB (with GPU VRAM taken into account).
"""

from __future__ import annotations

from dataclasses import dataclass

from transcribe.doctor.system_info import SystemInfo

#: (cpu factor, gpu factor) of the reference audio duration per 10 minutes.
_WHISPER_SPEED: dict[str, tuple[float, float]] = {
    "tiny": (0.10, 0.02),
    "base": (0.20, 0.03),
    "small": (0.50, 0.06),
    "medium": (1.40, 0.12),
    "large-v3": (4.00, 0.25),
}

#: tokens/second for summarization on CPU / mid-range GPU (Q4_K_M).
_LLAMA_SPEED: dict[str, tuple[float, float]] = {
    "1B": (40.0, 120.0),
    "3B": (20.0, 90.0),
    "8B": (8.0, 60.0),
    "27B": (2.5, 25.0),
    "70B": (0.8, 12.0),
}


@dataclass(frozen=True)
class ModelInfo:
    """One transcribe/summarize model with footprint and speed estimates."""

    family: str  # "whisper" | "llama"
    name: str  # display name
    file: str  # filename / repo id to fetch later
    params_b: float  # parameters in billions
    ram_gb: float  # working set in GiB (int8/Q4_K_M + context)
    cpu_factor: float  # whisper: time per 10-min audio; llama: tok/s
    gpu_factor: float  # ditto, mid-range GPU
    note: str = ""

    def estimate(self, backend: str) -> str:
        """Human-readable time estimate for the given backend."""
        if backend not in ("cpu", "vulkan", "cuda"):
            backend = "cpu"
        use_gpu = backend != "cpu"
        speed = self.gpu_factor if use_gpu else self.cpu_factor
        label = "GPU" if use_gpu else "CPU"
        if self.family == "whisper":
            minutes = 10.0 * speed
            if minutes < 1:
                return f"{label}: 10-min audio ≈ {int(round(minutes * 60))} s"
            return f"{label}: 10-min audio ≈ {minutes:.0f} min"
        return f"{label}: ≈ {speed:.0f} tok/s"


WHISPER_MODELS: tuple[ModelInfo, ...] = (
    ModelInfo(
        "whisper",
        "tiny",
        "ggml-tiny.bin",
        0.039,
        0.5,
        *_WHISPER_SPEED["tiny"],
        "fastest, least accurate",
    ),
    ModelInfo("whisper", "base", "ggml-base.bin", 0.074, 1.0, *_WHISPER_SPEED["base"], ""),
    ModelInfo(
        "whisper",
        "small",
        "ggml-small.bin",
        0.244,
        2.0,
        *_WHISPER_SPEED["small"],
        "good accuracy/speed balance",
    ),
    ModelInfo(
        "whisper",
        "medium",
        "ggml-medium.bin",
        0.769,
        5.0,
        *_WHISPER_SPEED["medium"],
        "high accuracy, needs ~5 GiB",
    ),
    ModelInfo(
        "whisper",
        "large-v3",
        "ggml-large-v3.bin",
        1.55,
        10.0,
        *_WHISPER_SPEED["large-v3"],
        "best accuracy, heavy",
    ),
)

LLAMA_MODELS: tuple[ModelInfo, ...] = (
    ModelInfo(
        "llama",
        "Llama 3.2 1B",
        "Llama-3.2-1B-Instruct-Q4_K_M.gguf",
        1.0,
        1.5,
        *_LLAMA_SPEED["1B"],
        "fits in almost anything",
    ),
    ModelInfo(
        "llama",
        "Llama 3.2 3B",
        "Llama-3.2-3B-Instruct-Q4_K_M.gguf",
        3.0,
        2.5,
        *_LLAMA_SPEED["3B"],
        "good for < 16 GiB RAM",
    ),
    ModelInfo(
        "llama",
        "Llama 3.1 8B",
        "Llama-3.1-8B-Instruct-Q4_K_M.gguf",
        8.0,
        6.0,
        *_LLAMA_SPEED["8B"],
        "good for < 32 GiB RAM",
    ),
    ModelInfo(
        "llama",
        "Gemma 2 27B",
        "gemma-2-27b-it-Q4_K_M.gguf",
        27.0,
        18.0,
        *_LLAMA_SPEED["27B"],
        "strong, needs ~18 GiB",
    ),
    ModelInfo(
        "llama",
        "Llama 3.1 70B",
        "Llama-3.1-70B-Instruct-Q4_K_M.gguf",
        70.0,
        42.0,
        *_LLAMA_SPEED["70B"],
        "needs ~42 GiB or large VRAM",
    ),
)


@dataclass(frozen=True)
class Recommendation:
    """The doctor's default model choice plus a short rationale."""

    whisper: ModelInfo
    llama: ModelInfo
    reason: str


def _pick(models: tuple[ModelInfo, ...], name: str) -> ModelInfo:
    for model in models:
        if model.name == name:
            return model
    raise KeyError(name)  # pragma: no cover - catalog is static


def recommend(system: SystemInfo, backend: str = "cpu") -> Recommendation:
    """Recommend one whisper + one llama model for this machine.

    Memory tiers (per the product spec): < 16 GiB, < 32 GiB, and >= 32 GiB.
    A CUDA GPU with enough VRAM moves the llama choice up a tier.
    """
    ram = system.ram_gb
    has_cuda = backend == "cuda" and system.has_gpu
    vram = max((g.vram_bytes or 0 for g in system.gpus), default=0) / (1024**3)

    # -- whisper -----------------------------------------------------------
    if ram < 16:
        whisper = _pick(WHISPER_MODELS, "small" if ram >= 12 else "base")
        whisper_reason = f"fits in {ram:.0f} GiB RAM"
    elif ram < 32:
        whisper = _pick(WHISPER_MODELS, "medium")
        whisper_reason = f"fits in {ram:.0f} GiB RAM"
    else:
        whisper = _pick(WHISPER_MODELS, "large-v3")
        whisper_reason = f"{ram:.0f} GiB RAM handles it"

    # -- llama ---------------------------------------------------------------
    if ram < 16:
        llama = _pick(LLAMA_MODELS, "Llama 3.2 3B" if ram >= 10 else "Llama 3.2 1B")
        llama_reason = f"smallest useful model for {ram:.0f} GiB RAM"
    elif ram < 32:
        llama = _pick(LLAMA_MODELS, "Llama 3.1 8B")
        llama_reason = f"good fit for {ram:.0f} GiB RAM"
    elif has_cuda and vram >= 24:
        llama = _pick(LLAMA_MODELS, "Llama 3.1 70B")
        llama_reason = f"{vram:.0f} GiB VRAM offloads it"
    else:
        llama = _pick(LLAMA_MODELS, "Gemma 2 27B")
        llama_reason = f"largest model that fits {ram:.0f} GiB RAM"

    return Recommendation(whisper=whisper, llama=llama, reason=f"{whisper_reason}; {llama_reason}")


def catalog() -> list[str]:
    """Render the full model catalog with estimates (for the doctor report)."""
    lines: list[str] = ["Model catalog (estimates; Q4/int8, per 10-min audio or tok/s):"]
    for family, models in (
        ("whisper (transcription)", WHISPER_MODELS),
        ("llama (summarization)", LLAMA_MODELS),
    ):
        lines.append(f"  {family}:")
        for model in models:
            cpu = model.estimate("cpu")
            gpu = model.estimate("cuda")
            lines.append(f"    - {model.name:<16} ~{model.ram_gb:>4.1f} GiB | {cpu:<28} | {gpu}")
    return lines
