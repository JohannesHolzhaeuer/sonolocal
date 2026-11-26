namespace Transcribe.Core;

/// <summary>
/// Builds whisper's optional initial prompt (<c>--initial-prompt</c>) from the
/// user's recording type and dictionary. The prompt seeds whisper's decoder
/// state for the first segments (topic, style, vocabulary), so it is a nudge
/// - both fields stay optional, and with neither set no prompt is passed at
/// all (behavior identical to before).
/// </summary>
public static class WhisperPrompt
{
    /// <summary>
    /// The recording types the user can pick. <see cref="Phrase"/> is the
    /// sentence prepended to the prompt; <see langword="null"/> adds nothing.
    /// </summary>
    public sealed record RecordingType(string Value, string Name, string? Phrase);

    /// <summary>The pickable recording types (the first one is the default: no hint).</summary>
    public static readonly IReadOnlyList<RecordingType> Types =
    [
        new RecordingType("general", "General (no hint)", null),
        new RecordingType("doctor", "Doctor appointment", "This is a recording of a doctor appointment. "),
        new RecordingType("meeting", "Team meeting", "This is a recording of a team meeting. "),
        new RecordingType("interview", "Interview", "This is a recording of an interview. "),
        new RecordingType("lecture", "Lecture or presentation", "This is a recording of a lecture or presentation. "),
        new RecordingType("phone", "Phone call", "This is a recording of a phone call. "),
    ];

    /// <summary>How many dictionary terms go into the prompt (keeps it short; whisper truncates it anyway).</summary>
    public const int MaxTerms = 30;

    /// <summary>
    /// The initial prompt for one transcription, or <see langword="null"/> when
    /// the user set nothing: the type sentence plus the dictionary terms
    /// (comma- or semicolon-separated, trimmed, de-duplicated case-insensitively,
    /// capped at <see cref="MaxTerms"/>).
    /// </summary>
    public static string? Build(string? typeValue, string? dictionary)
    {
        var phrase = Types.FirstOrDefault(t => t.Value == typeValue)?.Phrase;
        var terms = Terms(dictionary);
        if (phrase is null && terms.Count == 0)
        {
            return null;
        }

        var prompt = phrase ?? "";
        if (terms.Count > 0)
        {
            prompt += "Frequently used terms: " + string.Join(", ", terms) + ".";
        }

        return prompt;
    }

    private static List<string> Terms(string? dictionary)
    {
        var terms = new List<string>();
        if (dictionary is null)
        {
            return terms;
        }

        foreach (var raw in dictionary.Split(',', ';'))
        {
            var term = raw.Trim();
            if (term.Length > 0 && terms.Contains(term, StringComparer.OrdinalIgnoreCase) is false)
            {
                terms.Add(term);
                if (terms.Count == MaxTerms)
                {
                    break;
                }
            }
        }

        return terms;
    }
}
