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
        var next = RemainingSteps(
            recording, audioEnhance, hasEnhancedAudio, attributeSpeakers, hasTimings, hasDiarization,
            spellingCorrection, alreadyCorrected);
        return next.Count == 0 ? "Imported" : "Next: " + Label(next[0]);
    }

    /// <summary>
    /// The pipeline steps a run of the recording still has to do, in order
    /// (see <see cref="ProcessingStep"/>): a finished recording (its summary
    /// exists) has none. Otherwise the audio improvement (when enabled and
    /// its output is missing), the transcription (no transcript), the speaker
    /// attribution (when enabled and the diarization or the per-line timing
    /// is missing), the spelling correction (when enabled and not made yet)
    /// and the summary. The same rules the processing service uses to skip
    /// a step whose output exists.
    /// </summary>
    public static IReadOnlyList<ProcessingStep> RemainingSteps(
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
            return [];
        }

        var steps = new List<ProcessingStep>();
        if (audioEnhance && !hasEnhancedAudio)
        {
            steps.Add(ProcessingStep.Enhance);
        }

        if (!recording.HasTranscript)
        {
            steps.Add(ProcessingStep.Transcribe);
        }

        if (attributeSpeakers && (!hasTimings || !hasDiarization))
        {
            steps.Add(ProcessingStep.Attribute);
        }

        if (spellingCorrection && !alreadyCorrected)
        {
            steps.Add(ProcessingStep.Correct);
        }

        steps.Add(ProcessingStep.Summarize);
        return steps;
    }

    /// <summary>The name of a pipeline step as the status line uses it ("enhance audio", "transcribe", ...).</summary>
    public static string Label(ProcessingStep step) => step switch
    {
        ProcessingStep.Import => "import",
        ProcessingStep.Enhance => "enhance audio",
        ProcessingStep.Transcribe => "transcribe",
        ProcessingStep.Attribute => "attribute speakers",
        ProcessingStep.Correct => "correct spelling",
        _ => "summarize",
    };
}
