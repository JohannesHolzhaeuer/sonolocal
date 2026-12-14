namespace Transcribe.Core;

/// <summary>
/// Resets a recording to its imported state, so the next run starts at the
/// first step instead of resuming at the first unfinished one: every
/// generated file of the recording (the enhanced audio, the transcript and
/// its sidecars, the speaker attribution, the summary and the card outputs)
/// goes to the OS trash (the mechanism is platform-specific, so it is
/// injected, like <see cref="RecordingDeleter"/>) and the saved speaker
/// names are forgotten, so the naming step asks again. The imported audio
/// and the applied profile stay.
/// </summary>
public sealed class RecordingResetter
{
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
    public static IReadOnlyList<string> DerivedFiles(string recordingsDir, string recordingId)
    {
        Recordings.EnsurePlainId(recordingId);
        var dir = Recordings.RecordingDir(recordingsDir, recordingId);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        var audio = Recordings.AudioExtensions.Select(ext => recordingId + ext).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(dir)
            .Where(path => !audio.Contains(Path.GetFileName(path)))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Resets the recording <paramref name="recordingId"/>: moves its
    /// generated files (see <see cref="DerivedFiles"/>) to the trash and
    /// forgets its saved speaker names (the applied profile stays). A
    /// recording without generated files is reset idempotently (only its
    /// speaker names are forgotten).
    /// </summary>
    public async Task<RecordingReset> ResetAsync(string recordingsDir, string recordingId, string? baseDir = null)
    {
        var moved = new List<string>();
        foreach (var path in DerivedFiles(recordingsDir, recordingId))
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

        var settings = AppState.LoadFileSettings(recordingId, baseDir);
        if (settings?.Speakers is not null)
        {
            AppState.SaveFileSettings(recordingId, settings with { Speakers = null }, baseDir);
        }

        return new RecordingReset(null, moved);
    }
}

/// <summary>
/// The outcome of a reset (see <see cref="RecordingResetter.ResetAsync"/>):
/// the failure (<see langword="null"/> = success) and the generated files
/// that were moved to the trash before it.
/// </summary>
public sealed record RecordingReset(Exception? Error, IReadOnlyList<string> MovedFiles);
