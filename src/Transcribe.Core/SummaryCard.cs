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

/// <summary>A next step in the order things happen, with an optional time.</summary>
public sealed record CardStep(string Text, string? When);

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
    [property: JsonPropertyName("open_points")] IReadOnlyList<string> OpenPoints);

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

    public static SummaryCard? Parse(string raw)
    {
        var text = raw.Trim();

        // the model may wrap the JSON in a markdown fence despite the instruction
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var open = text.IndexOf('\n');
            var close = text.LastIndexOf("```", StringComparison.Ordinal);
            if (open >= 0 && close > open)
            {
                text = text[(open + 1)..close].Trim();
            }
        }

        var first = text.IndexOf('{');
        var last = text.LastIndexOf('}');
        if (first < 0 || last <= first)
        {
            return null;
        }

        JsonElement root;
        try
        {
            root = JsonElement.Parse(text[first..(last + 1)]);
        }
        catch (JsonException)
        {
            return null;
        }

        // A slice from the first `{` to the last `}` that parses is always an
        // object, so no root kind check is needed.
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
            openPoints);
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

                result.Add(new CardStep(text, GetString(entry, "when")));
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
                builder.Append(number++.ToString(CultureInfo.InvariantCulture)).Append(". ").Append(step.Text);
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
