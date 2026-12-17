using System.IO;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class RecordingLibraryTests
{
    private const string Card = "{\"title\": \"Team meeting\", \"overview\": \"The weekly sync.\", "
        + "\"sections\": [], \"stats\": [], \"tasks\": [], \"next_steps\": [], \"open_points\": []}";

    /// <summary>A recordings directory under a temp root, with <paramref name="baseDir"/> as the state directory.</summary>
    private sealed class Library : IDisposable
    {
        private readonly TempDir _tmp = new("library");

        public string RecordingsDir => Path.Combine(_tmp.Path, "recordings");

        public string BaseDir => Path.Combine(_tmp.Path, "state");

        public Library()
        {
            Directory.CreateDirectory(RecordingsDir);
            Directory.CreateDirectory(BaseDir);
        }

        /// <summary>Writes a file into the recording's subdirectory (created on demand).</summary>
        public string RecordingFile(string id, string file, string content = "x")
        {
            var full = Path.Combine(RecordingsDir, id, file);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return full;
        }

        /// <summary>Assigns the recording to the profile (the name is registered as a saved profile so the load keeps it).</summary>
        public void SaveProfile(string id, string profile)
        {
            var settings = AppState.Load(BaseDir) ?? new AppSettings(RecordingsDir, "cpu", null, null, null);
            var files = new Dictionary<string, FileSettings>(settings.Files, StringComparer.Ordinal)
            {
                [id] = new FileSettings(Profile: profile),
            };
            AppState.Save(settings with { Files = files, Profiles = [new Profile(profile)] }, BaseDir);
        }

        public void Dispose() => _tmp.Dispose();
    }

    private static Profile NewProfile(
        string name = "Meetings", bool enhance = true, bool attribution = false, bool spelling = false) =>
        new(name, AudioEnhance: enhance, SpeakerAttribution: attribution, SpellingCorrection: spelling);

    [Fact]
    public void Entry_CarriesTheCardTagsAsAText()
    {
        using var lib = new Library();
        lib.RecordingFile("tagged", "tagged.flac");
        lib.RecordingFile("plain", "plain.flac");
        lib.RecordingFile("bare", "bare.flac");
        lib.RecordingFile("tagged", "summary.json",
            "{\"title\": \"T\", \"tags\": [\"Rueckenschmerzen\", \"Konsultation\"], \"sections\": []}");
        lib.RecordingFile("plain", "summary.json", Card);

        var entries = RecordingLibrary.List(lib.RecordingsDir);
        var tagged = entries.Single(e => e.Id == "tagged");
        Assert.Equal("Rueckenschmerzen\nKonsultation", tagged.TagsText);
        Assert.Equal(["Rueckenschmerzen", "Konsultation"], tagged.Tags);
        var plain = entries.Single(e => e.Id == "plain");
        Assert.Equal("", plain.TagsText); // a card without tags
        Assert.Empty(plain.Tags);
        Assert.Empty(entries.Single(e => e.Id == "bare").Tags); // no card at all
    }

    [Fact]
    public void FullText_IsTheSummaryAndTheTranscript()
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");
        var entry = RecordingLibrary.Find(lib.RecordingsDir, "meeting")!;
        Assert.Equal("", RecordingLibrary.FullText(entry)); // neither file exists
        lib.RecordingFile("meeting", "summary.md", "the summary");
        lib.RecordingFile("meeting", "transcript.txt", "the transcript");
        Assert.Contains("the summary", RecordingLibrary.FullText(entry));
        Assert.Contains("the transcript", RecordingLibrary.FullText(entry));
    }

    [Fact]
    public void List_IsEmptyWithoutARecordingsDirectory()
    {
        using var tmp = new TempDir();

        Assert.Empty(RecordingLibrary.List(Path.Combine(tmp.Path, "missing")));
        Assert.Empty(RecordingLibrary.List(tmp.Path));
    }

    [Fact]
    public void List_NewestRecordingFirst()
    {
        using var lib = new Library();
        lib.RecordingFile("1730000000", "1730000000.wav");
        lib.RecordingFile("1730000100", "1730000100.wav");

        var entries = RecordingLibrary.List(lib.RecordingsDir);

        Assert.Equal(["1730000100", "1730000000"], entries.Select(e => e.Id));
        Assert.True(entries[0].StartedAt > entries[1].StartedAt);
    }

    [Fact]
    public void List_ThePickedDateNamesAndSortsTheRecording()
    {
        using var lib = new Library();
        lib.RecordingFile("1730000000", "1730000000.wav");
        lib.RecordingFile("1730000100", "1730000100.wav");
        // the older recording is dated to today's morning: it comes first and shows that date
        AppState.SaveFileSettings(
            "1730000000", new FileSettings(Date: new DateTime(2026, 12, 15, 8, 30, 0)), lib.BaseDir);

        var entries = RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir);

        Assert.Equal(["1730000000", "1730000100"], entries.Select(e => e.Id));
        Assert.Equal(new DateTime(2026, 12, 15, 8, 30, 0), entries[0].StartedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1730000100).LocalDateTime, entries[1].StartedAt);
    }

    [Fact]
    public void Entry_AnAudioOnlyRecordingNeedsItsTranscription()
    {
        using var lib = new Library();
        var audio = lib.RecordingFile("1730000000", "1730000000.mp3", "mp3");

        var entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir, audioEnhance: false));

        Assert.Equal("1730000000", entry.Id);
        Assert.Equal("1730000000", entry.Title); // no card: the id names it
        Assert.Equal("1730000000.mp3", entry.FileName);
        Assert.Equal(audio, entry.AudioPath);
        Assert.Equal("Next: transcribe", entry.Status);
        Assert.False(entry.IsComplete);
        Assert.False(entry.HasSummary);
        Assert.False(entry.HasImage);
        Assert.False(entry.HasDerived);
        Assert.Equal(Path.Combine(lib.RecordingsDir, "1730000000"), entry.DirectoryPath);
        Assert.Equal(Recordings.SummaryPath(lib.RecordingsDir, "1730000000"), entry.SummaryPath);
        Assert.Equal(Recordings.SummaryCardPath(lib.RecordingsDir, "1730000000"), entry.CardPath);
        Assert.Equal(Recordings.SummaryImagePath(lib.RecordingsDir, "1730000000"), entry.ImagePath);
        Assert.Equal(Recordings.SummaryPdfPath(lib.RecordingsDir, "1730000000"), entry.PdfPath);
    }

    [Fact]
    public void Entry_RunWideEnhancementComesFirst()
    {
        using var lib = new Library();
        lib.RecordingFile("1730000000", "1730000000.wav");

        var entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir, audioEnhance: true));

        Assert.Equal("Next: enhance audio", entry.Status);
    }

    [Fact]
    public void Entry_AudioWithoutAFileFallsBackToTheWavName()
    {
        using var lib = new Library();
        // a timestamp id is a recording even without audio
        lib.RecordingFile("1730000000", "transcript.txt");

        var entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir));

        Assert.Equal("1730000000", entry.FileName);
        Assert.Equal(Recordings.AudioPath(lib.RecordingsDir, "1730000000"), entry.AudioPath);
        Assert.True(entry.HasDerived);
    }

    [Fact]
    public void Entry_AFinishedRecordingIsNamedAfterItsCard()
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");
        lib.RecordingFile("meeting", "transcript.txt");
        lib.RecordingFile("meeting", "summary.md", "summary");
        lib.RecordingFile("meeting", "summary.json", Card);
        lib.RecordingFile("meeting", "summary.png");
        lib.RecordingFile("meeting", "summary.pdf");

        var entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir));

        Assert.Equal("Team meeting", entry.Title);
        Assert.Equal("meeting.flac", entry.FileName);
        Assert.Equal("Imported", entry.Status);
        Assert.True(entry.IsComplete);
        Assert.True(entry.HasSummary);
        Assert.True(entry.HasImage);
        Assert.True(entry.HasDerived);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{\"title\": \"\", \"overview\": \"x\"}")]
    [InlineData("{\"overview\": \"no title\"}")]
    [InlineData("not a card")]
    public void Entry_AnUnusableCardTitleFallsBackToTheId(string card)
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");
        lib.RecordingFile("meeting", "summary.md", "summary");
        lib.RecordingFile("meeting", "summary.json", card);

        var entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir));

        Assert.Equal("meeting", entry.Title);
        Assert.True(entry.IsComplete);
    }

    [Fact]
    public void Entry_AnEmptySummaryIsNotFinished()
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");
        lib.RecordingFile("meeting", "transcript.txt");
        lib.RecordingFile("meeting", "summary.md", "");

        var entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir, audioEnhance: false));

        Assert.False(entry.HasSummary);
        Assert.False(entry.IsComplete);
        Assert.Equal("Next: summarize", entry.Status);
    }

    [Fact]
    public void Entry_TheSavedProfileDecidesTheOptionalSteps()
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");
        lib.RecordingFile("meeting", "transcript.txt");
        lib.RecordingFile("meeting", "summary.md", "summary");
        lib.SaveProfile("meeting", "Talks");

        // run-wide enhancement is off, the profile's is on: the recording is
        // not finished without its enhanced audio
        var profiles = new[] { NewProfile(enhance: true), NewProfile("Talks", enhance: false, attribution: true) };
        var entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir, profiles, audioEnhance: false));

        Assert.Equal("Imported", entry.Status);
        Assert.True(entry.IsComplete);

        // without the summary the attribution is next (the profile asks for it, the run does not)
        File.Delete(Recordings.SummaryPath(lib.RecordingsDir, "meeting"));
        entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir, profiles,
            audioEnhance: false, speakerAttribution: false));
        Assert.Equal("Next: attribute speakers", entry.Status);

        // with timings and the diarization present, spelling correction is next
        lib.RecordingFile("meeting", "transcript.tsv", "start\tend\tspeaker\ttext\n0.000\t2.000\t\tHallo\n");
        lib.RecordingFile("meeting", "speakers.rttm", "rttm");
        lib.SaveProfile("meeting", "Talks");
        profiles =
        [
            NewProfile("Talks", enhance: false, attribution: true, spelling: true),
        ];
        entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir, profiles));
        Assert.Equal("Next: correct spelling", entry.Status);

        // a transcript no newer than its uncorrected copy was corrected already
        lib.RecordingFile("meeting", "transcript.raw.txt", "raw");
        File.SetLastWriteTimeUtc(Recordings.TranscriptPath(lib.RecordingsDir, "meeting"), DateTime.UnixEpoch);
        entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir, profiles));
        Assert.Equal("Next: summarize", entry.Status);
    }

    [Fact]
    public void Entry_AProfileWithoutTheSummaryBeingSavedAppliesTheRunWideSteps()
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");
        lib.RecordingFile("meeting", "transcript.txt");
        lib.SaveProfile("meeting", "Deleted");

        // the saved profile no longer exists: none of its steps apply
        var entry = Assert.Single(RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir, [NewProfile()], audioEnhance: false));

        Assert.Equal("Next: summarize", entry.Status);
    }

    [Fact]
    public void Entry_IsReadForOneRecordingWithoutSavedSettings()
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");
        var recording = Assert.Single(Recordings.ListLocal(lib.RecordingsDir));

        // no state directory: the run-wide settings apply
        var entry = RecordingLibrary.Entry(recording, lib.RecordingsDir);

        Assert.Equal("Next: enhance audio", entry.Status);
        Assert.False(entry.HasDerived);
        Assert.Equal(RecordingLibrary.Entry(recording, lib.RecordingsDir, null, null), entry);
    }

    [Fact]
    public void Entry_SpeakerAttributionWithoutTimingsIsNext()
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");
        lib.RecordingFile("meeting", "transcript.txt");
        lib.RecordingFile("meeting", "speakers.rttm", "rttm");
        var recording = Assert.Single(Recordings.ListLocal(lib.RecordingsDir));

        // the diarization exists but the transcript has no per-line times
        var entry = RecordingLibrary.Entry(recording, lib.RecordingsDir, speakerAttribution: true, audioEnhance: false);

        Assert.Equal("Next: attribute speakers", entry.Status);
    }

    [Fact]
    public void Find_ReadsTheNamedRecordingAsItIsNow()
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");
        lib.RecordingFile("other", "other.flac");
        Assert.Null(RecordingLibrary.Find(lib.RecordingsDir, "unknown")); // no such recording
        Assert.Null(RecordingLibrary.Find(Path.Combine(lib.RecordingsDir, "missing"), "meeting")); // no recordings directory

        // the arguments are those of List (here: the run-wide settings apply)
        var pending = RecordingLibrary.Find(lib.RecordingsDir, "meeting", audioEnhance: false);
        Assert.Equal("Next: transcribe", pending!.Status);
        Assert.False(pending.HasSummary);
        Assert.Equal(RecordingLibrary.List(lib.RecordingsDir, audioEnhance: false).Single(e => e.Id == "meeting"), pending);

        // the files a run added are read again
        lib.RecordingFile("meeting", "transcript.txt");
        lib.RecordingFile("meeting", "summary.md", "summary");
        lib.RecordingFile("meeting", "summary.json", Card);

        var done = RecordingLibrary.Find(lib.RecordingsDir, "meeting", lib.BaseDir);

        Assert.Equal("Team meeting", done!.Title);
        Assert.True(done.IsComplete);
        Assert.Equal(RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir).Single(e => e.Id == "meeting"), done);
    }

    [Fact]
    public void Entry_TheSavedProfileIsNamed()
    {
        using var lib = new Library();
        lib.RecordingFile("meeting", "meeting.flac");

        // without saved settings there is no profile
        Assert.Null(Assert.Single(RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir)).ProfileName);
        Assert.Null(Assert.Single(RecordingLibrary.List(lib.RecordingsDir)).ProfileName); // no state directory

        // the saved profile's name, also when no profile of that name exists any more
        lib.SaveProfile("meeting", "Talks");
        Assert.Equal("Talks", Assert.Single(RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir)).ProfileName);
        Assert.Equal("Talks", Assert.Single(RecordingLibrary.List(lib.RecordingsDir, lib.BaseDir, [NewProfile()])).ProfileName);
    }
}
