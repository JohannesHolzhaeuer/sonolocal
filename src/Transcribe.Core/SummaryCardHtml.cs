using System.Net;
using System.Text;

namespace Transcribe.Core;

/// <summary>
/// Renders a summary card as a self-contained HTML fragment (inline
/// <c>&lt;style&gt;</c>, no external resources, no scripts): the visual
/// export shown in the card image and shared with OneNote, where it is
/// imported as editable, formatted content.
/// </summary>
public static class SummaryCardHtml
{
    /// <summary>The fixed card width in pixels (the image is captured at this width).</summary>
    public const int Width = 1080;

    public static string Render(SummaryCard card)
    {
        var builder = new StringBuilder();
        builder.AppendLine("<style>");
        builder.AppendLine(Css);
        builder.AppendLine("</style>");

        if (card.Title.Length > 0)
        {
            builder.Append("<h1 class=\"title\">").Append(Esc(card.Title)).AppendLine("</h1>");
        }

        if (card.Subtitle is { Length: > 0 })
        {
            builder.Append("<div class=\"subtitle\">").Append(Esc(card.Subtitle)).AppendLine("</div>");
        }

        if (card.Tags.Count > 0)
        {
            builder.Append("<div class=\"tags\">");
            foreach (var tag in card.Tags)
            {
                builder.Append("<span class=\"tag\">").Append(Esc(tag)).Append("</span>");
            }

            builder.AppendLine("</div>");
        }

        if (card.Overview.Length > 0)
        {
            builder.Append("<p class=\"overview\">").Append(Esc(card.Overview)).AppendLine("</p>");
        }

        builder.Append("<div class=\"grid\">");
        foreach (var section in card.Sections)
        {
            builder.Append("<div class=\"panel ").Append(ClassName(section.Tone)).Append("\">");
            if (section.Heading.Length > 0)
            {
                builder.Append("<h2>");
                builder.Append(Icon(section.Tone)).Append(Esc(section.Heading));
                builder.AppendLine("</h2>");
            }

            if (section.Badges.Count > 0)
            {
                builder.Append("<div class=\"badges\">");
                foreach (var badge in section.Badges)
                {
                    builder.Append("<span class=\"badge\">").Append(Esc(badge)).Append("</span>");
                }

                builder.AppendLine("</div>");
            }

            if (section.Text.Length > 0)
            {
                builder.Append("<p>").Append(Esc(section.Text)).AppendLine("</p>");
            }

            foreach (var item in section.Items)
            {
                builder.Append("<div class=\"item\">");
                if (item.Heading.Length > 0)
                {
                    builder.Append("<h3>").Append(Esc(item.Heading)).Append("</h3>");
                }

                builder.Append("<p>").Append(Esc(item.Text)).Append("</p>");
                builder.AppendLine("</div>");
            }

            builder.AppendLine("</div>");
        }

        if (card.Stats.Count > 0)
        {
            builder.Append("<div class=\"panel neutral stats-panel\">");
            builder.Append("<div class=\"stats\">");
            foreach (var stat in card.Stats)
            {
                builder.Append("<div class=\"stat\">");
                builder.Append("<div class=\"value\">").Append(Esc(stat.Value)).Append("</div>");
                if (stat.Label.Length > 0)
                {
                    builder.Append("<div class=\"label\">").Append(Esc(stat.Label)).Append("</div>");
                }

                if (stat.Note is { Length: > 0 })
                {
                    builder.Append("<div class=\"note\">").Append(Esc(stat.Note)).Append("</div>");
                }

                builder.Append("</div>");
            }

            builder.Append("</div>");
            builder.AppendLine("</div>");
        }

        if (card.Tasks.Count > 0)
        {
            builder.Append("<div class=\"panel info tasks\">");
            foreach (var task in card.Tasks)
            {
                builder.Append("<div class=\"task\">");
                builder.Append("<div class=\"avatar\">").Append(Avatar(task.Assignee)).Append("</div>");
                builder.Append("<div class=\"task-body\">");
                if (task.Assignee.Length > 0)
                {
                    builder.Append("<div class=\"assignee\">").Append(Esc(task.Assignee)).Append("</div>");
                }

                builder.Append("<p>").Append(Esc(task.Text)).Append("</p>");
                builder.Append("</div>");
                builder.AppendLine("</div>");
            }

            builder.AppendLine("</div>");
        }

        if (card.NextSteps.Count > 0)
        {
            builder.Append("<div class=\"panel success next-steps\">");
            if (card.NextStepsHeading is { Length: > 0 } stepsHeading)
            {
                builder.Append("<h2><span class=\"icon\">&#10148;</span>") // arrow
                    .Append(Esc(stepsHeading)).AppendLine("</h2>");
            }

            builder.Append("<ol class=\"steps\">");
            foreach (var step in card.NextSteps)
            {
                builder.Append("<li>").Append(Esc(step.Text));
                if (step.Assignee.Length > 0)
                {
                    builder.Append(" <span class=\"who\">").Append(Esc(step.Assignee)).Append("</span>");
                }

                if (step.When is { Length: > 0 })
                {
                    builder.Append(" <span class=\"when\">").Append(Esc(step.When)).Append("</span>");
                }

                builder.AppendLine("</li>");
            }

            builder.AppendLine("</ol>");
            builder.AppendLine("</div>");
        }

        if (card.OpenPoints.Count > 0)
        {
            builder.Append("<div class=\"panel warn open-points\">");
            if (card.OpenPointsHeading is { Length: > 0 } openHeading)
            {
                builder.Append("<h2><span class=\"icon\">&#10067;</span>") // question mark
                    .Append(Esc(openHeading)).AppendLine("</h2>");
            }

            builder.Append("<ul class=\"open-points\">");
            foreach (var point in card.OpenPoints)
            {
                builder.Append("<li>").Append(Esc(point)).AppendLine("</li>");
            }

            builder.AppendLine("</ul>");
            builder.AppendLine("</div>");
        }

        builder.Append("</div>");
        return builder.ToString();
    }

    private static string ClassName(CardTone tone) =>
        tone switch
        {
            CardTone.Info => "info",
            CardTone.Warn => "warn",
            CardTone.Danger => "danger",
            CardTone.Success => "success",
            _ => "neutral",
        };

    private static string Icon(CardTone tone) =>
        tone switch
        {
            CardTone.Info => "<span class=\"icon\">&#9432;</span>", // circled i
            CardTone.Warn => "<span class=\"icon\">&#9888;</span>", // warning triangle
            CardTone.Danger => "<span class=\"icon\">&#9888;</span>",
            CardTone.Success => "<span class=\"icon\">&#10003;</span>", // check mark
            _ => "<span class=\"icon\">&#8226;</span>", // bullet
        };

    /// <summary>The avatar's content: the assignee's initial, or a bullet when there is no assignee.</summary>
    private static string Avatar(string assignee) =>
        assignee.Length > 0 ? Esc(char.ToUpperInvariant(assignee[0]).ToString()) : "&#8226;";

    private static string Esc(string text) => WebUtility.HtmlEncode(text);

    /// <summary>The card's stylesheet (fixed design, no external resources).</summary>
    private const string Css =
        // the body width mirrors Width (kept inlined: this must be a const expression)
        "* { box-sizing: border-box; }" +
        "body { margin: 0; padding: 28px; width: 1080px; background: #f3f5f9;" +
        "  font-family: 'Segoe UI', system-ui, sans-serif; color: #1f2430; }" +
        ".title { font-size: 30px; font-weight: 700; line-height: 1.2; margin: 0 0 6px; }" +
        ".subtitle { font-size: 14px; color: #5a6272; margin: 0 0 16px; }" +
        ".tags { display: flex; flex-wrap: wrap; gap: 6px; margin: 0 0 16px; }" +
        ".tag { font-size: 12px; padding: 3px 10px; border-radius: 10px; background: #e3e8f0; color: #3b4252; }" +
        ".overview { font-size: 15px; line-height: 1.55; margin: 0 0 16px; }" +
        ".grid { display: grid; grid-template-columns: 1fr 1fr; gap: 16px; align-items: start; }" +
        ".panel { border-radius: 12px; padding: 18px 20px; }" +
        ".panel h2 { font-size: 17px; font-weight: 600; margin: 0 0 10px; }" +
        ".panel h2 .icon { margin-right: 8px; }" +
        ".panel p { font-size: 13.5px; line-height: 1.55; margin: 0 0 10px; }" +
        ".neutral { background: #eef1f5; } .neutral h2 .icon { color: #4a5262; }" +
        ".info { background: #e9f1fb; } .info h2 .icon, .info .badge::before { color: #1d5fa8; }" +
        ".warn { background: #fcf3e3; } .warn h2 .icon, .warn .badge::before { color: #a8690f; }" +
        ".danger { background: #fbecec; } .danger h2 .icon, .danger .badge::before { color: #b3372f; }" +
        ".success { background: #e9f6ee; } .success h2 .icon, .success .badge::before { color: #1e7b3c; }" +
        ".badges { display: flex; flex-wrap: wrap; gap: 6px; margin-bottom: 10px; }" +
        ".badge { background: #ffffff; border-radius: 999px; padding: 3px 10px; font-size: 11.5px; font-weight: 600; color: #333846; }" +
        ".badge::before { content: '\\25CF'; font-size: 9px; margin-right: 5px; }" +
        ".item { background: #ffffff; border: 1px solid rgba(31, 36, 48, 0.08); border-radius: 8px; padding: 10px 12px; margin: 0 0 8px; }" +
        ".item h3 { font-size: 12.5px; font-weight: 600; margin: 0 0 4px; }" +
        ".item p { font-size: 12.5px; margin: 0; }" +
        ".stats-panel .stats { display: flex; flex-wrap: wrap; gap: 24px; }" +
        ".stat .value { font-size: 27px; font-weight: 700; line-height: 1.15; }" +
        ".stat .label { font-size: 12.5px; color: #454c5c; margin-top: 2px; }" +
        ".stat .note { font-size: 11.5px; color: #6a7180; margin-top: 2px; }" +
        ".task { display: flex; gap: 10px; align-items: flex-start; margin: 0 0 12px; }" +
        ".task:last-child { margin-bottom: 0; }" +
        ".avatar { flex: 0 0 auto; width: 26px; height: 26px; border-radius: 50%; background: #1f2430; color: #ffffff;" +
        "  display: flex; align-items: center; justify-content: center; font-size: 12px; font-weight: 600; }" +
        ".task-body .assignee { font-size: 12.5px; font-weight: 600; margin-bottom: 2px; }" +
        ".task-body p { font-size: 13px; margin: 0; }" +
        ".steps { margin: 0; padding-left: 22px; }" +
        ".steps li { font-size: 13.5px; line-height: 1.5; margin: 0 0 6px; }" +
        ".steps li:last-child { margin-bottom: 0; }" +
        ".when { display: inline-block; background: #ffffff; border-radius: 999px; padding: 1px 8px; font-size: 11px; font-weight: 600; color: #333846; }" +
        ".who { display: inline-block; background: #333846; border-radius: 999px; padding: 1px 8px; font-size: 11px; font-weight: 600; color: #ffffff; }" +
        ".open-points { margin: 0; padding-left: 22px; }" +
        ".open-points li { font-size: 13.5px; line-height: 1.5; margin: 0 0 6px; }" +
        ".open-points li:last-child { margin-bottom: 0; }";
}
