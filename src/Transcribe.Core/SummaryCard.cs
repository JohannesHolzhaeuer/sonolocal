using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Transcribe.Core;

/// <summary>The visual tone of a card section; the renderers map it to a color.</summary>
public enum CardTone
{
    Neutral,
    Info,
    Warn,
    Danger,
    Success,
}

/// <summary>One sub-entry inside a card section (a small inner box in the image).</summary>
public sealed record CardItem(string Heading, string Text);

/// <summary>A tinted section panel of the summary card.</summary>
public sealed record CardSection(
    string Heading,
    CardTone Tone,
    string Text,
    IReadOnlyList<string> Badges,
    IReadOnlyList<CardItem> Items);

/// <summary>A key figure (a big value and its short label, e.g. the grade requested).</summary>
public sealed record CardStat(string Value, string Label, string? Note);

/// <summary>An open task and who does it.</summary>
public sealed record CardTask(string Assignee, string Text);

/// <summary>A next step in the order things happen, with an optional time and the person responsible for it ("" when the transcript names none).</summary>
public sealed record CardStep(string Text, string? When, string Assignee = "");

/// <summary>
/// The structured summary card the LLM produces for a summary: a title, an
/// overview, tinted sections (with optional badges and inner items), key
/// figures, open tasks, the next steps (in order) and the open points. The
/// headings of the last two blocks come from the model in the transcript's
/// language. The card is the single source of truth for the derived
/// <c>summary.md</c>, the HTML export and the rendered card image.
/// </summary>
public sealed record SummaryCard(
    string Title,
    string? Subtitle,
    string Overview,
    IReadOnlyList<CardSection> Sections,
    IReadOnlyList<CardStat> Stats,
    IReadOnlyList<CardTask> Tasks,
    [property: JsonPropertyName("next_steps_heading")] string? NextStepsHeading,
    [property: JsonPropertyName("next_steps")] IReadOnlyList<CardStep> NextSteps,
    [property: JsonPropertyName("open_points_heading")] string? OpenPointsHeading,
    [property: JsonPropertyName("open_points")] IReadOnlyList<string> OpenPoints)
{
    /// <summary>
    /// The short tags of the recording (its topics, its kind and the people
    /// involved, see <see cref="SummaryCardPrompt.Schema"/>): the tags the
    /// recordings library shows, filters and searches by. Empty without any.
    /// </summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
}

/// <summary>
/// Parses the LLM's card JSON into a <see cref="SummaryCard"/>, tolerating the
/// drift small models show (markdown fences, unknown tones, oversized
/// arrays). Returns <see langword="null"/> when the text is not a card at
/// all (the caller then keeps the plain summary).
/// </summary>
public static class SummaryCardParser
{
    /// <summary>Maximum number of sections kept from the model output.</summary>
    public const int MaxSections = 6;

    /// <summary>Maximum number of key figures kept.</summary>
    public const int MaxStats = 6;

    /// <summary>Maximum number of tasks kept.</summary>
    public const int MaxTasks = 8;

    /// <summary>Maximum number of next steps kept.</summary>
    public const int MaxSteps = 8;

    /// <summary>Maximum number of open points kept.</summary>
    public const int MaxOpenPoints = 8;

    /// <summary>Maximum badges per section.</summary>
    public const int MaxBadges = 4;

    /// <summary>Maximum inner items per section.</summary>
    public const int MaxItems = 4;

    /// <summary>Longest string kept from the model output (defends against runaway generations).</summary>
    public const int MaxTextLength = 2000;

    /// <summary>Maximum number of tags kept.</summary>
    public const int MaxTags = 8;

    /// <summary>Longest tag kept (a tag is a keyword, not a sentence).</summary>
    public const int MaxTagLength = 40;

    public static SummaryCard? Parse(string raw) => Parse(raw, out _);

    /// <summary>
    /// Parses the LLM's card JSON (see <see cref="Parse(string)"/>);
    /// <paramref name="truncated"/> tells whether the generation was cut off
    /// (it ran out of tokens): a JSON that does not parse as it is is
    /// completed from its longest start that is complete (see <see
    /// cref="Complete"/>), so the card the model produced up to then is
    /// kept instead of nothing.
    /// </summary>
    public static SummaryCard? Parse(string raw, out bool truncated)
    {
        truncated = false;
        var text = Unfenced(raw);
        var parsed = ParseJson(text);
        if (parsed is null)
        {
            // the generation was cut off: the complete part of it
            parsed = Complete(text);
            if (parsed is null)
            {
                return null;
            }

            truncated = true;
        }

        var root = parsed.Value;
        var title = GetString(root, "title");
        var subtitle = GetString(root, "subtitle");
        var overview = GetString(root, "overview");
        var sections = GetSections(root);
        var stats = GetStats(root);
        var tasks = GetTasks(root);
        var nextSteps = GetSteps(root);
        var openPoints = GetStrings(root, "open_points", MaxOpenPoints);

        // a card without anything to show is not a card (the plain summary is kept)
        if (title is null && sections.Count == 0 && stats.Count == 0 && tasks.Count == 0
            && nextSteps.Count == 0 && openPoints.Count == 0)
        {
            return null;
        }

        return new SummaryCard(
            title ?? string.Empty,
            subtitle,
            overview ?? string.Empty,
            sections,
            stats,
            tasks,
            GetString(root, "next_steps_heading"),
            nextSteps,
            GetString(root, "open_points_heading"),
            openPoints)
        {
            Tags = GetTags(root),
        };
    }

    /// <summary>
    /// Whether the text looks like a card's JSON (it starts with a JSON
    /// object, with or without a markdown fence around it): the model answered
    /// in the requested format, so a text that looks like a card but does not
    /// parse even leniently was cut off before anything usable — the caller
    /// summarizes again instead of keeping it.
    /// </summary>
    public static bool IsJson(string raw) => Unfenced(raw).StartsWith('{');

    /// <summary>
    /// The model output without a markdown fence around the JSON. The opening
    /// fence (with an optional language tag) is dropped when a line break or
    /// the JSON's brace follows it, and so is the closing fence; a fence the
    /// model did not close ends with the text. A text that does not start
    /// with a fence is kept as it is.
    /// </summary>
    private static string Unfenced(string raw)
    {
        var text = raw.Trim();
        if (!text.StartsWith("```", StringComparison.Ordinal))
        {
            return text;
        }

        var start = 3;
        while (start < text.Length && char.IsLetterOrDigit(text[start]))
        {
            start++; // the language tag (json)
        }

        if (start >= text.Length || (text[start] != '\n' && text[start] != '{'))
        {
            return text;
        }

        var body = text[start] == '\n' ? start + 1 : start;
        var close = text.LastIndexOf("```", StringComparison.Ordinal);
        return (close > start ? text[body..close] : text[body..]).Trim();
    }

    /// <summary>
    /// The JSON object of the text (from its first <c>{</c> to its last
    /// <c>}</c> — a slice that parses is always an object, so no root kind
    /// check is needed), or <see langword="null"/> when there is none that
    /// parses.
    /// </summary>
    private static JsonElement? ParseJson(string text)
    {
        var first = text.IndexOf('{');
        var last = text.LastIndexOf('}');
        if (first < 0 || last <= first)
        {
            return null;
        }

        try
        {
            return JsonElement.Parse(text[first..(last + 1)]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The JSON object built from the longest start of the text that is
    /// complete once the containers the model left open are closed: for a
    /// generation that ran out of tokens, which stops anywhere — after a
    /// value, after a comma, inside a string, a number or a word. Every
    /// position after a complete value and after an opening bracket is a
    /// candidate (the comma of a list the model did not finish is dropped
    /// with the rest); the longest candidate that parses wins. The start
    /// right after the root brace is not a candidate: an empty object is no
    /// card. <see langword="null"/> when nothing of the text is complete.
    /// </summary>
    private static JsonElement? Complete(string text)
    {
        var first = text.IndexOf('{');
        if (first < 0)
        {
            return null;
        }

        // the end of a complete start and the containers to close after it,
        // innermost first; sorted by end as the scan moves forward
        var candidates = new List<(int End, string Closers)>();
        var open = new StringBuilder();
        var literalEnd = -1; // the end of the number/keyword in progress; -1 when there is none
        void Add(int end)
        {
            if (candidates.Count > 0 && candidates[^1].End >= end)
            {
                return;
            }

            var closers = new StringBuilder(open.Length);
            for (var j = open.Length - 1; j >= 0; j--)
            {
                closers.Append(open[j] == '{' ? '}' : ']');
            }

            candidates.Add((end, closers.ToString()));
        }

        for (var i = first; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '"':
                    // a string's braces and commas are content, not structure
                    var end = StringEnd(text, i + 1);
                    if (end < 0)
                    {
                        // the generation stopped inside the string: nothing after it
                        i = text.Length;
                        break;
                    }

                    i = end;
                    // a value, unless a colon follows (then it was a key)
                    var next = end + 1;
                    while (next < text.Length && char.IsWhiteSpace(text[next]))
                    {
                        next++;
                    }

                    if (next >= text.Length || text[next] != ':')
                    {
                        Add(end + 1);
                    }

                    literalEnd = -1;
                    break;
                case '{':
                case '[':
                    open.Append(c);
                    if (i > first)
                    {
                        Add(i + 1); // the empty container (not the root: an empty object is no card)
                    }

                    literalEnd = -1;
                    break;
                case '}':
                case ']':
                    if (open.Length > 0)
                    {
                        open.Length--;
                    }

                    Add(i + 1); // the finished container
                    literalEnd = -1;
                    break;
                case ',':
                    Add(i); // before the comma of a list the model did not finish
                    literalEnd = -1;
                    break;
                default:
                    if (char.IsLetterOrDigit(c) || c == '-' || c == '+' || c == '.')
                    {
                        // part of a number or a keyword (true, false, null)
                        literalEnd = i + 1;
                    }
                    else if (!char.IsWhiteSpace(c))
                    {
                        literalEnd = -1;
                    }

                    break;
            }
        }

        if (literalEnd >= 0)
        {
            Add(literalEnd); // the number/keyword at the end of the text
        }

        for (var k = candidates.Count - 1; k >= 0; k--)
        {
            var (end, closers) = candidates[k];
            if (ParseJson(text[first..end] + closers) is { } completed)
            {
                return completed;
            }
        }

        return null;
    }

    /// <summary>
    /// The index of the closing quote of the string that starts at <paramref
    /// name="start"/> (right after its opening quote), or -1 when the text
    /// ends inside it. Escaped quotes are content.
    /// </summary>
    private static int StringEnd(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                i++; // the escaped character is not a quote
            }
            else if (text[i] == '"')
            {
                return i;
            }
        }

        return -1;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>
    /// Serializes the card as the canonical <c>summary.json</c> content (the
    /// same field names and string tones the model produces, so the file
    /// round-trips through <see cref="Parse"/>).
    /// </summary>
    public static string ToJson(SummaryCard card) => JsonSerializer.Serialize(card, JsonOptions);

    private static string? GetString(JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!.Trim();
            if (text.Length > MaxTextLength)
            {
                text = text[..MaxTextLength];
            }

            return text.Length > 0 ? text : null;
        }

        return null;
    }

    private static List<string> GetStrings(JsonElement element, string name, int max)
    {
        var result = new List<string>();
        if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray().Take(max))
            {
                if (entry.ValueKind == JsonValueKind.String)
                {
                    var text = entry.GetString()!.Trim();
                    if (text.Length > 0)
                    {
                        result.Add(text.Length > MaxTextLength ? text[..MaxTextLength] : text);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The card's tags: the model's <c>tags</c> strings (trimmed, each cut to
    /// <see cref="MaxTagLength"/>, line breaks replaced by blanks), without a
    /// repeated tag (compared without case: the first spelling is kept), at
    /// most <see cref="MaxTags"/>.
    /// </summary>
    private static List<string> GetTags(JsonElement root)
    {
        var result = new List<string>();
        foreach (var tag in GetStrings(root, "tags", int.MaxValue))
        {
            var kept = (tag.Length > MaxTagLength ? tag[..MaxTagLength] : tag).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (result.Contains(kept, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(kept);
            if (result.Count == MaxTags)
            {
                break;
            }
        }

        return result;
    }

    private static CardTone GetTone(JsonElement element)
    {
        var name = GetString(element, "tone");
        return name is not null && Enum.TryParse<CardTone>(name, ignoreCase: true, out var tone)
            ? tone
            : CardTone.Neutral;
    }

    private static List<CardSection> GetSections(JsonElement root)
    {
        var result = new List<CardSection>();
        if (root.TryGetProperty("sections", out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray().Take(MaxSections))
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var heading = GetString(entry, "heading") ?? string.Empty;
                var text = GetString(entry, "text") ?? string.Empty;
                var badges = GetStrings(entry, "badges", MaxBadges);
                var items = GetItems(entry);
                if (heading.Length == 0 && text.Length == 0)
                {
                    continue;
                }

                result.Add(new CardSection(heading, GetTone(entry), text, badges, items));
            }
        }

        return result;
    }

    private static List<CardItem> GetItems(JsonElement section)
    {
        var result = new List<CardItem>();
        if (section.TryGetProperty("items", out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray().Take(MaxItems))
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var text = GetString(entry, "text");
                if (text is null)
                {
                    continue;
                }

                result.Add(new CardItem(GetString(entry, "heading") ?? string.Empty, text));
            }
        }

        return result;
    }

    private static List<CardStat> GetStats(JsonElement root)
    {
        var result = new List<CardStat>();
        if (root.TryGetProperty("stats", out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray().Take(MaxStats))
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var valueText = GetString(entry, "value");
                if (valueText is null)
                {
                    continue;
                }

                result.Add(new CardStat(valueText, GetString(entry, "label") ?? string.Empty, GetString(entry, "note")));
            }
        }

        return result;
    }

    private static List<CardTask> GetTasks(JsonElement root)
    {
        var result = new List<CardTask>();
        if (root.TryGetProperty("tasks", out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray().Take(MaxTasks))
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var text = GetString(entry, "text");
                if (text is null)
                {
                    continue;
                }

                result.Add(new CardTask(GetString(entry, "assignee") ?? string.Empty, text));
            }
        }

        return result;
    }

    private static List<CardStep> GetSteps(JsonElement root)
    {
        var result = new List<CardStep>();
        if (root.TryGetProperty("next_steps", out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray().Take(MaxSteps))
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var text = GetString(entry, "text");
                if (text is null)
                {
                    continue;
                }

                result.Add(new CardStep(text, GetString(entry, "when"), GetString(entry, "assignee") ?? ""));
            }
        }

        return result;
    }
}

/// <summary>Renders a summary card as the readable <c>summary.md</c> text.</summary>
public static class SummaryCardMarkdown
{
    public static string Render(SummaryCard card)
    {
        var builder = new StringBuilder();
        if (card.Title.Length > 0)
        {
            builder.Append("# ").AppendLine(card.Title);
        }

        if (card.Subtitle is { Length: > 0 })
        {
            builder.Append('*').Append(card.Subtitle).Append("*\n");
        }

        if (card.Tags.Count > 0)
        {
            builder.Append("Tags: ").Append(string.Join(" · ", card.Tags)).AppendLine();
        }

        if (card.Overview.Length > 0)
        {
            builder.AppendLine().AppendLine(card.Overview);
        }

        foreach (var section in card.Sections)
        {
            if (section.Heading.Length > 0)
            {
                builder.Append("## ").Append(section.Heading);
                if (section.Badges.Count > 0)
                {
                    builder.Append(" (").Append(string.Join(" · ", section.Badges)).Append(')');
                }

                builder.AppendLine();
            }

            if (section.Text.Length > 0)
            {
                builder.AppendLine(section.Text);
            }

            foreach (var item in section.Items)
            {
                if (item.Heading.Length > 0)
                {
                    builder.AppendLine().Append("**").Append(item.Heading).Append("**");
                }

                builder.AppendLine().AppendLine(item.Text);
            }
        }

        if (card.Stats.Count > 0)
        {
            builder.AppendLine("---");
            foreach (var stat in card.Stats)
            {
                builder.Append("- **").Append(stat.Value).Append("**");
                if (stat.Label.Length > 0)
                {
                    builder.Append(" — ").Append(stat.Label);
                }

                if (stat.Note is { Length: > 0 })
                {
                    builder.Append(" (").Append(stat.Note).Append(')');
                }

                builder.AppendLine();
            }
        }

        if (card.Tasks.Count > 0)
        {
            builder.AppendLine("---");
            foreach (var task in card.Tasks)
            {
                if (task.Assignee.Length > 0)
                {
                    builder.Append("- **").Append(task.Assignee).Append("**: ");
                }
                else
                {
                    builder.Append("- ");
                }

                builder.AppendLine(task.Text);
            }
        }

        if (card.NextSteps.Count > 0)
        {
            builder.AppendLine("---");
            if (card.NextStepsHeading is { Length: > 0 } stepsHeading)
            {
                builder.AppendLine(stepsHeading);
            }

            var number = 1;
            foreach (var step in card.NextSteps)
            {
                builder.Append(number++.ToString(CultureInfo.InvariantCulture)).Append(". ");
                if (step.Assignee.Length > 0)
                {
                    builder.Append("**").Append(step.Assignee).Append("**: ");
                }

                builder.Append(step.Text);
                if (step.When is { Length: > 0 })
                {
                    builder.Append(" (").Append(step.When).Append(')');
                }

                builder.AppendLine();
            }
        }

        if (card.OpenPoints.Count > 0)
        {
            builder.AppendLine("---");
            if (card.OpenPointsHeading is { Length: > 0 } openHeading)
            {
                builder.AppendLine(openHeading);
            }

            foreach (var point in card.OpenPoints)
            {
                builder.Append("- ").AppendLine(point);
            }
        }

        // markdown line endings stay LF regardless of the platform's AppendLine
        return builder.ToString().Replace("\r\n", "\n");
    }
}
