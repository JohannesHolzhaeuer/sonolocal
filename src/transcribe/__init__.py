"""transcribe - local audio transcription and summarization CLI.

Transcribes audio files with Whisper and summarizes the result with a Llama
model, entirely on the local machine. See README.md for the distribution and
self-provisioning design.
"""

from transcribe.version import __version__

__all__ = ["__version__"]
