"""Doctor: check and set up the local environment (whisper + llama tools)."""

from transcribe.doctor.backends import BACKENDS, BackendError, pick_backend
from transcribe.doctor.doctor import DoctorArgs, DoctorError, run_doctor
from transcribe.doctor.models import (
    LLAMA_MODELS,
    WHISPER_MODELS,
    ModelInfo,
    Recommendation,
    recommend,
)
from transcribe.doctor.provisioner import Provisioner, ProvisionError, ToolStatus
from transcribe.doctor.system_info import Gpu, SystemInfo, detect_system
from transcribe.doctor.tools import LLAMA, TOOLS, WHISPER, ToolSpec

__all__ = [
    "BACKENDS",
    "BackendError",
    "DoctorArgs",
    "DoctorError",
    "Gpu",
    "LLAMA",
    "LLAMA_MODELS",
    "ModelInfo",
    "ProvisionError",
    "Provisioner",
    "Recommendation",
    "SystemInfo",
    "ToolSpec",
    "ToolStatus",
    "TOOLS",
    "WHISPER",
    "WHISPER_MODELS",
    "detect_system",
    "pick_backend",
    "recommend",
    "run_doctor",
]
