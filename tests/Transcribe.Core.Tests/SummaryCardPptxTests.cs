using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class SummaryCardPptxTests
{
    private static readonly SummaryCard FullCard = new(
        "Arztgespräch",
        "Interdisziplinärer Abgleich",
        "Die Übersicht des Gesprächs.",
        [new CardSection("Schmerztherapie", CardTone.Info, "Details zur Therapie.", ["Chronifizierung begonnen"],
            [new CardItem("Medikamente", "Dosierung angepasst.")])],
        [new CardStat("3", "Pflegegrad", "Empfehlung Hamburg")],
        [new CardTask("Behandlungsteam", "Blutentnahme durchführen")],
        "Nächste Schritte",
        [new CardStep("Blutabnahme im Labor", "diese Woche"), new CardStep("Kontrolle der Werte", null)],
        "Offene Punkte",
        ["Termin für Physiotherapie", "Rezept einlösen"]);

    [Fact]
    public void Render_WritesAValidPackageWithEveryPart()
    {
        using var stream = new MemoryStream(SummaryCardPptx.Render(FullCard));
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        var names = zip.Entries.Select(e => e.FullName).ToList();
        foreach (var part in new[]
        {
            "[Content_Types].xml", "_rels/.rels", "ppt/presentation.xml", "ppt/_rels/presentation.xml.rels",
            "ppt/slideMasters/slideMaster1.xml", "ppt/slideMasters/_rels/slideMaster1.xml.rels",
            "ppt/slideLayouts/slideLayout1.xml", "ppt/slideLayouts/_rels/slideLayout1.xml.rels",
            "ppt/theme/theme1.xml", "ppt/slides/slide1.xml", "ppt/slides/_rels/slide1.xml.rels",
        })
        {
            Assert.Contains(part, names);
        }

        // every part is well-formed XML
        foreach (var entry in zip.Entries)
        {
            using var reader = entry.Open();
            var document = XDocument.Load(reader);
            Assert.NotNull(document.Root);
        }
    }

    [Fact]
    public void Render_PutsEveryPartOfTheCardOnTheSlideAsText()
    {
        var slide = LoadSlide(FullCard);
        var text = string.Join("\n", slide.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));

        Assert.Contains("Arztgespräch", text);
        Assert.Contains("Interdisziplinärer Abgleich", text);
        Assert.Contains("Die Übersicht des Gesprächs.", text);
        Assert.Contains("Schmerztherapie", text);
        Assert.Contains("Chronifizierung begonnen", text);
        Assert.Contains("Medikamente", text);
        Assert.Contains("Dosierung angepasst.", text);
        Assert.Contains("3", text);
        Assert.Contains("Pflegegrad (Empfehlung Hamburg)", text);
        Assert.Contains("Behandlungsteam", text);
        Assert.Contains("Blutentnahme durchführen", text);
        Assert.Contains("1. Blutabnahme im Labor", text);
        Assert.Contains("(diese Woche)", text);
        Assert.Contains("2. Kontrolle der Werte", text);
        Assert.Contains("Nächste Schritte", text);
        Assert.Contains("• Termin für Physiotherapie", text);
        Assert.Contains("• Rezept einlösen", text);
        Assert.Contains("Offene Punkte", text);
    }

    [Fact]
    public void Render_NamesThePersonResponsibleForANextStep()
    {
        var slide = LoadSlide(new SummaryCard(
            "Arztgespräch", null, "", [],
            [], [],
            "Nächste Schritte",
            [new CardStep("Blutabnahme im Labor", "diese Woche", "Labor"), new CardStep("Kontrolle der Werte", null)],
            null, []));

        // the person in charge comes before the step (bold), the step alone when nobody is named
        var runs = slide.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value).ToList();
        Assert.Contains("1. ", runs);
        Assert.Contains("Labor: ", runs);
        Assert.Contains("Blutabnahme im Labor", runs);
        Assert.Contains("2. Kontrolle der Werte", runs);
    }

    [Fact]
    public void Render_ShapesThePanelsAfterTheCardTones()
    {
        var slide = LoadSlide(FullCard);
        var fills = slide.Descendants()
            .Where(e => e.Name.LocalName == "srgbClr" && e.Parent?.Name.LocalName == "solidFill")
            .Select(e => e.Attribute("val")!.Value)
            .ToList();

        Assert.Contains("E9F1FB", fills); // the info section panel
        Assert.Contains("EEF1F5", fills); // the stats panel
        Assert.Contains("1D5FA8", fills); // the info heading accent
    }

    [Theory]
    [InlineData(CardTone.Neutral, "EEF1F5", "4A5262")]
    [InlineData(CardTone.Info, "E9F1FB", "1D5FA8")]
    [InlineData(CardTone.Warn, "FCF3E3", "A8690F")]
    [InlineData(CardTone.Danger, "FBECEC", "B3372F")]
    [InlineData(CardTone.Success, "E9F6EE", "1E7B3C")]
    public void Render_MapsEveryToneToItsFillAndAccent(CardTone tone, string fill, string accent)
    {
        var slide = LoadSlide(new SummaryCard("t", null, "",
            [new CardSection("h", tone, "x", [], [])], [], [], null, [], null, []));

        var colors = slide.Descendants()
            .Where(e => e.Name.LocalName == "srgbClr")
            .Select(e => e.Attribute("val")!.Value)
            .ToList();

        Assert.Contains(fill, colors);  // the panel fill
        Assert.Contains(accent, colors); // the heading accent
    }

    [Fact]
    public void Render_OmitsTheOptionalNotesAndAssignees()
    {
        var slide = LoadSlide(new SummaryCard("t", null, "", [],
            [new CardStat("1", "Label", null), new CardStat("2", "Other", "")],
            [new CardTask("", "orphan task")],
            null, [], null, []));

        var text = string.Join("\n", slide.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
        Assert.Contains("Label", text);
        Assert.Contains("Other", text);
        Assert.DoesNotContain("()", text); // no empty note in brackets
        Assert.Contains("orphan task", text);
    }

    [Fact]
    public void Render_StacksMoreThanTwoSectionsInRowsAndOmitsEmptyItemHeadings()
    {
        var slide = LoadSlide(new SummaryCard("t", null, "",
            [
                new CardSection("a", CardTone.Neutral, "1", [], []),
                new CardSection("b", CardTone.Neutral, "2", [], []),
                new CardSection("c", CardTone.Neutral, "3", [], [new CardItem("", "no heading")]),
            ],
            [], [], null, [], null, []));

        // the third section starts the second row: its y is below the first row
        var cards = slide.Descendants()
            .Where(e => e.Name.LocalName == "sp" && (string?)e.Element(P + "nvSpPr")!.Element(P + "cNvPr")!.Attribute("name") == "Card")
            .Select(e => long.Parse(e.Element(P + "spPr")!.Element(A + "xfrm")!.Element(A + "off")!.Attribute("y")!.Value, CultureInfo.InvariantCulture))
            .ToList();
        Assert.Equal(3, cards.Count);
        Assert.True(cards[2] > cards[0]);

        var text = string.Join("\n", slide.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
        Assert.Contains("no heading", text);
        Assert.DoesNotContain(": no heading", text); // no leading colon without a heading
    }

    [Fact]
    public void Render_WithoutListsLaysOutOnlyWhatExists()
    {
        var slide = LoadSlide(new SummaryCard("t", null, "", [], [], [], null, [], null, []));

        var cards = slide.Descendants().Count(e => e.Name.LocalName == "sp" && (string?)e.Element(P + "nvSpPr")!.Element(P + "cNvPr")!.Attribute("name") == "Card");
        Assert.Equal(0, cards); // no sections, no list blocks
        Assert.Single(slide.Descendants(), e => (string?)e.Attribute("name") == "TextBox");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Render_OmitsAMissingNextStepsAndOpenPointsHeading(string? heading)
    {
        var slide = LoadSlide(new SummaryCard("t", null, "", [], [], [],
            heading, [new CardStep("Blutabnahme", null)], heading, ["Rezept einlösen"]));

        // the two list blocks are the only cards; each holds just its entry, no empty heading paragraph
        var cards = slide.Descendants()
            .Where(e => e.Name.LocalName == "sp" && (string?)e.Element(P + "nvSpPr")!.Element(P + "cNvPr")!.Attribute("name") == "Card")
            .ToList();
        Assert.Equal(2, cards.Count);
        Assert.Single(cards[0].Descendants(), e => e.Name.LocalName == "p");
        Assert.Single(cards[1].Descendants(), e => e.Name.LocalName == "p");
    }

    [Fact]
    public void Render_DeclaresTheExactNamespacesTheOfficeReaderRequires()
    {
        // PowerPoint only resolves r:id in the relationships namespace *without* the trailing slash
        // that the relationship type prefix carries; a wrong declaration means a repaired, empty deck.
        using var zip = Open(FullCard);

        var presentation = LoadPart(zip, "ppt/presentation.xml");
        Assert.Equal(P, presentation.Name.Namespace);
        Assert.Equal("rId1", (string?)presentation.Descendants().Single(e => e.Name.LocalName == "sldMasterId").Attribute(R + "id"));
        Assert.Equal("rId2", (string?)presentation.Descendants().Single(e => e.Name.LocalName == "sldId").Attribute(R + "id"));

        var master = LoadPart(zip, "ppt/slideMasters/slideMaster1.xml");
        Assert.Equal(P, master.Name.Namespace);
        Assert.Equal("rId1", (string?)master.Descendants().Single(e => e.Name.LocalName == "sldLayoutId").Attribute(R + "id"));

        var slide = LoadPart(zip, "ppt/slides/slide1.xml");
        Assert.Equal(P, slide.Name.Namespace);
        Assert.Equal(A, slide.Descendants().First(e => e.Name.LocalName == "off").Name.Namespace);
    }

    [Fact]
    public void Render_EscapesMarkupInTheCardText()
    {
        var slide = LoadSlide(new SummaryCard("<b>&</b>", null, "", [], [], [], null, [], null, []));

        var title = slide.Descendants().Single(e => e.Name.LocalName == "t").Value;
        Assert.Equal("<b>&</b>", title);
    }

    private static XElement LoadSlide(SummaryCard card)
    {
        using var zip = Open(card);
        return LoadPart(zip, "ppt/slides/slide1.xml");
    }

    private static ZipArchive Open(SummaryCard card) =>
        new(new MemoryStream(SummaryCardPptx.Render(card)), ZipArchiveMode.Read);

    private static XElement LoadPart(ZipArchive zip, string name)
    {
        using var reader = zip.GetEntry(name)!.Open();
        return XDocument.Load(reader).Root!;
    }

    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
}
