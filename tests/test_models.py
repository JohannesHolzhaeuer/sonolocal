"""Tests for the model catalog and recommendations."""

from __future__ import annotations

from transcribe.doctor.models import (
    LLAMA_MODELS,
    WHISPER_MODELS,
    ModelInfo,
    catalog,
    recommend,
)
from transcribe.doctor.system_info import Gpu, SystemInfo


def host(ram_gb: float, vram_gb: float | None = None) -> SystemInfo:
    gpus = (Gpu("RTX", int(vram_gb * 1024**3)),) if vram_gb else ()
    return SystemInfo(
        os_name="windows",
        arch="x86_64",
        cpu_count=8,
        total_ram_bytes=int(ram_gb * 1024**3),
        gpus=gpus,
    )


def test_whisper_estimate_seconds() -> None:
    # tiny on GPU: 10 * 0.02 = 0.2 min = 12 s
    assert ModelInfo("whisper", "tiny", "f", 0.039, 0.5, 0.10, 0.02).estimate("cuda") == (
        "GPU: 10-min audio ≈ 12 s"
    )


def test_whisper_estimate_minutes() -> None:
    # large-v3 on CPU: 10 * 4.0 = 40 min
    assert ModelInfo("whisper", "large-v3", "f", 1.55, 10.0, 4.0, 0.25).estimate("cpu") == (
        "CPU: 10-min audio ≈ 40 min"
    )


def test_llama_estimate() -> None:
    model = ModelInfo("llama", "8B", "f", 8.0, 6.0, 8.0, 60.0)
    assert model.estimate("cpu") == "CPU: ≈ 8 tok/s"
    assert model.estimate("vulkan") == "GPU: ≈ 60 tok/s"
    assert model.estimate("metal") == "CPU: ≈ 8 tok/s"  # unknown -> cpu


def test_recommendation_tiers() -> None:
    # < 12 GiB: base whisper + 1B llama
    rec = recommend(host(8), "cpu")
    assert rec.whisper.name == "base"
    assert rec.llama.name == "Llama 3.2 1B"

    # 12-16 GiB: small whisper + 3B llama
    rec = recommend(host(14), "cpu")
    assert rec.whisper.name == "small"
    assert rec.llama.name == "Llama 3.2 3B"

    # 16-32 GiB: medium whisper + 8B llama
    rec = recommend(host(24), "cpu")
    assert rec.whisper.name == "medium"
    assert rec.llama.name == "Llama 3.1 8B"

    # >= 32 GiB CPU-only: large-v3 whisper + 27B llama
    rec = recommend(host(64), "cpu")
    assert rec.whisper.name == "large-v3"
    assert rec.llama.name == "Gemma 2 27B"

    # >= 32 GiB + 12 GiB VRAM: still 27B (70B needs >= 24 GiB)
    rec = recommend(host(32, 12), "cuda")
    assert rec.llama.name == "Gemma 2 27B"

    # >= 32 GiB + 48 GiB VRAM: 70B
    rec = recommend(host(64, 48), "cuda")
    assert rec.llama.name == "Llama 3.1 70B"

    # >= 32 GiB with GPU present but backend cpu: 27B
    rec = recommend(host(64, 48), "cpu")
    assert rec.llama.name == "Gemma 2 27B"


def test_recommendation_reason() -> None:
    rec = recommend(host(24), "cpu")
    assert "24" in rec.reason
    assert rec.reason


def test_catalog_lists_everything() -> None:
    text = "\n".join(catalog())
    for model in (*WHISPER_MODELS, *LLAMA_MODELS):
        assert model.name in text
    assert "whisper (transcription)" in text
    assert "llama (summarization)" in text


def test_catalog_models_are_sorted_by_size() -> None:
    assert [m.ram_gb for m in WHISPER_MODELS] == sorted(m.ram_gb for m in WHISPER_MODELS)
    assert [m.ram_gb for m in LLAMA_MODELS] == sorted(m.ram_gb for m in LLAMA_MODELS)


def test_whisper_catalog_names() -> None:
    assert {m.name for m in WHISPER_MODELS} == {"tiny", "base", "small", "medium", "large-v3"}


def test_llama_catalog_names() -> None:
    assert {m.name for m in LLAMA_MODELS} == {
        "Llama 3.2 1B",
        "Llama 3.2 3B",
        "Llama 3.1 8B",
        "Gemma 2 27B",
        "Llama 3.1 70B",
    }
