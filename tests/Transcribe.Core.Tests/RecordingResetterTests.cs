using System.IO;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class RecordingResetterTests
{
    private static (string RecordingsDir, string StateDir, TempDir Temp) CreateLibrary(string id, params string[] files)
    {
        var tmp = new TempDir();
        var recordingsDir = Path.Combine(tmp.Path, "recordings");
        var dir = Path.Combine(recordingsDir, id);
        Directory.CreateDirectory(dir);
        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(dir, file), file);
        }

        return (recordingsDir, Path.Combine(tmp.Path, "state"), tmp);
    }

    /// <summary>A trash that "moves" a file by deleting it, recording the path; fails on request.</summary>
    private sealed class FakeTrash(Func<string, Exception?>? failFor = null) : IDisposable
    {
        public List<string> Moved { get; } = [];
        public TempDir Bin { get; } = new();

        public Task<Exception?> MoveAsync(string path)
        {
            if (failFor is not null && failFor(path) is { } error)
            {
                return Task.FromResult<Exception?>(error);
            }

            var target = Path.Combine(Bin.Path, Path.GetFileName(path));
            File.Move(path, target);
            Moved.Add(path);
            return Task.FromResult<Exception?>(null);
        }

        public void Dispose() => Bin.Dispose();
    }

    private static void SaveNames(string stateDir, string id, string? profile, bool names)
    {
        AppState.Save(new AppSettings(@"D:\recordings", "cpu", null, null, null)
        {
            Profiles = [new Profile("A")],
        }, stateDir);
        AppState.SaveFileSettings(
            id,
            new FileSettings(names ? new Dictionary<string, string> { ["SPEAKER_00"] = "Mutter" } : null, profile),
            stateDir);
    }

    [Fact]
    public void DerivedFiles_ListsEverythingExceptTheAudioInOrder()
    {
        var (recordingsDir, _, tmp) = CreateLibrary("1700000000",
            "1700000000.flac", "transcript.txt", "summary.md", "speakers.rttm", "1700000000.enhanced.flac", "notes.txt");
        try
        {
            var derived = RecordingResetter.DerivedFiles(recordingsDir, "1700000000");

            Assert.Equal(
                [
                    Path.Combine(recordingsDir, "1700000000", "1700000000.enhanced.flac"),
                    Path.Combine(recordingsDir, "1700000000", "notes.txt"),
                    Path.Combine(recordingsDir, "1700000000", "speakers.rttm"),
                    Path.Combine(recordingsDir, "1700000000", "summary.md"),
                    Path.Combine(recordingsDir, "1700000000", "transcript.txt"),
                ],
                derived);
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Theory]
    [InlineData(".wav")]
    [InlineData(".flac")]
    public void DerivedFiles_KeepsEveryAudioFormat(string extension)
    {
        var (recordingsDir, _, tmp) = CreateLibrary("1700000001", "1700000001" + extension);
        try
        {
            Assert.Empty(RecordingResetter.DerivedFiles(recordingsDir, "1700000001"));
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public void DerivedFiles_IsEmptyWithoutADirectory()
    {
        using var tmp = new TempDir();

        Assert.Empty(RecordingResetter.DerivedFiles(tmp.Path, "1700000002"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"a\b")]
    [InlineData(@"C:\evil")]
    public void DerivedFiles_RejectsIdsThatEscapeTheRecordingsDirectory(string id)
    {
        using var tmp = new TempDir();

        Assert.Throws<ArgumentException>(() => RecordingResetter.DerivedFiles(tmp.Path, id));
    }

    [Fact]
    public async Task ResetAsync_MovesTheDerivedFilesAndKeepsTheAudioAndTheProfile()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000003", "1700000003.flac", "transcript.txt", "summary.md");
        try
        {
            SaveNames(stateDir, "1700000003", "A", names: true);
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000003", stateDir);

            Assert.Null(result.Error);
            Assert.Equal(2, result.MovedFiles.Count);
            Assert.Equal(
            [
                Path.Combine(recordingsDir, "1700000003", "summary.md"),
                Path.Combine(recordingsDir, "1700000003", "transcript.txt"),
            ], trash.Moved);
            Assert.True(File.Exists(Path.Combine(recordingsDir, "1700000003", "1700000003.flac"))); // the audio stays
            var settings = AppState.LoadFileSettings("1700000003", stateDir);
            Assert.NotNull(settings);
            Assert.Equal("A", settings.Profile); // the profile stays
            Assert.Null(settings.Speakers); // the names are forgotten: the naming step asks again
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ForgetsTheNamesOfARecordingWithoutDerivedFiles()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000004", "1700000004.wav");
        try
        {
            SaveNames(stateDir, "1700000004", "A", names: true);
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000004", stateDir);

            Assert.Null(result.Error);
            Assert.Empty(result.MovedFiles);
            Assert.Empty(trash.Moved);
            Assert.Null(AppState.LoadFileSettings("1700000004", stateDir)!.Speakers);
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_LeavesTheSettingsAloneWithoutSavedNames()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000005", "1700000005.flac", "transcript.txt");
        try
        {
            SaveNames(stateDir, "1700000005", null, names: false);
            var before = File.ReadAllText(Path.Combine(stateDir, AppState.FileName));
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000005", stateDir);

            Assert.Null(result.Error);
            Assert.Single(result.MovedFiles);
            Assert.Equal(before, File.ReadAllText(Path.Combine(stateDir, AppState.FileName))); // no rewrite without names
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_KeepsTheNamesWhenTheTrashFails()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000006", "1700000006.flac", "summary.md", "transcript.txt");
        try
        {
            SaveNames(stateDir, "1700000006", "A", names: true);
            var failure = new UnauthorizedAccessException("no access");
            using var trash = new FakeTrash(path => Path.GetFileName(path) == "transcript.txt" ? failure : null);
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000006", stateDir);

            Assert.Same(failure, result.Error);
            Assert.Equal([Path.Combine(recordingsDir, "1700000006", "summary.md")], result.MovedFiles); // moved before the failure
            Assert.NotNull(AppState.LoadFileSettings("1700000006", stateDir)!.Speakers); // retryable
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ToleratesAMissingStateFile()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000007", "1700000007.flac", "transcript.txt");
        try
        {
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000007", stateDir);

            Assert.Null(result.Error);
            Assert.Single(result.MovedFiles);
            Assert.Null(AppState.Load(stateDir));
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"a\b")]
    [InlineData(@"C:\evil")]
    public async Task ResetAsync_RejectsIdsThatEscapeTheRecordingsDirectory(string id)
    {
        var (_, stateDir, tmp) = CreateLibrary("1700000008");
        try
        {
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            await Assert.ThrowsAsync<ArgumentException>(() => resetter.ResetAsync(@"D:\recordings", id, stateDir));
            Assert.Empty(trash.Moved);
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public void TheConstructor_RequiresATrash()
    {
        Assert.Throws<ArgumentNullException>(() => new RecordingResetter(null!));
    }

    // -- resume at a step -------------------------------------------------------------------

    /// <summary>
    /// A library with every generated file of the pipeline: the enhanced
    /// audio, the transcript with its timing sidecars, the diarization, the
    /// uncorrected copy and the summary with the card outputs, plus a file
    /// the pipeline does not know.
    /// </summary>
    private static (string RecordingsDir, string StateDir, TempDir Temp) CreateFullLibrary(string id)
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary(id,
            id + ".flac", id + ".enhanced.flac", "transcript.txt", "transcript.json", "transcript.tsv",
            "speakers.rttm", "transcript.raw.txt", "summary.md", "summary.json", "summary.png",
            "summary.pptx", "summary.pdf", "notes.txt");
        // the transcript is the corrected copy of the raw copy: no newer than it
        var raw = Path.Combine(recordingsDir, id, "transcript.raw.txt");
        var transcript = Path.Combine(recordingsDir, id, "transcript.txt");
        File.WriteAllText(raw, "uncorrected");
        File.WriteAllText(transcript, "corrected");
        File.SetLastWriteTimeUtc(raw, new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(transcript, new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        return (recordingsDir, stateDir, tmp);
    }

    [Theory]
    [InlineData(ProcessingStep.Summarize, "summary.json|summary.md|summary.pdf|summary.png|summary.pptx")]
    [InlineData(ProcessingStep.Correct, "summary.json|summary.md|summary.pdf|summary.png|summary.pptx|transcript.raw.txt")]
    [InlineData(ProcessingStep.Attribute, "speakers.rttm|summary.json|summary.md|summary.pdf|summary.png|summary.pptx|transcript.raw.txt")]
    [InlineData(ProcessingStep.Transcribe,
        "summary.json|summary.md|summary.pdf|summary.png|summary.pptx|transcript.json|transcript.raw.txt|transcript.tsv|transcript.txt")]
    [InlineData(ProcessingStep.Enhance,
        "1700000010.enhanced.flac|notes.txt|speakers.rttm|summary.json|summary.md|summary.pdf|summary.png|summary.pptx|transcript.json|transcript.raw.txt|transcript.tsv|transcript.txt")]
    [InlineData(ProcessingStep.Import,
        "1700000010.enhanced.flac|notes.txt|speakers.rttm|summary.json|summary.md|summary.pdf|summary.png|summary.pptx|transcript.json|transcript.raw.txt|transcript.tsv|transcript.txt")]
    public void DerivedFiles_ForAStepListsTheOutputsOfThatStepAndTheLaterOnes(ProcessingStep step, string expected)
    {
        var (recordingsDir, _, tmp) = CreateFullLibrary("1700000010");
        try
        {
            var derived = RecordingResetter.DerivedFiles(recordingsDir, "1700000010", step);

            Assert.Equal(
                expected.Split('|').Select(file => Path.Combine(recordingsDir, "1700000010", file)).ToList(),
                derived);
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public void DerivedFiles_ForAStepIsEmptyWithoutADirectory()
    {
        using var tmp = new TempDir();

        Assert.Empty(RecordingResetter.DerivedFiles(tmp.Path, "1700000011", ProcessingStep.Transcribe));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"a\b")]
    [InlineData(@"C:\evil")]
    public void DerivedFiles_ForAStepRejectsIdsThatEscapeTheRecordingsDirectory(string id)
    {
        using var tmp = new TempDir();

        Assert.Throws<ArgumentException>(() => RecordingResetter.DerivedFiles(tmp.Path, id, ProcessingStep.Summarize));
    }

    [Fact]
    public void StepFiles_TheImportWritesNothing()
    {
        Assert.Empty(RecordingResetter.StepFiles(@"D:\recordings", "1700000012", ProcessingStep.Import));
    }

    [Fact]
    public void HasOutputs_FollowsTheStepOwnFiles()
    {
        var (recordingsDir, _, tmp) = CreateLibrary("1700000013", "1700000013.flac", "transcript.raw.txt");
        try
        {
            Assert.True(RecordingResetter.HasOutputs(recordingsDir, "1700000013", ProcessingStep.Correct));
            Assert.False(RecordingResetter.HasOutputs(recordingsDir, "1700000013", ProcessingStep.Summarize));
            Assert.False(RecordingResetter.HasOutputs(recordingsDir, "1700000013", ProcessingStep.Enhance)); // no enhanced copy
        }
        finally
        {
            tmp.Dispose();
        }

        var (enhanced, _, tmp2) = CreateLibrary("1700000013", "1700000013.flac", "1700000013.enhanced.flac");
        try
        {
            Assert.True(RecordingResetter.HasOutputs(enhanced, "1700000013", ProcessingStep.Enhance));
        }
        finally
        {
            tmp2.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ToTheSummaryMovesOnlyTheSummaryAndTheCardOutputs()
    {
        var (recordingsDir, stateDir, tmp) = CreateFullLibrary("1700000014");
        try
        {
            SaveNames(stateDir, "1700000014", "A", names: true);
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000014", ProcessingStep.Summarize, stateDir);

            Assert.Null(result.Error);
            Assert.Equal(5, result.MovedFiles.Count);
            Assert.Equal(
            [
                Path.Combine(recordingsDir, "1700000014", "summary.json"),
                Path.Combine(recordingsDir, "1700000014", "summary.md"),
                Path.Combine(recordingsDir, "1700000014", "summary.pdf"),
                Path.Combine(recordingsDir, "1700000014", "summary.png"),
                Path.Combine(recordingsDir, "1700000014", "summary.pptx"),
            ], trash.Moved);
            Assert.Equal("corrected", File.ReadAllText(Path.Combine(recordingsDir, "1700000014", "transcript.txt")));
            Assert.NotNull(AppState.LoadFileSettings("1700000014", stateDir)!.Speakers); // the names stay
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ToTheCorrectionPutsTheUncorrectedCopyBackAsTheTranscript()
    {
        var (recordingsDir, stateDir, tmp) = CreateFullLibrary("1700000015");
        try
        {
            SaveNames(stateDir, "1700000015", "A", names: true);
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000015", ProcessingStep.Correct, stateDir);

            Assert.Null(result.Error);
            Assert.Equal(6, result.MovedFiles.Count);
            Assert.Contains(Path.Combine(recordingsDir, "1700000015", "transcript.raw.txt"), result.MovedFiles);
            Assert.Equal("uncorrected", File.ReadAllText(Path.Combine(recordingsDir, "1700000015", "transcript.txt"))); // the correction's input again
            Assert.True(File.Exists(Path.Combine(recordingsDir, "1700000015", "speakers.rttm"))); // the diarization stays
            Assert.True(File.Exists(Path.Combine(recordingsDir, "1700000015", "transcript.tsv"))); // the timing stays
            Assert.NotNull(AppState.LoadFileSettings("1700000015", stateDir)!.Speakers); // the names stay
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ToTheCorrectionKeepsATranscriptNewerThanTheCopy()
    {
        var (recordingsDir, stateDir, tmp) = CreateFullLibrary("1700000016");
        try
        {
            // the transcript changed since the correction (a speaker re-label with other names)
            var transcript = Path.Combine(recordingsDir, "1700000016", "transcript.txt");
            File.SetLastWriteTimeUtc(transcript, new DateTime(2031, 1, 1, 12, 0, 0, DateTimeKind.Utc));
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000016", ProcessingStep.Correct, stateDir);

            Assert.Null(result.Error);
            Assert.Equal("corrected", File.ReadAllText(transcript)); // it is what the next correction starts from
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ToTheCorrectionWithoutACopyLeavesTheTranscript()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000017", "1700000017.flac", "transcript.txt");
        try
        {
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000017", ProcessingStep.Correct, stateDir);

            Assert.Null(result.Error);
            Assert.Empty(result.MovedFiles); // never corrected: nothing of this step to move
            Assert.True(File.Exists(Path.Combine(recordingsDir, "1700000017", "transcript.txt"))); // the transcript is the correction's input
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Theory]
    [InlineData(ProcessingStep.Attribute)]
    [InlineData(ProcessingStep.Enhance)]
    [InlineData(ProcessingStep.Import)]
    public async Task ResetAsync_ToAStepBeforeTheCorrectionForgetsTheNames(ProcessingStep step)
    {
        var (recordingsDir, stateDir, tmp) = CreateFullLibrary("1700000018");
        try
        {
            SaveNames(stateDir, "1700000018", "A", names: true);
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000018", step, stateDir);

            Assert.Null(result.Error);
            Assert.Contains(Path.Combine(recordingsDir, "1700000018", "speakers.rttm"), result.MovedFiles);
            Assert.Null(AppState.LoadFileSettings("1700000018", stateDir)!.Speakers); // the naming step asks again
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ToTheTranscriptionKeepsTheNamesAndTheDiarization()
    {
        var (recordingsDir, stateDir, tmp) = CreateFullLibrary("1700000019");
        try
        {
            SaveNames(stateDir, "1700000019", "A", names: true);
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000019", ProcessingStep.Transcribe, stateDir);

            Assert.Null(result.Error);
            Assert.Equal(
            [
                Path.Combine(recordingsDir, "1700000019", "summary.json"),
                Path.Combine(recordingsDir, "1700000019", "summary.md"),
                Path.Combine(recordingsDir, "1700000019", "summary.pdf"),
                Path.Combine(recordingsDir, "1700000019", "summary.png"),
                Path.Combine(recordingsDir, "1700000019", "summary.pptx"),
                Path.Combine(recordingsDir, "1700000019", "transcript.json"),
                Path.Combine(recordingsDir, "1700000019", "transcript.raw.txt"),
                Path.Combine(recordingsDir, "1700000019", "transcript.tsv"),
                Path.Combine(recordingsDir, "1700000019", "transcript.txt"),
            ], result.MovedFiles);
            Assert.True(File.Exists(Path.Combine(recordingsDir, "1700000019", "speakers.rttm"))); // the diarization stays
            Assert.True(File.Exists(Path.Combine(recordingsDir, "1700000019", "1700000019.enhanced.flac"))); // the enhanced audio stays
            Assert.NotNull(AppState.LoadFileSettings("1700000019", stateDir)!.Speakers); // the names stay
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ToAStepKeepsTheNamesWhenTheTrashFails()
    {
        var (recordingsDir, stateDir, tmp) = CreateFullLibrary("1700000020");
        try
        {
            SaveNames(stateDir, "1700000020", "A", names: true);
            var failure = new UnauthorizedAccessException("no access");
            using var trash = new FakeTrash(path => Path.GetFileName(path) == "transcript.raw.txt" ? failure : null);
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000020", ProcessingStep.Attribute, stateDir);

            Assert.Same(failure, result.Error);
            Assert.NotNull(AppState.LoadFileSettings("1700000020", stateDir)!.Speakers); // retryable
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ToAStepWithoutNamesLeavesTheSettingsAlone()
    {
        var (recordingsDir, stateDir, tmp) = CreateFullLibrary("1700000021");
        try
        {
            SaveNames(stateDir, "1700000021", null, names: false);
            var before = File.ReadAllText(Path.Combine(stateDir, AppState.FileName));
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000021", ProcessingStep.Attribute, stateDir);

            Assert.Null(result.Error);
            Assert.Equal(before, File.ReadAllText(Path.Combine(stateDir, AppState.FileName))); // no rewrite without names
        }
        finally
        {
            tmp.Dispose();
        }
    }

    [Fact]
    public async Task ResetAsync_ToAStepIsIdempotentWithoutItsFiles()
    {
        var (recordingsDir, stateDir, tmp) = CreateLibrary("1700000022", "1700000022.flac");
        try
        {
            using var trash = new FakeTrash();
            var resetter = new RecordingResetter(trash.MoveAsync);

            var result = await resetter.ResetAsync(recordingsDir, "1700000022", ProcessingStep.Summarize, stateDir);

            Assert.Null(result.Error);
            Assert.Empty(result.MovedFiles);
            Assert.Empty(trash.Moved);
        }
        finally
        {
            tmp.Dispose();
        }
    }
}
