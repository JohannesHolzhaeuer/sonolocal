using System.Globalization;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class SummaryCardTests
{
    private const string FullCard =
        """
        {
          "title": "Arztgespräch",
          "subtitle": "Interdisziplinärer Abgleich",
          "overview": "Die Uebersicht des Gesprächs.",
          "sections": [
            {
              "heading": "Schmerztherapie",
              "tone": "info",
              "text": "Details zur Therapie.",
              "badges": ["Chronifizierung begonnen"],
              "items": [
                { "heading": "Medikamente", "text": "Dosierung angepasst." }
              ]
            },
            {
              "heading": "Neue Beschwerde",
              "tone": "warn",
              "text": "Neue Hüftschmerzen."
            }
          ],
          "stats": [
            { "value": "3", "label": "Pflegegrad", "note": "Empfehlung Hamburg" },
            { "value": "GdB 50", "label": "Beantragt: 60" }
          ],
          "tasks": [
            { "assignee": "Behandlungsteam", "text": "Blutentnahme durchführen" }
          ],
          "next_steps_heading": "Nächste Schritte",
          "next_steps": [
            { "text": "Blutabnahme im Labor", "when": "diese Woche" },
            { "text": "Kontrolle der Werte" }
          ],
          "open_points_heading": "Offene Punkte",
          "open_points": ["Termin für Physiotherapie", "Rezept einlösen"]
        }
        """;

    [Fact]
    public void Parse_ReadsEveryField()
    {
        var card = SummaryCardParser.Parse(FullCard);
        Assert.NotNull(card);

        Assert.Equal("Arztgespräch", card.Title);
        Assert.Equal("Interdisziplinärer Abgleich", card.Subtitle);
        Assert.Equal("Die Uebersicht des Gesprächs.", card.Overview);

        Assert.Equal(2, card.Sections.Count);
        var first = card.Sections[0];
        Assert.Equal("Schmerztherapie", first.Heading);
        Assert.Equal(CardTone.Info, first.Tone);
        Assert.Equal("Details zur Therapie.", first.Text);
        Assert.Equal(["Chronifizierung begonnen"], [first.Badges[0]]);
        Assert.Single(first.Items);
        Assert.Equal("Medikamente", first.Items[0].Heading);
        Assert.Equal("Dosierung angepasst.", first.Items[0].Text);

        var second = card.Sections[1];
        Assert.Equal(CardTone.Warn, second.Tone);
        Assert.Empty(second.Badges);
        Assert.Empty(second.Items);

        Assert.Equal(2, card.Stats.Count);
        Assert.Equal("3", card.Stats[0].Value);
        Assert.Equal("Pflegegrad", card.Stats[0].Label);
        Assert.Equal("Empfehlung Hamburg", card.Stats[0].Note);
        Assert.Null(card.Stats[1].Note);

        Assert.Single(card.Tasks);
        Assert.Equal("Behandlungsteam", card.Tasks[0].Assignee);
        Assert.Equal("Blutentnahme durchführen", card.Tasks[0].Text);

        Assert.Equal("Nächste Schritte", card.NextStepsHeading);
        Assert.Equal(2, card.NextSteps.Count);
        Assert.Equal("Blutabnahme im Labor", card.NextSteps[0].Text);
        Assert.Equal("diese Woche", card.NextSteps[0].When);
        Assert.Null(card.NextSteps[1].When);
        Assert.Equal("Offene Punkte", card.OpenPointsHeading);
        Assert.Equal(["Termin für Physiotherapie", "Rezept einlösen"], card.OpenPoints);
    }

    [Fact]
    public void Parse_StripsAMarkdownFenceAndProseAroundTheJson()
    {
        var raw = "```json\n" + FullCard + "\n```\nFertig.";

        Assert.Equal("Arztgespräch", SummaryCardParser.Parse(raw)!.Title);
    }

    [Theory]
    [InlineData("```json\n")] // the fence is never closed
    [InlineData("```")] // no line break after the opening fence
    public void Parse_ToleratesABrokenFence(string fence)
    {
        Assert.Equal("Arztgespräch", SummaryCardParser.Parse(fence + FullCard)!.Title);
    }

    [Fact]
    public void Parse_ToleratesAFenceWithoutAnyLineBreak()
    {
        Assert.Equal("x", SummaryCardParser.Parse("```{\"title\": \"x\"}")!.Title);
    }

    [Theory]
    [InlineData("plain summary text without json")] // no braces at all
    [InlineData("{broken json")] // an opening brace but no closing one
    [InlineData("{broken json}")] // braces, but not JSON
    [InlineData("{}")] // valid JSON with nothing to show
    [InlineData("[{\"a\": 1}]")] // valid JSON whose root is not an object
    public void Parse_ReturnsNullWhenNotACard(string raw)
    {
        Assert.Null(SummaryCardParser.Parse(raw));
    }

    [Fact]
    public void Parse_ACompleteCardIsNotTruncated()
    {
        var card = SummaryCardParser.Parse(FullCard, out var truncated);

        Assert.NotNull(card);
        Assert.False(truncated);
        Assert.Equal(2, card.NextSteps.Count);
    }

    [Fact]
    public void Parse_KeepsTheCompletePartOfACardCutOffInsideAList()
    {
        // a generation that ran out of tokens right after a task (the lists
        // and the object stay open)
        var cut = FullCard[..FullCard.IndexOf("\"next_steps_heading\"", StringComparison.Ordinal)].TrimEnd();

        var card = SummaryCardParser.Parse(cut, out var truncated);

        Assert.True(truncated);
        Assert.NotNull(card);
        Assert.Equal("Arztgespräch", card.Title);
        Assert.Equal(2, card.Sections.Count);
        Assert.Equal(["Blutentnahme durchführen"], card.Tasks.Select(t => t.Text));
        Assert.Empty(card.NextSteps);
        Assert.Empty(card.OpenPoints);
    }

    [Theory]
    [InlineData("{\"title\": \"x\", \"tasks\": [{ \"assignee\": \"a\", \"text\": \"do")] // inside a string value
    [InlineData("{\"title\": \"x\", \"tasks\": [{ \"assignee\": \"a\", \"te")] // inside a key
    [InlineData("{\"title\": \"x\", \"tasks\": [{ \"assignee\": \"a\", \"text\": \"do\"")] // after a string value, no comma yet
    [InlineData("{\"title\": \"x\", \"tasks\": [{ \"assignee\": \"a\", \"text\": \"do\"," )] // after the comma of an unfinished object
    [InlineData("{\"title\": \"x\", \"tasks\": [{ \"assignee\": \"a\", \"text\": \"do\" }")] // after a finished object, list still open
    [InlineData("{\"title\": \"x\", \"tasks\": [{ \"assignee\": \"a\", \"text\": \"do\" },")] // after the comma of an unfinished list
    [InlineData("{\"title\": \"x\", \"tasks\": [{ \"assignee\": \"a\", \"text\": \"do\" }, {")] // after an opening brace
    [InlineData("{\"title\": \"x\", \"stats\": [{ \"value\": \"3")] // inside a string value of another list
    [InlineData("{\"title\": \"x\", \"stats\": [{ \"value\": 1")] // after a number
    [InlineData("{\"title\": \"x\", \"stats\": [{ \"value\": 12.5")] // after a fractional number
    [InlineData("{\"title\": \"x\", \"stats\": [{ \"value\": -3")] // after a negative number
    [InlineData("{\"title\": \"x\", \"stats\": [{ \"value\": true")] // after a keyword
    [InlineData("{\"title\": \"x\", \"stats\": [{ \"value\": tru")] // inside a keyword: the number/keyword candidate fails, the one before it wins
    [InlineData("{\"title\": \"x\", \"stats\": [{ \"value\": 1e")] // inside an exponent: the same
    [InlineData("{\"title\": \"x\", \"tasks\": [{ \"assignee\"")] // an object with a key only: the part before it is kept
    [InlineData("{\"title\": \"x\"}}")] // a stray closing brace after the complete object
    [InlineData("{\"title\": \"x\", \"stats\": [{ \"value\": +3")] // after a signed number
    public void Parse_CompletesACardWhereverTheGenerationStopped(string cut)
    {
        var card = SummaryCardParser.Parse(cut, out var truncated);

        Assert.True(truncated);
        Assert.NotNull(card);
        Assert.Equal("x", card.Title);
    }

    [Theory]
    [InlineData("{")] // the opening brace alone
    [InlineData("{\"title\"")] // a key without a value
    [InlineData("{\"title\":")] // a key and its colon
    [InlineData("{\"ti")] // inside a key
    [InlineData("{\"title\": \"x")] // inside the value
    public void Parse_ReturnsNullWhenNothingOfTheCardIsComplete(string cut)
    {
        Assert.Null(SummaryCardParser.Parse(cut, out var truncated));
        Assert.False(truncated);
    }

    [Fact]
    public void Parse_ACardFollowedByProseWithABraceIsKept()
    {
        // the strict slice (first brace to last brace) is not JSON; the
        // complete object before the prose is
        var raw = FullCard + "\n\nIch hoffe, das hilft { smile }";

        var card = SummaryCardParser.Parse(raw, out var truncated);

        Assert.NotNull(card);
        Assert.Equal("Arztgespräch", card.Title);
    }

    [Fact]
    public void Parse_AnEscapedQuoteInsideACutOffCardIsContent()
    {
        // the escaped quote is not the end of the string value; the cut-off
        // task list after it is completed
        var cut = "{\"title\": \"Er sagte \\\"hallo\\\"\", \"tasks\": [";

        var card = SummaryCardParser.Parse(cut, out var truncated);

        Assert.True(truncated);
        Assert.Equal("Er sagte \"hallo\"", card!.Title);
    }

    [Theory]
    [InlineData("{ \"title\": \"x\" }", true)]
    [InlineData("  {\n\"title\": \"x\"", true)] // leading whitespace
    [InlineData("```json\n{\"title\": \"x\"}", true)] // an unclosed fence
    [InlineData("```json\n{\"title\": \"x\"}\n```", true)]
    [InlineData("```{\"title\": \"x\"}", true)]
    [InlineData("plain summary text", false)]
    [InlineData("text with a { brace", false)]
    [InlineData("```\nplain fenced text", false)]
    [InlineData("```", false)] // the fence alone
    [InlineData("```json {\"title\": \"x\"}", false)] // a space between the tag and the JSON: no fence line
    [InlineData("", false)]
    public void IsJson_TellsACardsJsonFromPlainText(string raw, bool expected)
    {
        Assert.Equal(expected, SummaryCardParser.IsJson(raw));
    }

    [Fact]
    public void Parse_SkipsUnusableNextSteps()
    {
        var card = SummaryCardParser.Parse(
            """{"next_steps": ["nope", 7, {"when": "no text"}, {"text": "real step", "when": ""}]}""")!;

        var step = Assert.Single(card.NextSteps);
        Assert.Equal("real step", step.Text);
        Assert.Null(step.When); // an empty time counts as none
        Assert.Equal("", step.Assignee); // nobody named: an empty assignee
    }

    [Fact]
    public void Parse_NamesThePersonResponsibleForANextStep()
    {
        var card = SummaryCardParser.Parse(
            """{"next_steps_heading": "Nächste Schritte", "next_steps": [ { "text": "Blutabnahme im Labor", "when": "diese Woche", "assignee": "Labor" }, { "text": "Kontrolle der Werte", "assignee": "" } ]}""")!;

        Assert.Equal("Labor", card.NextSteps[0].Assignee);
        Assert.Equal("", card.NextSteps[1].Assignee); // an empty assignee is kept as none
        Assert.Equal("Labor", SummaryCardParser.Parse(SummaryCardParser.ToJson(card))!.NextSteps[0].Assignee); // the card file keeps it

        // the readable summary names the person in charge the way the tasks do
        var markdown = SummaryCardMarkdown.Render(card);
        Assert.Contains("1. **Labor**: Blutabnahme im Labor (diese Woche)\n", markdown);
        Assert.Contains("2. Kontrolle der Werte\n", markdown); // nobody named: the step alone

        // and so does the card page - the picture
        var html = SummaryCardHtml.Render(card);
        Assert.Contains("<span class=\"who\">Labor</span>", html);
        Assert.DoesNotContain("<span class=\"who\"></span>", html);
    }

    [Fact]
    public void Parse_ACardWithOnlyNextStepsOrOpenPointsIsACard()
    {
        Assert.NotNull(SummaryCardParser.Parse("""{"next_steps": [{"text": "step"}]}"""));
        Assert.NotNull(SummaryCardParser.Parse("""{"open_points": ["point"]}"""));
    }

    [Fact]
    public void Parse_IgnoresFieldsOfTheWrongType()
    {
        var flat = SummaryCardParser.Parse(
            """{"title": "t", "sections": "nope", "stats": "nope", "tasks": "nope"}""")!;
        Assert.Equal("t", flat.Title);
        Assert.Empty(flat.Sections);
        Assert.Empty(flat.Stats);
        Assert.Empty(flat.Tasks);

        var section = Assert.Single(SummaryCardParser.Parse(
            """{"title": "t", "sections": [{"heading": "h", "text": "x", "badges": "nope", "items": "nope"}]}""")!.Sections);
        Assert.Empty(section.Badges);
        Assert.Empty(section.Items);
    }

    [Fact]
    public void Parse_KeepsACardWithOnlyStatsOrTasks()
    {
        Assert.NotNull(SummaryCardParser.Parse("""{"stats": [{"value": "1", "label": "x"}]}"""));
        Assert.NotNull(SummaryCardParser.Parse("""{"tasks": [{"assignee": "a", "text": "b"}]}"""));
    }

    [Theory]
    [InlineData("info")]
    [InlineData("WARN")]
    [InlineData("success")]
    public void Parse_MapsKnownTonesCaseInsensitively(string tone)
    {
        var json = "{\"sections\": [{\"heading\": \"h\", \"tone\": \"" + tone + "\", \"text\": \"t\"}]}";
        var card = SummaryCardParser.Parse(json)!;

        Assert.Equal(Enum.Parse<CardTone>(tone, ignoreCase: true), card.Sections[0].Tone);
    }

    [Fact]
    public void Parse_FallsBackToTheNeutralTone()
    {
        var card = SummaryCardParser.Parse("""{"sections": [{"heading": "h", "tone": "purple", "text": "t"}]}""")!;
        Assert.Equal(CardTone.Neutral, card.Sections[0].Tone);
    }

    [Fact]
    public void Parse_ClampsOversizedArrays()
    {
        var sections = string.Join(",", Enumerable.Range(0, SummaryCardParser.MaxSections + 3)
            .Select(i => "{\"heading\": \"h" + i + "\", \"text\": \"t" + i + "\"}"));
        var card = SummaryCardParser.Parse("{\"sections\": [" + sections + "]}");
        Assert.NotNull(card);
        Assert.Equal(SummaryCardParser.MaxSections, card.Sections.Count);

        var badges = string.Join(",", Enumerable.Range(0, SummaryCardParser.MaxBadges + 2)
            .Select(i => "\"b" + i + "\""));
        var card2 = SummaryCardParser.Parse(
            "{\"sections\": [{\"heading\": \"h\", \"text\": \"t\", \"badges\": [" + badges + "]}]}")!;
        Assert.Equal(SummaryCardParser.MaxBadges, card2.Sections[0].Badges.Count);
    }

    [Fact]
    public void Parse_SkipsEntriesWithoutUsableContent()
    {
        var card = SummaryCardParser.Parse(
            """
            {"title": 5,
             "sections": ["text", {"heading": "", "text": ""}, {"text": "only text", "badges": [1, "b", ""], "items": ["nope", {"heading": "no text"}, {"text": "no heading"}]}],
             "stats": [1, {"label": "no value"}, {"value": "v"}],
             "tasks": [true, {"assignee": "no text"}, {"assignee": "", "text": "only text"}]}
            """)!;
        Assert.Equal("", card.Title); // a non-string title counts as missing
        Assert.Equal("", card.Overview);

        var section = Assert.Single(card.Sections);
        Assert.Equal("", section.Heading);
        Assert.Equal(CardTone.Neutral, section.Tone);
        Assert.Equal("only text", section.Text);
        Assert.Equal(["b"], section.Badges);
        var item = Assert.Single(section.Items);
        Assert.Equal("", item.Heading); // an item without a heading
        Assert.Equal("no heading", item.Text);
        Assert.Equal("v", Assert.Single(card.Stats).Value);
        Assert.Equal("", Assert.Single(card.Stats).Label);
        Assert.Null(Assert.Single(card.Stats).Note);
        var task = Assert.Single(card.Tasks);
        Assert.Equal("", task.Assignee);
        Assert.Equal("only text", task.Text);
        Assert.Contains("- only text\n", SummaryCardMarkdown.Render(card)); // a task without an assignee
    }

    [Fact]
    public void Parse_TruncatesRunawayStrings()
    {
        var longText = new string('x', SummaryCardParser.MaxTextLength + 100);
        var json = "{\"title\": " + System.Text.Json.JsonSerializer.Serialize(longText) + "}";
        var card = SummaryCardParser.Parse(json);
        Assert.NotNull(card);
        Assert.Equal(SummaryCardParser.MaxTextLength, card.Title.Length);

        // list entries (badges) are truncated the same way
        var badge = string.Join(",", new[] { System.Text.Json.JsonSerializer.Serialize(longText) });
        var withBadge = SummaryCardParser.Parse(
            "{\"title\": \"t\", \"sections\": [{\"heading\": \"h\", \"text\": \"x\", \"badges\": [" + badge + "]}]}")!;
        Assert.Equal(SummaryCardParser.MaxTextLength, Assert.Single(withBadge.Sections[0].Badges).Length);
    }

    [Fact]
    public void ToJson_RoundTripsThroughTheParser()
    {
        var card = SummaryCardParser.Parse(FullCard)!;
        var canonical = SummaryCardParser.ToJson(card);
        var reparsed = SummaryCardParser.Parse(canonical);
        Assert.NotNull(reparsed);
        Assert.Equal(canonical, SummaryCardParser.ToJson(reparsed));
    }

    [Fact]
    public void ThePrompt_IsTheSchemaAloneWithoutInstructions()
    {
        Assert.Equal(SummaryCardPrompt.CardInstructions, SummaryCardPrompt.Build());
        Assert.Equal(SummaryCardPrompt.CardInstructions, SummaryCardPrompt.Build("  \n "));
    }

    [Fact]
    public void Parse_KeepsTheTagsTrimmedUniqueAndBounded()
    {
        var longTag = "#" + new string('x', 50);
        var card = SummaryCardParser.Parse(
            "{\"title\": \"T\", \"sections\": [], \"tags\": [\" Rueckenschmerzen \", \"Konsultation\", \"konsultation\", \""
            + longTag + "\", \"a\\nb\", \" \", \"7\", \"8\", \"9\", \"10\", \"11\"]}")!;
        // trimmed, a repeated tag dropped (without case), cut to 40 characters,
        // line breaks replaced, blanks dropped, at most 8
        Assert.Equal(["Rueckenschmerzen", "Konsultation", longTag[..40], "a b", "7", "8", "9", "10"], card.Tags);

        Assert.Empty(SummaryCardParser.Parse(FullCard)!.Tags); // a card without the field
        Assert.Empty(SummaryCardParser.Parse("{\"title\": \"T\", \"tags\": \"Rueckenschmerzen\", \"sections\": []}")!.Tags); // not an array
        Assert.Empty(SummaryCardParser.Parse("{\"title\": \"T\", \"tags\": [1, null], \"sections\": []}")!.Tags); // no strings
        Assert.Empty(SummaryCardParser.Parse("{\"title\": \"T\", \"tags\": [], \"sections\": []}")!.Tags);
        Assert.Empty(new SummaryCard("t", null, "", [], [], [], null, [], null, []).Tags); // a constructed card's default
    }

    [Fact]
    public void Markdown_AndHtml_ShowTheTags()
    {
        var card = new SummaryCard("Title", null, "Overview", [], [], [], null, [], null, []) { Tags = ["A", "B c"] };
        Assert.Contains("Tags: A · B c\n", SummaryCardMarkdown.Render(card));
        var html = SummaryCardHtml.Render(card with { Tags = ["A", "<b>"] });
        Assert.Contains("<div class=\"tags\"><span class=\"tag\">A</span><span class=\"tag\">&lt;b&gt;</span></div>", html);

        var plain = new SummaryCard("Title", null, "Overview", [], [], [], null, [], null, []);
        Assert.DoesNotContain("Tags:", SummaryCardMarkdown.Render(plain));
        Assert.DoesNotContain("class=\"tags\"", SummaryCardHtml.Render(plain));
    }

    [Fact]
    public void ThePrompt_NamesTheFiveThingsTheCardDoes()
    {
        // the standard prompt states the goals explicitly, in the user's words
        Assert.StartsWith("Summarize the transcript below as a summary card: name the speakers, list the important points, " +
            "list the todos and list the open questions.", SummaryCardPrompt.CardInstructions);
        Assert.Contains("name everyone who speaks in it", SummaryCardPrompt.CardInstructions); // where the speakers go
        Assert.Contains("sections list the important points", SummaryCardPrompt.CardInstructions);
        Assert.Contains("tasks lists the todos", SummaryCardPrompt.CardInstructions);
        Assert.Contains("open_points lists the open questions", SummaryCardPrompt.CardInstructions);
        Assert.Contains("\"tags\": [\"3 to 6 short tags", SummaryCardPrompt.CardInstructions); // the tags of the library
        Assert.Contains("- tags name what the recording is about", SummaryCardPrompt.CardInstructions);
        Assert.Contains("one to three words each, in the transcript's language.", SummaryCardPrompt.CardInstructions);
    }

    [Fact]
    public void ThePrompt_WriteTheCardInTheGivenLanguage()
    {
        var prompt = SummaryCardPrompt.Build(language: "German (Deutsch)");

        Assert.Contains("\"next_steps_heading\": \"short heading for the next steps, in German (Deutsch)\"", prompt);
        Assert.Contains("\"open_points_heading\": \"short heading for the open points, in German (Deutsch)\"", prompt);
        Assert.Contains("- Write the card in German (Deutsch) (including the two headings).", prompt);
        Assert.DoesNotContain("the transcript's language", prompt);
    }

    [Fact]
    public void ThePrompt_AppendsTheFreeFormInstructionsInTheGivenLanguage()
    {
        var prompt = SummaryCardPrompt.Build("Summarize only the decisions.", "English");

        Assert.StartsWith(SummaryCardPrompt.Schema("English"), prompt);
        Assert.EndsWith("Additional instructions:\nSummarize only the decisions.", prompt);
    }

    [Theory]
    [InlineData("en", "English")]
    [InlineData("de", "German (Deutsch)")]
    public void LanguageName_ACodeOfTheCatalogNamesThatLanguage(string code, string name)
    {
        Assert.Equal(name, SummaryCardPrompt.LanguageName(code, new CultureInfo("de-DE")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("auto")]
    [InlineData("xx")]
    public void LanguageName_WithoutAUsableSettingNamesTheOperatingSystemLanguage(string? setting)
    {
        Assert.Equal("German (Deutsch)", SummaryCardPrompt.LanguageName(setting, new CultureInfo("de-DE")));
        Assert.Equal("German (Deutsch)", SummaryCardPrompt.LanguageName(setting, new CultureInfo("de"))); // a neutral culture
        Assert.Equal("Kiswahili", SummaryCardPrompt.LanguageName(setting, new CultureInfo("sw-KE"))); // not in the catalog: the native name
        Assert.Null(SummaryCardPrompt.LanguageName(setting, CultureInfo.InvariantCulture)); // no operating system language
    }

    [Fact]
    public void ThePrompt_AppendsTheFreeFormInstructions()
    {
        var prompt = SummaryCardPrompt.Build("Summarize only the decisions.");

        Assert.StartsWith(SummaryCardPrompt.CardInstructions, prompt);
        Assert.Contains("Additional instructions:\nSummarize only the decisions.", prompt);
    }

    [Fact]
    public void TheMarkdown_CarriesEveryPartOfTheCard()
    {
        var card = SummaryCardParser.Parse(FullCard)!;
        var markdown = SummaryCardMarkdown.Render(card);

        Assert.Contains("# Arztgespräch", markdown);
        Assert.Contains("*Interdisziplinärer Abgleich*", markdown);
        Assert.Contains("Die Uebersicht des Gesprächs.", markdown);
        Assert.Contains("## Schmerztherapie (Chronifizierung begonnen)", markdown);
        Assert.Contains("**Medikamente**", markdown);
        Assert.Contains("- **3** — Pflegegrad (Empfehlung Hamburg)", markdown);
        Assert.Contains("- **Behandlungsteam**: Blutentnahme durchführen", markdown);
        Assert.Contains("---", markdown);
    }

    [Fact]
    public void TheMarkdown_OmitsTheEmptyParts()
    {
        var markdown = SummaryCardMarkdown.Render(new SummaryCard(
            "Title", null, "Overview", [], [], [], null, [], null, []));

        Assert.Equal("# Title\n\nOverview\n", markdown);
    }

    [Fact]
    public void TheHtml_CarriesEveryPartOfTheCardEscaped()
    {
        var card = new SummaryCard(
            "<script>alert(1)</script>",
            "subtitle & more",
            "overview",
            [new CardSection(
                "Heading", CardTone.Warn, "section text",
                ["badge <&>"],
                [new CardItem("Item", "item text")])],
            [new CardStat("50", "GdB", "note")],
            [new CardTask("Team", "task text")], null, [], null, []);

        var html = SummaryCardHtml.Render(card);

        Assert.Contains("<h1 class=\"title\">&lt;script&gt;alert(1)&lt;/script&gt;</h1>", html);
        Assert.Contains("subtitle &amp; more", html);
        Assert.Contains("class=\"panel warn\"", html);
        Assert.Contains("badge &lt;&amp;&gt;", html);
        Assert.Contains("<h3>Item</h3>", html);
        Assert.Contains("<div class=\"value\">50</div>", html);
        Assert.Contains("<div class=\"avatar\">T</div>", html);
        Assert.Contains("task text", html);
    }

    [Fact]
    public void TheHtml_HasNoExternalResources()
    {
        var html = SummaryCardHtml.Render(SummaryCardParser.Parse(FullCard)!);

        Assert.DoesNotContain("http", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("<link", html);
        Assert.Contains("<style>", html);
    }

    [Theory]
    [InlineData(CardTone.Neutral, "panel neutral")]
    [InlineData(CardTone.Info, "panel info")]
    [InlineData(CardTone.Warn, "panel warn")]
    [InlineData(CardTone.Danger, "panel danger")]
    [InlineData(CardTone.Success, "panel success")]
    public void TheHtml_MapsEveryToneToItsPanelClass(CardTone tone, string expected)
    {
        var html = SummaryCardHtml.Render(new SummaryCard(
            "t", null, "", [new CardSection("h", tone, "x", [], [])], [], [], null, [], null, []));

        Assert.Contains(expected, html);
    }

    [Fact]
    public void TheRenderersTreatEmptyHeadingsAsAbsent()
    {
        // empty headings render no heading line (the lists themselves stay)
        var emptyHeadings = new SummaryCard(
            "t", null, "", [], [], [],
            "", [new CardStep("step", null)],
            "", ["point"]);

        var html = SummaryCardHtml.Render(emptyHeadings);
        Assert.Contains("next-steps", html);
        Assert.Contains("open-points", html);
        Assert.DoesNotContain("<h2>", html); // no section, no heading for the two lists
        Assert.Contains("step", html);
        Assert.Contains("point", html);

        var markdown = SummaryCardMarkdown.Render(emptyHeadings);
        Assert.Contains("---\n1. step\n", markdown); // the rule is directly followed by the list
        Assert.Contains("---\n- point\n", markdown);

        // a null heading with a filled list renders the list without a heading line, too
        var nullHeadings = new SummaryCard("t", null, "", [], [], [], null, [new CardStep("step", null)], null, ["point"]);
        Assert.DoesNotContain("<h2>", SummaryCardHtml.Render(nullHeadings));
        Assert.Contains("---\n1. step\n", SummaryCardMarkdown.Render(nullHeadings));
        Assert.Contains("---\n- point\n", SummaryCardMarkdown.Render(nullHeadings));
    }

    [Fact]
    public void TheHtml_OmitsTheStatsAndTasksPanelsWhenEmpty()
    {
        var html = SummaryCardHtml.Render(new SummaryCard(
            "t", null, "o", [new CardSection("h", CardTone.Neutral, "x", [], [])], [], [], null, [], null, []));

        Assert.DoesNotContain("<div class=\"panel neutral stats-panel\">", html);
        Assert.DoesNotContain("<div class=\"panel info tasks\">", html);
        Assert.DoesNotContain("<div class=\"subtitle\">", html);
    }

    [Fact]
    public void TheHtml_ShowsAPlaceholderAvatarForATaskWithoutAssignee()
    {
        var html = SummaryCardHtml.Render(new SummaryCard(
            "t", null, "", [], [], [new CardTask("", "orphan task")], null, [], null, []));

        Assert.Contains("<div class=\"avatar\">&#8226;</div>", html);
        Assert.DoesNotContain("<div class=\"assignee\">", html);
        Assert.Contains("orphan task", html);
    }
}
