using System.Globalization;

namespace Transcribe.Core;

/// <summary>
/// The prompt that asks the LLM for the structured summary card (see
/// <see cref="SummaryCard"/>): the fixed schema instructions (in the card's
/// language, see <see cref="LanguageName"/>) plus the caller's optional
/// free-form instructions (e.g. a profile's summary prompt), appended so the
/// user's wishes stay visible to the model.
/// </summary>
public static class SummaryCardPrompt
{
    /// <summary>
    /// The fixed card schema instructions for a card in the transcript's
    /// language (the wording every card had before the summary language
    /// setting); <see cref="Schema"/> builds it for a chosen language.
    /// </summary>
    public static string CardInstructions => Schema(null);

    /// <summary>
    /// The fixed card schema instructions. The first line names the five things
    /// the card does - summarize, name the speakers, list the important points,
    /// the todos and the open questions - and the fields below are where each
    /// of them goes. <paramref name="language"/> is the name of the language
    /// the card is written in (<see langword="null"/>: the transcript's
    /// language).
    /// </summary>
    public static string Schema(string? language)
    {
        var inLanguage = language is null ? "the transcript's language" : language;
        return
            "Summarize the transcript below as a summary card: name the speakers, list the important points, " +
            "list the todos and list the open questions. Write the card as a single JSON object with this exact shape:\n" +
            "{\n" +
            "  \"title\": \"short title, max 10 words\",\n" +
            "  \"subtitle\": \"one sentence of context (omit when not needed)\",\n" +
            "  \"tags\": [\"3 to 6 short tags: the topic, the kind of recording and the people involved (one to three words each)\"],\n" +
            "  \"overview\": \"2 to 4 sentences summarizing the recording; name everyone who speaks in it (use the names the transcript uses)\",\n" +
            "  \"sections\": [\n" +
            "    {\n" +
            "      \"heading\": \"short section heading\",\n" +
            "      \"tone\": \"info | warn | danger | success | neutral\",\n" +
            "      \"text\": \"2 to 5 sentences about this section\",\n" +
            "      \"badges\": [\"status badge, max 8 words\"],\n" +
            "      \"items\": [ { \"heading\": \"short heading\", \"text\": \"1 to 3 sentences\" } ]\n" +
            "    }\n" +
            "  ],\n" +
            "  \"stats\": [ { \"value\": \"big figure, e.g. a number or a grade\", \"label\": \"short label\", \"note\": \"optional note\" } ],\n" +
            "  \"tasks\": [ { \"assignee\": \"who does it\", \"text\": \"what to do\" } ],\n" +
            "  \"next_steps_heading\": \"short heading for the next steps, in " + inLanguage + "\",\n" +
            "  \"next_steps\": [ { \"text\": \"the next step\", \"when\": \"optional time or condition\", \"assignee\": \"who is responsible for it (a name as the transcript uses it, or an empty string)\" } ],\n" +
            "  \"open_points_heading\": \"short heading for the open points, in " + inLanguage + "\",\n" +
            "  \"open_points\": [ \"an open question or an unresolved point\" ]\n" +
            "}\n" +
            "Rules:\n" +
            "- Write the card in " + inLanguage + " (including the two headings).\n" +
            "- The overview summarizes the recording and names everyone who speaks; the sections list the important points; " +
            "tasks lists the todos (who does what); open_points lists the open questions.\n" +
            "- Use 2 to 4 sections and pick the tone that fits the section (e.g. warn for a new problem, success for what is resolved).\n" +
            "- badges and items are short and optional (at most 3 of each); use at most 3 stats and at most 4 tasks.\n" +
            "- tags name what the recording is about, what kind of recording it is and who takes part: 3 to 6 tags of one to three words each, in " + inLanguage + ".\n" +
            "- next_steps lists what happens next, in order (at most 4); open_points lists what is still open or undecided (at most 4).\n" +
            "- tasks name who does what; next_steps name what happens when and who is responsible for it (an empty assignee when the transcript names nobody). Keep each entry to one sentence.\n" +
            "- If the transcript has no figures, decisions, action items, next steps or open points, omit the matching arrays.\n" +
            "- Do not invent facts that are not in the transcript.\n" +
            "- Output the pretty-printed JSON object only, without a heading, a preamble or a markdown code fence.";
    }

    /// <summary>
    /// The card instructions, extended by the caller's optional free-form
    /// instructions when they are present and non-blank. <paramref
    /// name="language"/> is the language the card is written in (<see
    /// langword="null"/>: the transcript's language).
    /// </summary>
    public static string Build(string? instructions = null, string? language = null) =>
        string.IsNullOrWhiteSpace(instructions)
            ? Schema(language)
            : Schema(language) + "\n\nAdditional instructions:\n" + instructions.Trim();

    /// <summary>
    /// The language name the card is written in for the saved summary language
    /// setting: an empty setting (the default) means the operating system's
    /// language (<paramref name="uiCulture"/>), a language code of the catalog
    /// (<see cref="Models.Languages"/>) that language. <c>auto</c>, a code the
    /// catalog does not know and an operating system without a language (the
    /// invariant culture) give <see langword="null"/>: the transcript's
    /// language.
    /// </summary>
    public static string? LanguageName(string? setting, CultureInfo uiCulture)
    {
        if (setting != "auto" && Models.Languages.FirstOrDefault(l => l.Code == setting) is { } chosen)
        {
            return chosen.Name;
        }

        // the default: the operating system's language (its neutral culture, without the region);
        // the invariant culture has no name and no language: the transcript's language then
        var os = uiCulture.IsNeutralCulture ? uiCulture : uiCulture.Parent;
        return Models.Languages.FirstOrDefault(l => l.Code == os.Name)?.Name
            ?? (os.Name.Length > 0 ? os.NativeName : null);
    }
}
