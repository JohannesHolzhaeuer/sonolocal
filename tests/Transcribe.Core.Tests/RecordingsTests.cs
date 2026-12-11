using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class RecordingsTests
{
    [Fact]
    public void AudioExtensions_ListsTheFormatsWhisperDecodes()
    {
        Assert.Equal(
            [".wav", ".flac", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".aiff"],
            Recordings.AudioExtensions);
    }

    [Theory]
    [InlineData("1730000000.wav")]
    [InlineData("1730000000.flac")]
    [InlineData("1730000000.mp3")]
    [InlineData("1730000000.m4a")]
    [InlineData("1730000000.aac")]
    [InlineData("1730000000.ogg")]
    [InlineData("1730000000.opus")]
    [InlineData("1730000000.aiff")]
    public void IsAudioFile_TrueForSupportedExtensions(string path) =>
        Assert.True(Recordings.IsAudioFile(path));

    [Theory]
    [InlineData("1730000000.WAV")]
    [InlineData(@"C:\Recordings\1730000000.Flac")]
    public void IsAudioFile_IsCaseInsensitiveAndIgnoresDirectory(string path) =>
        Assert.True(Recordings.IsAudioFile(path));

    [Theory]
    [InlineData("1730000000.asr")]
    [InlineData("1730000000.txt")]
    [InlineData("1730000000")]
    [InlineData("1730000000.wave")]
    public void IsAudioFile_FalseForUnsupportedExtensions(string path) =>
        Assert.False(Recordings.IsAudioFile(path));

    [Fact]
    public void Layout_HelpersPointNextToTheAudio()
    {
        using var dir = new TempDir();
        var root = dir.Path;
        Assert.Equal(Path.Combine(root, "1730000000"), Recordings.RecordingDir(root, "1730000000"));
        Assert.Equal(Path.Combine(root, "1730000000", "1730000000.wav"), Recordings.AudioPath(root, "1730000000"));
        Assert.Equal(
            Path.Combine(root, "1730000000", "1730000000.enhanced.flac"),
            Recordings.EnhancedAudioPath(root, "1730000000"));
        Assert.Equal(Path.Combine(root, "1730000000", "transcript.txt"), Recordings.TranscriptPath(root, "1730000000"));
        Assert.Equal(
            Path.Combine(root, "1730000000", "transcript.raw.txt"),
            Recordings.RawTranscriptPath(root, "1730000000"));
        Assert.Equal(Path.Combine(root, "1730000000", "summary.md"), Recordings.SummaryPath(root, "1730000000"));
    }

    [Fact]
    public void IsDownloaded_ChecksAudioFilesInSubdirectory()
    {
        using var dir = new TempDir();
        Assert.False(Recordings.IsDownloaded(dir.Path, "1730000000"));
        dir.CreateFile("1730000000/1730000000.wav");
        Assert.True(Recordings.IsDownloaded(dir.Path, "1730000000"));
        // the old flat layout no longer counts
        dir.CreateFile("1730000002.wav");
        Assert.False(Recordings.IsDownloaded(dir.Path, "1730000002"));
    }

    [Fact]
    public void IsDownloaded_CountsAnyAudioFormat()
    {
        using var dir = new TempDir();
        Assert.False(Recordings.IsDownloaded(dir.Path, "Q3 review"));
        dir.CreateFile("Q3 review/Q3 review.flac");
        Assert.True(Recordings.IsDownloaded(dir.Path, "Q3 review"));
    }

    [Fact]
    public void IsImported_RequiresTranscriptAndSummary()
    {
        using var dir = new TempDir();
        Assert.False(Recordings.IsImported(dir.Path, "1730000000"));
        dir.CreateFile("1730000000/1730000000.wav");
        Assert.False(Recordings.IsImported(dir.Path, "1730000000")); // audio alone is not imported
        dir.CreateFile("1730000000/transcript.txt");
        Assert.False(Recordings.IsImported(dir.Path, "1730000000")); // transcript alone is not imported
        dir.CreateFile("1730000000/summary.md");
        Assert.True(Recordings.IsImported(dir.Path, "1730000000"));
    }

    [Fact]
    public void FindAudio_ReturnsTheAudioFileWhateverItsFormat()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000000/1730000000.wav", "wav");
        Assert.Equal(Path.Combine(dir.Path, "1730000000", "1730000000.wav"), Recordings.FindAudio(dir.Path, "1730000000"));
        dir.CreateFile("Q3 review/Q3 review.flac", "flac");
        Assert.Equal(Path.Combine(dir.Path, "Q3 review", "Q3 review.flac"), Recordings.FindAudio(dir.Path, "Q3 review"));
        dir.CreateFile("7f3a/7f3a.m4a", "m4a");
        Assert.Equal(Path.Combine(dir.Path, "7f3a", "7f3a.m4a"), Recordings.FindAudio(dir.Path, "7f3a"));
    }

    [Fact]
    public void FindAudio_PrefersTheWavOverOtherFormats()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000000/1730000000.flac", "flac");
        dir.CreateFile("1730000000/1730000000.wav", "wav");
        Assert.Equal(Path.Combine(dir.Path, "1730000000", "1730000000.wav"), Recordings.FindAudio(dir.Path, "1730000000"));
    }

    [Fact]
    public void FindAudio_NullWhenNoAudio()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000000/transcript.txt", "t");
        Assert.Null(Recordings.FindAudio(dir.Path, "1730000000"));
    }

    [Fact]
    public void LocalRecording_IsCompleteRequiresAllThreeOutputs()
    {
        Assert.True(new Recordings.LocalRecording("1", DateTime.UnixEpoch, true, true, true).IsComplete);
        Assert.False(new Recordings.LocalRecording("1", DateTime.UnixEpoch, false, true, true).IsComplete);
        Assert.False(new Recordings.LocalRecording("1", DateTime.UnixEpoch, true, false, true).IsComplete);
        Assert.False(new Recordings.LocalRecording("1", DateTime.UnixEpoch, true, true, false).IsComplete);
    }

    [Fact]
    public void ListLocal_ReturnsPerRecordingSubdirectories()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000100/1730000100.wav");
        dir.CreateFile("1730000200/1730000200.mp3");
        dir.CreateFile("1730000000/1730000000.wav");
        dir.CreateFile("1730000000/transcript.txt");
        dir.CreateFile("1730000000/summary.md");
        dir.CreateFile("notes/1730000005.wav"); // not a timestamp: ignored
        dir.CreateFile("stray.txt"); // not a directory: ignored

        var local = Recordings.ListLocal(dir.Path);
        Assert.Equal(3, local.Count);
        Assert.Equal("1730000000", local[0].Id);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeSeconds(1730000000).LocalDateTime,
            local[0].StartedAt);
        Assert.True(local[0].HasAudio);
        Assert.True(local[0].HasTranscript);
        Assert.True(local[0].HasSummary);
        Assert.True(local[0].IsComplete);
        Assert.Equal("1730000100", local[1].Id);
        Assert.True(local[1].HasAudio);
        Assert.False(local[1].HasTranscript);
        Assert.False(local[1].HasSummary);
        Assert.False(local[1].IsComplete);
        Assert.Equal("1730000200", local[2].Id);
        Assert.True(local[2].HasAudio);
        Assert.False(local[2].HasTranscript);
        Assert.False(local[2].HasSummary);
        Assert.False(local[2].IsComplete);
    }

    [Fact]
    public void ListLocal_MissingDirectoryIsEmpty()
    {
        using var dir = new TempDir();
        Assert.Empty(Recordings.ListLocal(Path.Combine(dir.Path, "nope")));
    }

    [Fact]
    public void ListLocal_ReportsImportedAndDownloadedRecordings()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000000/1730000000.wav");
        dir.CreateFile("Q3 review/Q3 review.flac");
        dir.CreateFile("7f3a9c2e1b4d5f608192/7f3a9c2e1b4d5f608192.flac");
        dir.CreateFile("notes/readme.txt"); // no audio, not a timestamp: ignored

        var local = Recordings.ListLocal(dir.Path);

        Assert.Equal(3, local.Count);
        Assert.Equal("1730000000", local[0].Id);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1730000000).LocalDateTime, local[0].StartedAt);
        Assert.Equal("7f3a9c2e1b4d5f608192", local[1].Id);
        Assert.True(local[1].HasAudio);
        Assert.Equal("Q3 review", local[2].Id);
        // non-timestamp ids take the start time from the audio file
        Assert.Equal(File.GetLastWriteTime(Path.Combine(dir.Path, "Q3 review", "Q3 review.flac")), local[2].StartedAt);
    }

    [Fact]
    public void ListLocal_TimestampDirectoryWithoutAudioKeepsTheIdTime()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000000/transcript.txt");
        var local = Recordings.ListLocal(dir.Path);
        Assert.Single(local);
        Assert.Equal("1730000000", local[0].Id);
        Assert.False(local[0].HasAudio);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1730000000).LocalDateTime, local[0].StartedAt);
    }

    [Fact]
    public void ListAudioFiles_ReturnsSortedAudioFilesOnly()
    {
        using var dir = new TempDir();
        dir.CreateFile("b.mp3");
        dir.CreateFile("a.wav");
        dir.CreateFile("c.flac");
        dir.CreateFile("notes.txt"); // not audio
        dir.CreateFile("sub/d.wav"); // not recursive
        var files = Recordings.ListAudioFiles(dir.Path);
        Assert.Equal(
            [Path.Combine(dir.Path, "a.wav"), Path.Combine(dir.Path, "b.mp3"), Path.Combine(dir.Path, "c.flac")],
            files);
    }

    [Fact]
    public void ListAudioFiles_MissingDirectoryIsEmpty()
    {
        using var dir = new TempDir();
        Assert.Empty(Recordings.ListAudioFiles(Path.Combine(dir.Path, "nope")));
    }
}
