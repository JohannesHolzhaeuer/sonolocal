namespace Transcribe.Core;

/// <summary>
/// The prompt that asks the LLM for the structured summary card (see
/// <see cref="SummaryCard"/>): the fixed schema instructions plus the
/// caller's optional free-form instructions (e.g. a profile's summary
/// prompt), appended so the user's wishes stay visible to the model.
/// </summary>
public static class SummaryCardPrompt
{
    /// <summary>The fixed card schema instructions.</summary>
    public const string CardInstructions =
        "Write a summary card of the transcript below, as a single JSON object with this exact shape:\n" +
        "{\n" +
        "  \"title\": \"short title, max 10 words\",\n" +
        "  \"subtitle\": \"one sentence of context (omit when not needed)\",\n" +
        "  \"overview\": \"2 to 4 sentences overview\",\n" +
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
        "  \"tasks\": [ { \"assignee\": \"who does it\", \"text\": \"what to do\" } ]\n" +
        "}\n" +
        "Rules:\n" +
        "- Write the card in the same language as the transcript.\n" +
        "- Use 2 to 4 sections and pick the tone that fits the section (e.g. warn for a new problem, success for what is resolved).\n" +
        "- badges and items are short and optional (at most 3 of each); use at most 3 stats and at most 4 tasks.\n" +
        "- If the transcript has no figures, decisions or action items, omit the matching arrays.\n" +
        "- Do not invent facts that are not in the transcript.\n" +
        "- Output the pretty-printed JSON object only, without a heading, a preamble or a markdown code fence.";

    /// <summary>
    /// The card instructions, extended by the caller's optional free-form
    /// instructions when they are present and non-blank.
    /// </summary>
    public static string Build(string? instructions = null) =>
        string.IsNullOrWhiteSpace(instructions)
            ? CardInstructions
            : CardInstructions + "\n\nAdditional instructions:\n" + instructions.Trim();
}
