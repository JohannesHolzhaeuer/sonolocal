namespace Transcribe.Core;

/// <summary>
/// Deletes a recording from the library: its per-recording subdirectory goes
/// to the OS trash (the mechanism is platform-specific, so the deleter is
/// injected) and the saved per-file settings are forgotten.
/// </summary>
public sealed class RecordingDeleter
{
    private readonly Func<string, Task<Exception?>> _trash;

    /// <param name="trash">
    /// Moves <paramref name="path"/> to the trash; returns the failure or
    /// <see langword="null"/> on success.
    /// </param>
    public RecordingDeleter(Func<string, Task<Exception?>> trash) =>
        _trash = trash ?? throw new ArgumentNullException(nameof(trash));

    /// <summary>
    /// Deletes the recording <paramref name="recordingId"/>: moves its
    /// subdirectory <c>&lt;recordingsDir&gt;/&lt;recordingId&gt;</c> to the
    /// trash and drops its saved per-file settings. Returns the failure or
    /// <see langword="null"/> on success. A recording whose directory is gone
    /// already is deleted idempotently (its settings alone are dropped).
    /// </summary>
    public async Task<Exception?> DeleteAsync(string recordingsDir, string recordingId, string? baseDir = null)
    {
        if (string.IsNullOrEmpty(recordingId)
            || recordingId is "." or ".."
            || Path.GetFileName(recordingId) != recordingId)
        {
            // recording ids are plain directory names; anything else would
            // escape the recordings directory
            throw new ArgumentException("recording id must be a plain directory name", nameof(recordingId));
        }

        var dir = Recordings.RecordingDir(recordingsDir, recordingId);
        if (Directory.Exists(dir))
        {
            var error = await _trash(dir);
            if (error is not null)
            {
                return error; // keep the saved settings so the entry can be retried
            }
        }

        AppState.DeleteFileSettings(recordingId, baseDir);
        return null;
    }
}
