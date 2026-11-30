namespace Transcribe.Core;

/// <summary>
/// The speaker naming (in the dialog after attribution, before summarization,
/// or when editing names after a run): the names to offer for a speaker.
/// </summary>
public static class SpeakerNaming
{
    /// <summary>
    /// The name options of the naming dialog's dropdown for one speaker: the
    /// profile's name pool first, then the names the recording already has
    /// that are not in the pool (so a name picked in an earlier session is
    /// offered again). Duplicates (ignoring case) collapse to the first
    /// occurrence, blanks are dropped, and every name is trimmed.
    /// </summary>
    /// <param name="pool">The profile's pool of speaker names (see <see cref="Profile.Speakers"/>).</param>
    /// <param name="saved">The names the recording already has (raw diarization id → name).</param>
    public static IReadOnlyList<string> Options(IReadOnlyList<string>? pool, IReadOnlyDictionary<string, string>? saved)
    {
        var options = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? name)
        {
            var trimmed = name?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) is false && seen.Add(trimmed!))
            {
                options.Add(trimmed!);
            }
        }

        if (pool is not null)
        {
            foreach (var name in pool)
            {
                Add(name);
            }
        }

        if (saved is not null)
        {
            foreach (var name in saved.Values)
            {
                Add(name);
            }
        }

        return options;
    }
}
