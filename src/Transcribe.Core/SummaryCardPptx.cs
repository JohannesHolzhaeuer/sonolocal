using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace Transcribe.Core;

/// <summary>
/// Renders a summary card as an editable PowerPoint slide: native shapes
/// (rounded rectangles with text, text boxes) on a 16:9 slide, so every
/// element stays changeable in PowerPoint. The package is written directly
/// (OOXML parts in a zip) - no Office interop, no picture.
/// </summary>
public static class SummaryCardPptx
{
    /// <summary>One inch in EMU (English Metric Units, the OOXML length unit).</summary>
    private const long EmuPerInch = 914400;

    /// <summary>The slide width (16:9): 13.333 in.</summary>
    public const int SlideWidthEmu = 12192000;

    /// <summary>The slide height (16:9): 7.5 in.</summary>
    public const int SlideHeightEmu = 6858000;

    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    /// <summary>Renders the card as a .pptx package (the bytes of the file).</summary>
    public static byte[] Render(SummaryCard card)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddText(zip, "[Content_Types].xml", SummaryCardPptxParts.ContentTypes);
            AddText(zip, "_rels/.rels", SummaryCardPptxParts.PackageRels);
            AddText(zip, "ppt/presentation.xml", SummaryCardPptxParts.PresentationXml);
            AddText(zip, "ppt/_rels/presentation.xml.rels", SummaryCardPptxParts.PresentationRels);
            AddText(zip, "ppt/slideMasters/slideMaster1.xml", SummaryCardPptxParts.SlideMasterXml);
            AddText(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels", SummaryCardPptxParts.SlideMasterRels);
            AddText(zip, "ppt/slideLayouts/slideLayout1.xml", SummaryCardPptxParts.SlideLayoutXml);
            AddText(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", SummaryCardPptxParts.SlideLayoutRels);
            AddText(zip, "ppt/theme/theme1.xml", SummaryCardPptxParts.ThemeXml);
            AddText(zip, "ppt/slides/slide1.xml", SlideXml(card).ToString());
            AddText(zip, "ppt/slides/_rels/slide1.xml.rels", SummaryCardPptxParts.SlideRels);
        }

        return stream.ToArray();
    }

    private static void AddText(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    // ---- the slide layout (EMU) -------------------------------------------------------------

    private const long Margin = 457200;            // 0.5 in
    private const long TitleY = 320040;            // 0.35 in
    private const long SubtitleY = 1005840;        // 1.1 in
    private const long OverviewY = 1371600;         // 1.5 in
    private const long SectionsY = 2057400;         // 2.25 in
    private const long SectionsHeight = 2560320;    // 2.8 in
    private const long BlocksHeight = 1463040;      // 1.6 in
    private const long Gap = 137160;                // 0.15 in

    private static long ContentWidth => SlideWidthEmu - 2 * Margin;

    private static long BlocksY => SlideHeightEmu - Margin - BlocksHeight;

    private static XElement SlideXml(SummaryCard card)
    {
        var shapes = new List<XElement>();
        var id = 2;
        long NextId() => id++;

        // the title block
        if (card.Title.Length > 0)
        {
            shapes.Add(TextBox(NextId(), Margin, TitleY, ContentWidth, 685800, Paragraph(card.Title, 2800, true)));
        }

        if (card.Subtitle is { Length: > 0 })
        {
            shapes.Add(TextBox(NextId(), Margin, SubtitleY, ContentWidth, 365760, Paragraph(card.Subtitle, 1400, false, "5A6272")));
        }

        if (card.Overview.Length > 0)
        {
            shapes.Add(TextBox(NextId(), Margin, OverviewY, ContentWidth, 594360, Paragraph(card.Overview, 1300, false)));
        }

        // the sections: two columns, stacked in order of appearance
        var sections = card.Sections;
        if (sections.Count > 0)
        {
            const int columns = 2;
            var rows = (sections.Count + columns - 1) / columns;
            var columnWidth = (ContentWidth - Gap) / columns;
            var rowHeight = SectionsHeight / rows;
            for (var i = 0; i < sections.Count; i++)
            {
                var column = i % columns;
                var row = i / columns;
                shapes.Add(RoundedRect(
                    NextId(),
                    Margin + column * (columnWidth + Gap),
                    SectionsY + row * (rowHeight + Gap),
                    columnWidth,
                    rowHeight - (rows > 1 ? Gap : 0),
                    Tone(card.Sections[i].Tone),
                    SectionParagraphs(card.Sections[i])));
            }
        }

        // the list blocks share the bottom zone; their positions are set once the count is known
        var blocks = new List<XElement>();
        if (card.Stats.Count > 0)
        {
            blocks.Add(RoundedRect(NextId(), 0, 0, 1, 1, Tone(CardTone.Neutral), StatsParagraphs(card.Stats)));
        }

        if (card.Tasks.Count > 0)
        {
            blocks.Add(RoundedRect(NextId(), 0, 0, 1, 1, Tone(CardTone.Info), TasksParagraphs(card.Tasks)));
        }

        if (card.NextSteps.Count > 0)
        {
            blocks.Add(RoundedRect(NextId(), 0, 0, 1, 1, Tone(CardTone.Success), StepsParagraphs(card.NextStepsHeading, card.NextSteps)));
        }

        if (card.OpenPoints.Count > 0)
        {
            blocks.Add(RoundedRect(NextId(), 0, 0, 1, 1, Tone(CardTone.Warn), PointsParagraphs(card.OpenPointsHeading, card.OpenPoints)));
        }

        var blockWidth = blocks.Count > 0 ? (ContentWidth - (blocks.Count - 1) * Gap) / blocks.Count : 0;
        for (var i = 0; i < blocks.Count; i++)
        {
            var xfrm = blocks[i].Element(P + "spPr")!.Element(A + "xfrm")!;
            xfrm.Element(A + "off")!.SetAttributeValue("x", Margin + i * (blockWidth + Gap));
            xfrm.Element(A + "off")!.SetAttributeValue("y", BlocksY);
            xfrm.Element(A + "ext")!.SetAttributeValue("cx", blockWidth);
            xfrm.Element(A + "ext")!.SetAttributeValue("cy", BlocksHeight);
            shapes.Add(blocks[i]);
        }

        return new XElement(P + "sld",
            new XAttribute(XNamespace.Xmlns + "a", A),
            new XAttribute(XNamespace.Xmlns + "r", R),
            new XAttribute(XNamespace.Xmlns + "p", P),
            new XElement(P + "cSld",
                new XElement(P + "spTree",
                    new XElement(P + "nvGrpSpPr",
                        new XElement(P + "cNvPr", new XAttribute("id", "1"), new XAttribute("name", "")),
                        new XElement(P + "cNvGrpSpPr"),
                        new XElement(P + "nvPr")),
                    new XElement(P + "grpSpPr",
                        new XElement(A + "xfrm",
                            new XElement(A + "off", new XAttribute("x", "0"), new XAttribute("y", "0")),
                            new XElement(A + "ext", new XAttribute("cx", "0"), new XAttribute("cy", "0")),
                            new XElement(A + "chOff", new XAttribute("x", "0"), new XAttribute("y", "0")),
                            new XElement(A + "chExt", new XAttribute("cx", "0"), new XAttribute("cy", "0")))),
                    shapes)));
    }

    private static XElement TextBox(long id, long x, long y, long cx, long cy, XElement paragraph) =>
        Shape(id, "TextBox", textBox: true, "rect", fill: null, x, y, cx, cy, [paragraph]);

    private static XElement RoundedRect(long id, long x, long y, long cx, long cy, string fill, XElement[] paragraphs) =>
        Shape(id, "Card", textBox: false, "roundRect", fill, x, y, cx, cy, paragraphs);

    private static XElement Shape(long id, string name, bool textBox, string geometry, string? fill, long x, long y, long cx, long cy, XElement[] paragraphs)
    {
        var spPr = new XElement(P + "spPr",
            new XElement(A + "xfrm",
                new XElement(A + "off", new XAttribute("x", x), new XAttribute("y", y)),
                new XElement(A + "ext", new XAttribute("cx", cx), new XAttribute("cy", cy))),
            new XElement(A + "prstGeom", new XAttribute("prst", geometry), new XElement(A + "avLst")),
            fill is null
                ? new XElement(A + "noFill")
                : new XElement(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", fill))),
            new XElement(A + "ln", new XElement(A + "noFill")));
        var txBody = new XElement(P + "txBody",
            new XElement(A + "bodyPr",
                new XAttribute("wrap", "square"), new XAttribute("anchor", "t"),
                new XAttribute("lIns", "137160"), new XAttribute("tIns", "91440"),
                new XAttribute("rIns", "137160"), new XAttribute("bIns", "91440")),
            new XElement(A + "lstStyle"),
            paragraphs);
        return new XElement(P + "sp",
            new XElement(P + "nvSpPr",
                new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", name)),
                new XElement(P + "cNvSpPr", textBox ? new XAttribute("txBox", "1") : null),
                new XElement(P + "nvPr")),
            spPr,
            txBody);
    }

    // ---- text -------------------------------------------------------------------------------

    private static XElement Paragraph(string text, int size, bool bold, string? color = null) =>
        new(A + "p", Run(text, size, bold, color));

    private static XElement Run(string text, int size, bool bold, string? color = null) =>
        new(A + "r",
            new XElement(A + "rPr",
                new XAttribute("lang", "en-US"), new XAttribute("sz", size),
                new XAttribute("b", bold ? "1" : "0"), new XAttribute("i", "0"),
                new XElement(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", color ?? "1F2430"))),
                new XElement(A + "latin", new XAttribute("typeface", "Segoe UI"))),
            new XElement(A + "t", text));

    private static XElement[] SectionParagraphs(CardSection section)
    {
        var paragraphs = new List<XElement>();
        if (section.Heading.Length > 0)
        {
            paragraphs.Add(Paragraph(section.Heading, 1400, true, ToneAccent(section.Tone)));
        }

        if (section.Badges.Count > 0)
        {
            paragraphs.Add(Paragraph(string.Join("  •  ", section.Badges), 1000, false, "5A6272"));
        }

        if (section.Text.Length > 0)
        {
            paragraphs.Add(Paragraph(section.Text, 1100, false));
        }

        foreach (var item in section.Items)
        {
            paragraphs.Add(item.Heading.Length > 0
                ? new(A + "p", Run(item.Heading, 1100, true), Run(": " + item.Text, 1100, false))
                : Paragraph(item.Text, 1100, false));
        }

        return [.. paragraphs];
    }

    private static XElement[] StatsParagraphs(IReadOnlyList<CardStat> stats) =>
        [.. stats.SelectMany(stat => new[]
        {
            Paragraph(stat.Value, 2400, true),
            Paragraph(stat.Note is { Length: > 0 } note ? $"{stat.Label} ({note})" : stat.Label, 1000, false, "5A6272"),
        })];

    private static XElement[] TasksParagraphs(IReadOnlyList<CardTask> tasks) =>
        [.. tasks.Select(task => task.Assignee.Length > 0
            ? new XElement(A + "p", Run(task.Assignee, 1100, true), Run(": " + task.Text, 1100, false))
            : Paragraph(task.Text, 1100, false))];

    private static XElement[] StepsParagraphs(string? heading, IReadOnlyList<CardStep> steps)
    {
        var paragraphs = HeadingParagraphs(heading, CardTone.Success);
        paragraphs.AddRange(steps.Select((step, index) =>
        {
            var runs = new List<XElement>();
            if (step.Assignee.Length > 0)
            {
                runs.Add(Run($"{index + 1}. ", 1100, false));
                runs.Add(Run(step.Assignee + ": ", 1100, true));
                runs.Add(Run(step.Text, 1100, false));
            }
            else
            {
                runs.Add(Run($"{index + 1}. {step.Text}", 1100, false));
            }
            if (step.When is { Length: > 0 } when)
            {
                runs.Add(Run($" ({when})", 1000, false, "5A6272"));
            }

            return new XElement(A + "p", runs);
        }));
        return [.. paragraphs];
    }

    private static XElement[] PointsParagraphs(string? heading, IReadOnlyList<string> points)
    {
        var paragraphs = HeadingParagraphs(heading, CardTone.Warn);
        paragraphs.AddRange(points.Select(point => Paragraph("• " + point, 1100, false)));
        return [.. paragraphs];
    }

    /// <summary>The heading of a list block (the card's own, in the block's accent color); empty without one.</summary>
    private static List<XElement> HeadingParagraphs(string? heading, CardTone tone)
    {
        var paragraphs = new List<XElement>();
        if (heading is { Length: > 0 })
        {
            paragraphs.Add(Paragraph(heading, 1400, true, ToneAccent(tone)));
        }

        return paragraphs;
    }

    // ---- colors (mirror the HTML card) ------------------------------------------------------

    /// <summary>The panel fill of a tone.</summary>
    private static string Tone(CardTone tone) =>
        tone switch
        {
            CardTone.Info => "E9F1FB",
            CardTone.Warn => "FCF3E3",
            CardTone.Danger => "FBECEC",
            CardTone.Success => "E9F6EE",
            _ => "EEF1F5",
        };

    /// <summary>The accent (heading) color of a tone.</summary>
    private static string ToneAccent(CardTone tone) =>
        tone switch
        {
            CardTone.Info => "1D5FA8",
            CardTone.Warn => "A8690F",
            CardTone.Danger => "B3372F",
            CardTone.Success => "1E7B3C",
            _ => "4A5262",
        };
}
