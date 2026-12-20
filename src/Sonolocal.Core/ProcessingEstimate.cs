namespace Sonolocal.Core;

/// <summary>
/// The estimated duration of the steps a processing run of one recording
/// still has to do (<see cref="TranscriptionProgress.RemainingSteps"/>):
/// the transcription (whisper, from the audio's length), the spelling
/// correction (the LLM re-emits the transcript) and the summary (see <see
/// cref="Models.EstimateMinutes"/>). The audio improvement and the speaker
/// attribution have no estimate and are left out; so is everything when the
/// audio's length is unknown (the run clock then shows the elapsed time only).
/// </summary>
public static class ProcessingEstimate
{
    /// <summary>
    /// The estimated seconds of the recording's missing steps, in the order
    /// the run executes them (<paramref name="whisper"/> and <paramref
    /// name="llama"/> are the run's models, the backends the ones they are
    /// installed for; <paramref name="transcribe"/> is the run's Transcribe 2
    /// model when the recording's profile selects that engine, <see
    /// langword="null"/> = whisper). The recording's saved profile is not
    /// applied here: the caller passes the steps that are enabled for it. The
    /// audio length comes from the recording's audio file, or - for a file
    /// the run imports (<paramref name="sourceFile"/>, not converted yet) -
    /// from that file.
    /// </summary>
    public static IReadOnlyList<(ProcessingStep Step, double Seconds)> ForRecording(
        string recordingsDir,
        string recordingId,
        bool audioEnhance,
        bool attributeSpeakers,
        bool spellingCorrection,
        ModelInfo whisper,
        ModelInfo llama,
        string whisperBackend,
        string llamaBackend,
        string? sourceFile = null,
        ModelInfo? transcribe = null)
    {
        var (enhanced, timings, diarization, corrected) = RecordingLibrary.OutputsOf(recordingsDir, recordingId);
        var steps = TranscriptionProgress.RemainingSteps(
            new Recordings.LocalRecording(
                recordingId,
                DateTime.MinValue,
                Recordings.IsDownloaded(recordingsDir, recordingId),
                RecordingLibrary.NonEmpty(Recordings.TranscriptPath(recordingsDir, recordingId)),
                RecordingLibrary.NonEmpty(Recordings.SummaryPath(recordingsDir, recordingId))),
            audioEnhance,
            enhanced,
            attributeSpeakers,
            timings,
            diarization,
            spellingCorrection,
            corrected);
        var audio = Recordings.FindAudio(recordingsDir, recordingId)
            ?? (sourceFile is not null && File.Exists(sourceFile) ? sourceFile : null);
        var seconds = audio is null ? null : Recordings.AudioSeconds(audio);
        if (seconds is null)
        {
            return [];
        }

        var minutes = seconds.Value / 60.0;
        var estimates = new List<(ProcessingStep Step, double Seconds)>();
        foreach (var step in steps)
        {
            var estimate = step switch
            {
                // Transcribe 2 runs through llama.cpp's server: the model and
                // the backend of the llama tool apply to the transcription
                ProcessingStep.Transcribe => Models.EstimateMinutes(
                    transcribe ?? whisper, minutes, transcribe is null ? whisperBackend : llamaBackend),
                ProcessingStep.Correct => (minutes * 160.0) / Math.Max(Models.Speed(llama, llamaBackend), 0.1) / 60.0,
                ProcessingStep.Summarize => Models.EstimateMinutes(llama, minutes, llamaBackend),
                _ => null, // the audio improvement and the speaker attribution have no estimate
            };
            if (estimate is { } value)
            {
                estimates.Add((step, value * 60.0));
            }
        }

        return estimates;
    }

    /// <summary>
    /// The estimated seconds of the steps of a whole run (its recordings
    /// processed one after the other): each recording's missing steps in
    /// order, every one taking its own audio length (<see
    /// cref="ForRecording"/>; a recording's <c>Transcribe</c> is the Transcribe
    /// 2 model when its profile selects that engine, else <see langword="null"/>).
    /// </summary>
    public static IReadOnlyList<(ProcessingStep Step, double Seconds)> ForRun(
        IEnumerable<(string RecordingId, string? SourceFile, bool AudioEnhance, bool AttributeSpeakers, bool SpellingCorrection, ModelInfo? Transcribe)> recordings,
        string recordingsDir,
        ModelInfo whisper,
        ModelInfo llama,
        string whisperBackend,
        string llamaBackend) =>
        recordings
            .SelectMany(r => ForRecording(
                recordingsDir, r.RecordingId, r.AudioEnhance, r.AttributeSpeakers, r.SpellingCorrection,
                whisper, llama, whisperBackend, llamaBackend, r.SourceFile, r.Transcribe))
            .ToList();
}
