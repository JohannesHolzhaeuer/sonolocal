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
}
