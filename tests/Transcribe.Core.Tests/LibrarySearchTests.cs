using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class LibrarySearchTests
{
    private static LibraryEntry Entry(string id, string title = "", string file = "", bool complete = false, params string[] tags) =>
        new LibraryEntry(
            id,
            new DateTime(2026, 12, 17),
            title,
            file,
            complete ? "Finished" : "Next: transcribe",
            complete,
            id,
            id + ".flac",
            id + "/summary.md",
            complete,
            id + "/summary.json",
            id + "/summary.png",
            complete,
            id + "/summary.pdf",
            false)
        {
            TagsText = string.Join("\n", tags),
        };

    [Fact]
    public void Parse_SplitsTheTagWordsFromTheOtherWords()
    {
        var (words, tags) = LibrarySearch.Parse("  Schmerz #ruecken #Arzt # a#b  ");
        Assert.Equal(["Schmerz", "#", "a#b"], words); // a lone "#" and a "#" inside a word are words
        Assert.Equal(["ruecken", "Arzt"], tags);

        Assert.Empty(LibrarySearch.Parse("   ").Words);
        Assert.Empty(LibrarySearch.Parse("").Tags);
    }

    [Fact]
    public void Apply_MatchesEveryWordInTheTitleTheFileNameOrTheFullText()
    {
        LibraryEntry[] entries = [Entry("a", "Team meeting", "a.flac"), Entry("b", "Podcast", "b.m4a"), Entry("c")];
        Func<LibraryEntry, string?> fullText = e => e.Id == "c" ? "Ein Termin naeht" : null;

        Assert.Equal(["a", "b", "c"], LibrarySearch.Apply(entries, " ").Select(e => e.Id)); // no search: everything, in order
        Assert.Equal(["a"], LibrarySearch.Apply(entries, "team").Select(e => e.Id)); // the title, without case
        Assert.Equal(["b"], LibrarySearch.Apply(entries, "M4A").Select(e => e.Id)); // the file name
        Assert.Equal(["b"], LibrarySearch.Apply(entries, "podcast M4A").Select(e => e.Id)); // every word must match
        Assert.Equal(["c"], LibrarySearch.Apply(entries, "TERMIN", fullText: fullText).Select(e => e.Id)); // the full text
        Assert.Empty(LibrarySearch.Apply(entries, "termin").Select(e => e.Id)); // without a full text
        Assert.Empty(LibrarySearch.Apply(entries, "termin", fullText: e => null).Select(e => e.Id)); // a full text that is null
        Assert.Empty(LibrarySearch.Apply(entries, "nichts").Select(e => e.Id)); // no match
    }

    [Fact]
    public void Apply_MatchesTheTagsByTheirStartWithoutCase()
    {
        LibraryEntry[] entries =
        [
            Entry("a", tags: ["Rueckenschmerzen", "Konsultation"]),
            Entry("b", tags: ["konsultation"]),
            Entry("c"),
        ];

        Assert.Equal(["a", "b"], LibrarySearch.Apply(entries, "#konsult").Select(e => e.Id)); // the start of the tag, without case
        Assert.Equal(["a"], LibrarySearch.Apply(entries, "#RUECKENSCHMERZEN").Select(e => e.Id));
        Assert.Equal(["a"], LibrarySearch.Apply(entries, "#konsult #ruecken").Select(e => e.Id)); // every tag must match
        Assert.Equal(["a", "b"], LibrarySearch.Apply(entries, "", ["konsult"]).Select(e => e.Id)); // the tags chosen in the list
        Assert.Equal(["a"], LibrarySearch.Apply(entries, "#ruecken", ["Konsultation"]).Select(e => e.Id)); // both sources together
        Assert.Empty(LibrarySearch.Apply(entries, "", ["kopf"]).Select(e => e.Id)); // a tag no recording has
        Assert.Empty(LibrarySearch.Apply(entries, "#ruecken #kopf").Select(e => e.Id));
    }

    [Fact]
    public void Apply_KeepsTheFinishedOrTheOtherRecordings()
    {
        LibraryEntry[] entries = [Entry("done", complete: true), Entry("open")];

        Assert.Equal(["done", "open"], LibrarySearch.Apply(entries, "").Select(e => e.Id));
        Assert.Equal(["done"], LibrarySearch.Apply(entries, "", finished: true).Select(e => e.Id));
        Assert.Equal(["open"], LibrarySearch.Apply(entries, "", finished: false).Select(e => e.Id));
    }

    [Fact]
    public void TagCounts_CountsTheRecordingsPerTag_TheMostUsedFirst()
    {
        LibraryEntry[] entries =
        [
            Entry("a", tags: ["Rueckenschmerzen", "Konsultation"]),
            Entry("b", tags: ["konsultation", "Gehen"]),
            Entry("c", tags: ["Gehen"]),
        ];

        // tags that differ only in case are one tag (the first spelling)
        Assert.Equal(
            [("Gehen", 2), ("Konsultation", 2), ("Rueckenschmerzen", 1)],
            LibrarySearch.TagCounts(entries));
        Assert.Empty(LibrarySearch.TagCounts([Entry("a")]));
    }
}
