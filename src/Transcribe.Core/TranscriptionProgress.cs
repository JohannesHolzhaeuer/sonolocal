namespace Transcribe.Core;

/// <summary>Labels the next work item for a recording shown in the library.</summary>
public static class TranscriptionProgress
{
    /// <summary>
    /// The status displayed in the recordings overview: "Imported" for a
    /// completed recording, otherwise the next pipeline step using the same
    /// output files/idempotency rules as the processing service.
    /// </summary>
    public static string DescribeNext(
        Recordings.LocalRecording recording,
        bool audioEnhance,
        bool hasEnhancedAudio,
        bool attributeSpeakers,
        bool hasTimings,
        bool hasDiarization,
        bool spellingCorrection,
        bool alreadyCorrected)
    {
        if (recording.HasSummary)
        {
            return "Imported";
        }

        if (audioEnhance && !hasEnhancedAudio)
        {
            return "Next: enhance audio";
        }

        if (!recording.HasTranscript)
        {
            return "Next: transcribe";
        }

        if (attributeSpeakers && (!hasTimings || !hasDiarization))
        {
            return "Next: attribute speakers";
        }

        if (spellingCorrection && !alreadyCorrected)
        {
            return "Next: correct spelling";
        }

        return "Next: summarize";
    }

}
