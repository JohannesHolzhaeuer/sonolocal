namespace Transcribe.Core;

/// <summary>
/// whisper's Voice Activity Detection settings (the Silero model, enabled with
/// <c>--vad</c>). VAD splits the audio into speech segments before the
/// transcription, which makes long recordings with long pauses more reliable
/// (whisper is not fed silence) and can skip the quiet parts. The defaults are
/// the values whisper.cpp ships for Silero 6.x.
/// </summary>
/// <param name="Threshold">Speech probability a sample needs to count as speech (0..1).</param>
/// <param name="MinSpeechDurationMs">Speech shorter than this is dropped.</param>
/// <param name="MinSilenceDurationMs">Silence this long splits a segment.</param>
/// <param name="SpeechPadMs">Padding added around each speech segment.</param>
/// <param name="SamplesOverlap">Overlap between consecutive segments (0..1).</param>
public sealed record VadSettings(
    double Threshold = 0.50,
    int MinSpeechDurationMs = 200,
    int MinSilenceDurationMs = 500,
    int SpeechPadMs = 200,
    double SamplesOverlap = 0.20);
