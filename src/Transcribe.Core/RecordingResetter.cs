namespace Transcribe.Core;

/// <summary>
/// Resets a recording to the state before a pipeline step, so the next run
/// starts at that step instead of resuming at the first unfinished one:
/// every generated file of that step and of the later steps (the enhanced
/// audio, the transcript and its sidecars, the speaker attribution, the
/// uncorrected copy of the spelling correction, the summary and the card
/// outputs) goes to the OS trash (the mechanism is platform-specific, so it
/// is injected, like <see cref="RecordingDeleter"/>). A reset to the first
/// step after the import (<see cref="ProcessingStep.Enhance"/>) moves every
/// generated file of the recording; the import itself is not a step to
/// resume at (the audio is the recording). The saved speaker names are
/// forgotten whenever the diarization is computed again (the attribution
/// step and everything before it), so the naming step asks again; a new
/// transcription keeps them (the diarization and its speaker ids stay). The
/// applied profile always stays.
/// </summary>
public sealed class RecordingResetter
{
    /// <summary>The steps a run can be resumed at, in the pipeline's order (the import excluded).</summary>
    public static readonly IReadOnlyList<ProcessingStep> ResumeSteps =
    [
        ProcessingStep.Enhance, ProcessingStep.Transcribe, ProcessingStep.Attribute,
        ProcessingStep.Correct, ProcessingStep.Summarize,
    ];

    private readonly Func<string, Task<Exception?>> _trash;

    /// <param name="trash">
    /// Moves the file <paramref name="path"/> to the trash; returns the
    /// failure or <see langword="null"/> on success.
    /// </param>
    public RecordingResetter(Func<string, Task<Exception?>> trash) =>
        _trash = trash ?? throw new ArgumentNullException(nameof(trash));

    /// <summary>
    /// The generated files of the recording <paramref name="recordingId"/>:
    /// every file in its subdirectory except its audio (<c>&lt;id&gt;&lt;ext&gt;</c>),
    /// in a stable order. Empty when the recording has no directory or
    /// nothing besides its audio.
    /// </summary>
    public static IReadOnlyList<string> DerivedFiles(string recordingsDir, string recordingId) =>
        DerivedFiles(recordingsDir, recordingId, ProcessingStep.Enhance);

    /// <summary>
    /// The generated files the reset to <paramref name="step"/> discards:
    /// the files of that step and of every later step that exist, in a
    /// stable order. A reset to <see cref="ProcessingStep.Enhance"/> (or the
    /// import) discards every generated file of the recording, the unknown
    /// ones too; a reset to a later step discards the known outputs of the
    /// steps from there on (see <see cref="StepFiles"/>), except that a new
    /// transcription keeps the diarization (it comes from the audio).
    /// </summary>
    public static IReadOnlyList<string> DerivedFiles(string recordingsDir, string recordingId, ProcessingStep step)
    {
        Recordings.EnsurePlainId(recordingId);
        var dir = Recordings.RecordingDir(recordingsDir, recordingId);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        if (step <= ProcessingStep.Enhance)
        {
            var audio = Recordings.AudioExtensions.Select(ext => recordingId + ext).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Directory.EnumerateFiles(dir)
                .Where(path => !audio.Contains(Path.GetFileName(path)))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // The diarization comes from the audio, which stays, and not from the
        // transcript: a new transcription keeps it (the attribution then only
        // relabels the new transcript with the saved names).
        var discarded = step == ProcessingStep.Transcribe
            ? [ProcessingStep.Transcribe, ProcessingStep.Correct, ProcessingStep.Summarize]
            : ResumeSteps.Where(s => s >= step).ToList();
        return discarded
            .SelectMany(s => StepFiles(recordingsDir, recordingId, s))
            .Where(File.Exists)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The files one step writes (<see cref="ProcessingStep"/>): the
    /// enhanced audio, the transcript with its timing sidecars, the raw
    /// diarization, the uncorrected transcript copy, and the summary with
    /// the card outputs. The import writes none of them (its audio is the
    /// recording itself).
    /// </summary>
    public static IReadOnlyList<string> StepFiles(string recordingsDir, string recordingId, ProcessingStep step)
    {
        Recordings.EnsurePlainId(recordingId);
        var transcriptBase = Path.ChangeExtension(Recordings.TranscriptPath(recordingsDir, recordingId), null);
        return step switch
        {
            ProcessingStep.Enhance => [Recordings.EnhancedAudioPath(recordingsDir, recordingId)],
            ProcessingStep.Transcribe => [transcriptBase + ".txt", transcriptBase + ".json", transcriptBase + ".tsv"],
            ProcessingStep.Attribute => [Diarization.RtFileFor(recordingsDir, recordingId)],
            ProcessingStep.Correct => [Recordings.RawTranscriptPath(recordingsDir, recordingId)],
            ProcessingStep.Summarize =>
            [
                Recordings.SummaryPath(recordingsDir, recordingId),
                Recordings.SummaryCardPath(recordingsDir, recordingId),
                Recordings.SummaryImagePath(recordingsDir, recordingId),
                Recordings.SummarySlidePath(recordingsDir, recordingId),
                Recordings.SummaryPdfPath(recordingsDir, recordingId),
            ],
            _ => [], // the import: the audio is the recording itself
        };
    }

    /// <summary>Whether the step <paramref name="step"/> left an output behind (what a reset to it discards).</summary>
    public static bool HasOutputs(string recordingsDir, string recordingId, ProcessingStep step) =>
        StepFiles(recordingsDir, recordingId, step).Any(File.Exists);

    /// <summary>
    /// Resets the recording <paramref name="recordingId"/> to its imported
    /// state (see <see cref="ResetAsync(string,string,ProcessingStep,string?)"/>).
    /// </summary>
    public async Task<RecordingReset> ResetAsync(string recordingsDir, string recordingId, string? baseDir = null) =>
        await ResetAsync(recordingsDir, recordingId, ProcessingStep.Enhance, baseDir).ConfigureAwait(false);

    /// <summary>
    /// Resets the recording <paramref name="recordingId"/> for a run that
    /// starts at <paramref name="step"/>: the generated files of that step
    /// and of every later one (see <see cref="DerivedFiles(string,string,ProcessingStep)"/>)
    /// are moved to the trash. A reset to the spelling correction (or an
    /// earlier step) first puts the uncorrected copy (<c>transcript.raw.txt</c>)
    /// back as the transcript when the transcript is the corrected copy (it
    /// is no newer than the copy), so the correction starts from the
    /// original text again. The saved speaker names are forgotten when the
    /// diarization is computed again (the attribution step and everything
    /// before it). A recording without the files to move is reset
    /// idempotently.
    /// </summary>
    public async Task<RecordingReset> ResetAsync(
        string recordingsDir, string recordingId, ProcessingStep step, string? baseDir = null)
    {
        var moved = new List<string>();
        RestoreUncorrected(recordingsDir, recordingId, step);
        foreach (var path in DerivedFiles(recordingsDir, recordingId, step))
        {
            var error = await _trash(path);
            if (error is not null)
            {
                // the files moved so far are gone already; the saved names
                // stay so the entry can be retried
                return new RecordingReset(error, moved);
            }

            moved.Add(path);
        }

        var forgetNames = step is ProcessingStep.Enhance or ProcessingStep.Attribute or ProcessingStep.Import;
        var settings = AppState.LoadFileSettings(recordingId, baseDir);
        if (forgetNames && settings?.Speakers is not null)
        {
            AppState.SaveFileSettings(recordingId, settings with { Speakers = null }, baseDir);
        }

        return new RecordingReset(null, moved);
    }

    /// <summary>
    /// Puts the uncorrected copy (<c>transcript.raw.txt</c>) back as the
    /// transcript when the spelling correction runs again (<paramref
    /// name="step"/> is the correction or an earlier step) and the transcript
    /// is the corrected copy (it is no newer than the copy - the same rule
    /// that makes the correction step idempotent). A transcript that is newer
    /// than the copy was changed since (a speaker re-label with other names)
    /// and stays what it is: the next correction takes it as its input.
    /// </summary>
    private static void RestoreUncorrected(string recordingsDir, string recordingId, ProcessingStep step)
    {
        if (step > ProcessingStep.Correct)
        {
            return;
        }

        var raw = Recordings.RawTranscriptPath(recordingsDir, recordingId);
        var transcript = Recordings.TranscriptPath(recordingsDir, recordingId);
        if (File.Exists(raw) && File.Exists(transcript)
            && new FileInfo(transcript).LastWriteTimeUtc <= new FileInfo(raw).LastWriteTimeUtc)
        {
            File.Copy(raw, transcript, overwrite: true);
        }
    }
}

/// <summary>
/// The outcome of a reset (see <see cref="RecordingResetter.ResetAsync"/>):
/// the failure (<see langword="null"/> = success) and the generated files
/// that were moved to the trash before it.
/// </summary>
public sealed record RecordingReset(Exception? Error, IReadOnlyList<string> MovedFiles);
