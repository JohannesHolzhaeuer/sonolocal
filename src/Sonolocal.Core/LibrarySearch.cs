namespace Sonolocal.Core;

/// <summary>
/// The search over the recordings library: the words of the search text match
/// a recording's title, file name and full text (see
/// <see cref="RecordingLibrary.FullText"/>); a word that starts with
/// <c>#</c> matches the recording's tags by the start of the tag (so
/// <c>#ruecken</c> finds <c>Rueckenschmerzen</c>), and the tags chosen in the
/// tag list match the same way. A recording matches when every word and
/// every tag matches and it is of the chosen day (if one is chosen);
/// comparisons ignore case.
/// </summary>
public static class LibrarySearch
{
    /// <summary>
    /// The recordings of <paramref name="entries"/> that match the search
    /// <paramref name="text"/> and the chosen <paramref name="tags"/> (see the
    /// class), in the order of the input. <paramref name="fullText"/> gives a
    /// recording's full text (<see langword="null"/>: none);
    /// <paramref name="finished"/> keeps the finished recordings when it is
    /// <see langword="true"/> and the others when it is <see
    /// langword="false"/>; <see langword="null"/> keeps both. <paramref
    /// name="day"/> keeps the recordings of that day (the day of <see
    /// cref="LibraryEntry.StartedAt"/>, the date the library tile shows);
    /// <see langword="null"/> keeps every day.
    /// </summary>
    public static IReadOnlyList<LibraryEntry> Apply(
        IReadOnlyList<LibraryEntry> entries,
        string text,
        IReadOnlyList<string>? tags = null,
        Func<LibraryEntry, string?>? fullText = null,
        bool? finished = null,
        DateOnly? day = null)
    {
        var (words, textTags) = Parse(text);
        var wantedTags = (tags ?? []).Concat(textTags).ToList();
        return entries
            .Where(entry => finished is null || entry.IsComplete == finished)
            .Where(entry => day is null || DateOnly.FromDateTime(entry.StartedAt) == day.Value)
            .Where(entry => wantedTags.All(wanted => entry.Tags.Any(tag => tag.StartsWith(wanted, StringComparison.OrdinalIgnoreCase))))
            .Where(entry => words.All(word => Contains(entry, word, fullText)))
            .ToList();
    }

    /// <summary>
    /// The words and the tag words (the <c>#</c> dropped) of a search text:
    /// the text split at white space; a part that starts with <c>#</c> and
    /// has more than the <c>#</c> is a tag word.
    /// </summary>
    public static (IReadOnlyList<string> Words, IReadOnlyList<string> Tags) Parse(string text)
    {
        var words = new List<string>();
        var tags = new List<string>();
        foreach (var part in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length > 1 && part[0] == '#')
            {
                tags.Add(part[1..]);
            }
            else
            {
                words.Add(part);
            }
        }

        return (words, tags);
    }

    /// <summary>
    /// The tags of the recordings with the number of recordings carrying each
    /// one, the most used first (ties by the tag, without case). Tags that
    /// differ only in case count as one (the first spelling is kept).
    /// </summary>
    public static IReadOnlyList<(string Tag, int Count)> TagCounts(IReadOnlyList<LibraryEntry> entries)
    {
        var counts = new Dictionary<string, (string Tag, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            foreach (var tag in entry.Tags)
            {
                counts[tag] = counts.TryGetValue(tag, out var found) ? (found.Tag, found.Count + 1) : (tag, 1);
            }
        }

        return counts.Values
            .OrderByDescending(pair => pair.Count)
            .ThenBy(pair => pair.Tag, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool Contains(LibraryEntry entry, string word, Func<LibraryEntry, string?>? fullText) =>
        entry.Title.Contains(word, StringComparison.OrdinalIgnoreCase)
        || entry.FileName.Contains(word, StringComparison.OrdinalIgnoreCase)
        || (fullText?.Invoke(entry) ?? "").Contains(word, StringComparison.OrdinalIgnoreCase);
}
