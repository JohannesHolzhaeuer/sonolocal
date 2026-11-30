using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class PlaudTests
{
    private static readonly string[] ExpectedListCommand = ["plaude", "--backend", "ble", "files", "list", "--output", "json"];
    private static readonly string[] ExpectedUsbListCommand = ["plaude", "--backend", "usb", "--mount", "E:\\", "files", "list", "--output", "json"];
    private static readonly string[] ExpectedBackends = ["ble", "usb"];

    private const string ValidPayload = """
        [
          {"id": "rec-1", "kind": "asr", "started_at_unix_seconds": 1730000000, "wav_size": 0, "asr_size": 1600},
          {"id": "rec-2", "kind": "wav", "started_at_unix_seconds": 1730000100, "wav_size": 32512, "asr_size": 0, "extra": "ignored"}
        ]
        """;

    [Fact]
    public void ParseRecordings_ParsesEntries()
    {
        var recordings = Plaud.ParseRecordings(ValidPayload);
        Assert.Equal(2, recordings.Count);
        Assert.Equal("rec-1", recordings[0].Id);
        Assert.Equal("asr", recordings[0].Kind);
        Assert.Equal(1730000000L, recordings[0].StartedAtUnixSeconds);
        Assert.Equal(0L, recordings[0].WavSize);
        Assert.Equal(1600L, recordings[0].AsrSize);
        Assert.Equal("wav", recordings[1].Kind);
        Assert.Equal(32512L, recordings[1].WavSize);
    }

    [Fact]
    public void StartedAt_IsLocalTime()
    {
        var recording = Plaud.ParseRecordings(ValidPayload)[0];
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1730000000).LocalDateTime, recording.StartedAt);
    }

    [Fact]
    public void DurationSeconds_AsrUsesOpusFrameRate()
    {
        // 1600 bytes / 80 bytes per frame * 20 ms = 400 ms
        var recording = Plaud.ParseRecordings(ValidPayload)[0];
        Assert.Equal(0.4, recording.DurationSeconds, 6);
    }

    [Fact]
    public void DurationSeconds_WavUsesPcmRateMinusHeader()
    {
        // (32512 - 512) / 32000 B/s = 1.0 s
        var recording = Plaud.ParseRecordings(ValidPayload)[1];
        Assert.Equal(1.0, recording.DurationSeconds, 6);
    }

    [Fact]
    public void DurationSeconds_ZeroWhenNoSizes()
    {
        var recording = new Recording("x", "asr", 0, 0, 0);
        Assert.Equal(0.0, recording.DurationSeconds);
    }

    [Fact]
    public void DurationSeconds_WavSmallerThanHeaderIsZero()
    {
        var recording = new Recording("x", "wav", 0, 100, 0);
        Assert.Equal(0.0, recording.DurationSeconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{not json")]
    public void ParseRecordings_NonJsonThrows(string payload)
    {
        var exc = Assert.Throws<PlaudException>(() => Plaud.ParseRecordings(payload));
        Assert.StartsWith("plaude did not print JSON", exc.Message);
    }

    [Theory]
    [InlineData("{\"id\": \"rec-1\"}")]
    [InlineData("3")]
    public void ParseRecordings_NonArrayThrows(string payload)
    {
        var exc = Assert.Throws<PlaudException>(() => Plaud.ParseRecordings(payload));
        Assert.StartsWith("unexpected plaude output", exc.Message);
    }

    [Fact]
    public void ParseRecordings_NonObjectEntryThrows()
    {
        var exc = Assert.Throws<PlaudException>(() => Plaud.ParseRecordings("[1]"));
        Assert.Contains("recording #0 is not a JSON object", exc.Message);
    }

    [Fact]
    public void ParseRecordings_MissingKeysThrows()
    {
        var exc = Assert.Throws<PlaudException>(() => Plaud.ParseRecordings("""
            [{"id": "rec-1", "kind": "asr"}]
            """));
        Assert.Contains("missing keys: started_at_unix_seconds, wav_size, asr_size", exc.Message);
    }

    [Fact]
    public void ParseRecordings_MissingIdThrows()
    {
        var exc = Assert.Throws<PlaudException>(() => Plaud.ParseRecordings("""
            [{"kind": "asr", "started_at_unix_seconds": 1, "wav_size": 2, "asr_size": 3}]
            """));
        Assert.Contains("missing keys: id", exc.Message);
    }

    [Fact]
    public void ParseRecordings_MissingKindThrows()
    {
        var exc = Assert.Throws<PlaudException>(() => Plaud.ParseRecordings("""
            [{"id": "rec-1", "started_at_unix_seconds": 1, "wav_size": 2, "asr_size": 3}]
            """));
        Assert.Contains("missing keys: kind", exc.Message);
    }

    [Fact]
    public void DescribeFailure_DeviceUnreachableWithHint()
    {
        var exc = Plaud.DescribeFailure(Plaud.ExitDeviceUnreachable, "line one\nble connection dropped");
        Assert.Contains("unreachable", exc.Message);
        Assert.Contains("ble connection dropped", exc.Message);
        Assert.NotEmpty(exc.Hint);
    }

    [Fact]
    public void DescribeFailure_DeviceUnreachableWithoutDetail()
    {
        var exc = Plaud.DescribeFailure(Plaud.ExitDeviceUnreachable, "");
        Assert.Contains("unreachable", exc.Message);
        Assert.DoesNotContain("()", exc.Message);
    }

    [Fact]
    public void DescribeFailure_AuthRequired()
    {
        var exc = Plaud.DescribeFailure(Plaud.ExitAuthRequired, "x");
        Assert.Contains("auth token", exc.Message);
        Assert.Contains("plaude auth bootstrap", exc.Hint);
    }

    [Fact]
    public void DescribeFailure_TokenRejected()
    {
        var exc = Plaud.DescribeFailure(Plaud.ExitTokenRejected, "x");
        Assert.Contains("rejected", exc.Message);
        Assert.Contains("fresh token", exc.Hint);
    }

    [Fact]
    public void DescribeFailure_GenericWithAndWithoutDetail()
    {
        Assert.Contains("exit code 3", Plaud.DescribeFailure(3, "boom\n").Message);
        Assert.Equal("plaude failed with exit code 3", Plaud.DescribeFailure(3, "  \n").Message);
        Assert.Empty(Plaud.DescribeFailure(3, "x").Hint);
    }

    private static ProcessRunner.CommandRunner Capturing((string[] Command, int Timeout)?[] sink, (int Rc, string Out, string Err) result) =>
        (cmd, timeoutMs, _, _) =>
        {
            sink[0] = (cmd, timeoutMs);
            return result;
        };

    private static ProcessRunner.CommandRunner Ok(string stdout) => (_, _, _, _) => (Plaud.ExitOk, stdout, "");

    [Fact]
    public void ListRecordings_BuildsCommandAndParses()
    {
        (string[] Command, int Timeout)?[] seen = [null];
        var recordings = Plaud.ListRecordings("plaude", Capturing(seen, (Plaud.ExitOk, ValidPayload, "")), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, recordings.Count);
        Assert.Equal(ExpectedListCommand, seen[0]!.Value.Command);
        Assert.Equal(Plaud.ListTimeoutMs, seen[0]!.Value.Timeout);
    }

    [Fact]
    public void ListRecordings_UsbWithMount()
    {
        (string[] Command, int Timeout)?[] seen = [null];
        Plaud.ListRecordings("plaude", Capturing(seen, (Plaud.ExitOk, "[]", "")), backend: "usb", mount: "E:\\", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ExpectedUsbListCommand, seen[0]!.Value.Command);
    }

    [Fact]
    public void ListRecordings_UnknownBackendThrows()
    {
        var exc = Assert.Throws<PlaudException>(() => Plaud.ListRecordings("plaude", Ok("[]"), backend: "wifi", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("unknown plaude backend", exc.Message);
    }

    [Fact]
    public void ListRecordings_NonZeroExitThrowsMappedError()
    {
        ProcessRunner.CommandRunner runner = (_, _, _, _) => (Plaud.ExitDeviceUnreachable, "gone", "");
        Assert.Throws<PlaudException>(() => Plaud.ListRecordings("plaude", runner, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ListRecordings_EmptyList()
    {
        Assert.Empty(Plaud.ListRecordings("plaude", Ok("[]"), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void PullOne_BuildsCommandAndReturnsWav()
    {
        using var dir = new TempDir();
        var dest = Plaud.RecordingDir(dir.Path, "1730000000");
        (string[] Command, int Timeout)?[] seen = [null];
        var runner = (ProcessRunner.CommandRunner)((cmd, timeoutMs, _, _) =>
        {
            seen[0] = (cmd, timeoutMs);
            Directory.CreateDirectory(dest);
            File.WriteAllText(Path.Combine(dest, "1730000000.wav"), "wav");
            return (Plaud.ExitOk, "", "");
        });
        var wav = Plaud.PullOne("plaude", runner, "1730000000", dest, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Path.Combine(dest, "1730000000.wav"), wav);
        Assert.Equal(
            new[]
            {
                "plaude", "--backend", "ble",
                "--timeout", (Plaud.PullTimeoutMs / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture),
                "files", "pull-one", "1730000000", "-o", dest, "--resume",
            },
            seen[0]!.Value.Command);
        Assert.Equal(Plaud.PullTimeoutMs, seen[0]!.Value.Timeout);
    }

    [Fact]
    public void PullOne_UsbWithMount()
    {
        using var dir = new TempDir();
        var dest = Plaud.RecordingDir(dir.Path, "1730000001");
        (string[] Command, int Timeout)?[] seen = [null];
        var runner = (ProcessRunner.CommandRunner)((cmd, _, _, _) =>
        {
            seen[0] = (cmd, 0);
            Directory.CreateDirectory(dest);
            File.WriteAllText(Path.Combine(dest, "1730000001.wav"), "wav");
            return (Plaud.ExitOk, "", "");
        });
        Plaud.PullOne("plaude", runner, "1730000001", dest, backend: "usb", mount: "E:\\", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(
            new[]
            {
                "plaude", "--backend", "usb", "--mount", "E:\\",
                "--timeout", (Plaud.PullTimeoutMs / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture),
                "files", "pull-one", "1730000001", "-o", dest, "--resume",
            },
            seen[0]!.Value.Command);
    }

    [Fact]
    public void PullOne_UnknownBackendThrows()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<PlaudException>(
            () => Plaud.PullOne("plaude", Ok(""), "1", dir.Path, backend: "wifi", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("unknown plaude backend", exc.Message);
    }

    [Fact]
    public void PullOne_NonZeroExitThrowsMappedError()
    {
        using var dir = new TempDir();
        ProcessRunner.CommandRunner runner = (_, _, _, _) => (Plaud.ExitDeviceUnreachable, "gone", "");
        var exc = Assert.Throws<PlaudException>(() => Plaud.PullOne("plaude", runner, "1", dir.Path, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("unreachable", exc.Message);
    }

    [Fact]
    public void PullOne_NoFileAppearedThrows()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<PlaudException>(() => Plaud.PullOne("plaude", Ok(""), "1", dir.Path, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("no file for 1 appeared", exc.Message);
    }

    [Fact]
    public void PullOne_AsButNoWavThrowsWithHint()
    {
        using var dir = new TempDir();
        var dest = Plaud.RecordingDir(dir.Path, "1730000002");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Plaud.AsrPath(dir.Path, "1730000002"), "asr");
        var exc = Assert.Throws<PlaudException>(() => Plaud.PullOne("plaude", Ok(""), "1730000002", dest, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("no playable WAV was produced", exc.Message);
        Assert.NotEmpty(exc.Hint);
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
        Assert.True(Plaud.IsAudioFile(path));

    [Theory]
    [InlineData("1730000000.WAV")]
    [InlineData(@"C:\Recordings\1730000000.Flac")]
    public void IsAudioFile_IsCaseInsensitiveAndIgnoresDirectory(string path) =>
        Assert.True(Plaud.IsAudioFile(path));

    [Theory]
    [InlineData("1730000000.asr")]
    [InlineData("1730000000.txt")]
    [InlineData("1730000000")]
    [InlineData("1730000000.wave")]
    public void IsAudioFile_FalseForUnsupportedExtensions(string path) =>
        Assert.False(Plaud.IsAudioFile(path));

    [Fact]
    public void IsDownloaded_ChecksAudioFilesInSubdirectory()
    {
        using var dir = new TempDir();
        Assert.False(Plaud.IsDownloaded(dir.Path, "1730000000"));
        dir.CreateFile("1730000000/1730000000.asr");
        Assert.True(Plaud.IsDownloaded(dir.Path, "1730000000"));
        dir.CreateFile("1730000001/1730000001.wav");
        Assert.True(Plaud.IsDownloaded(dir.Path, "1730000001"));
        // the old flat layout no longer counts
        dir.CreateFile("1730000002.wav");
        Assert.False(Plaud.IsDownloaded(dir.Path, "1730000002"));
    }

    [Fact]
    public void IsImported_RequiresTranscriptAndSummary()
    {
        using var dir = new TempDir();
        Assert.False(Plaud.IsImported(dir.Path, "1730000000"));
        dir.CreateFile("1730000000/1730000000.wav");
        Assert.False(Plaud.IsImported(dir.Path, "1730000000")); // audio alone is not imported
        dir.CreateFile("1730000000/transcript.txt");
        Assert.False(Plaud.IsImported(dir.Path, "1730000000")); // transcript alone is not imported
        dir.CreateFile("1730000000/summary.md");
        Assert.True(Plaud.IsImported(dir.Path, "1730000000"));
    }

    [Fact]
    public void Layout_HelpersPointNextToTheAudio()
    {
        using var dir = new TempDir();
        var root = dir.Path;
        Assert.Equal(Path.Combine(root, "1730000000"), Plaud.RecordingDir(root, "1730000000"));
        Assert.Equal(Path.Combine(root, "1730000000", "1730000000.wav"), Plaud.AudioPath(root, "1730000000"));
        Assert.Equal(Path.Combine(root, "1730000000", "1730000000.asr"), Plaud.AsrPath(root, "1730000000"));
        Assert.Equal(Path.Combine(root, "1730000000", "transcript.txt"), Plaud.TranscriptPath(root, "1730000000"));
        Assert.Equal(Path.Combine(root, "1730000000", "summary.md"), Plaud.SummaryPath(root, "1730000000"));
    }

    [Fact]
    public void ListLocal_ReturnsPerRecordingSubdirectories()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000100/1730000100.wav");
        dir.CreateFile("1730000200/1730000200.asr"); // playable audio only via the Opus sidecar
        dir.CreateFile("1730000000/1730000000.wav");
        dir.CreateFile("1730000000/1730000000.asr");
        dir.CreateFile("1730000000/transcript.txt");
        dir.CreateFile("1730000000/summary.md");
        dir.CreateFile("notes/1730000005.wav"); // not a timestamp: ignored
        dir.CreateFile("stray.txt"); // not a directory: ignored

        var local = Plaud.ListLocal(dir.Path);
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
        Assert.Empty(Plaud.ListLocal(Path.Combine(dir.Path, "nope")));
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
        var files = Plaud.ListAudioFiles(dir.Path);
        Assert.Equal(
            [Path.Combine(dir.Path, "a.wav"), Path.Combine(dir.Path, "b.mp3"), Path.Combine(dir.Path, "c.flac")],
            files);
    }

    [Fact]
    public void ListAudioFiles_MissingDirectoryIsEmpty()
    {
        using var dir = new TempDir();
        Assert.Empty(Plaud.ListAudioFiles(Path.Combine(dir.Path, "nope")));
    }

    [Fact]
    public void FindPlaud_FindsExecutableOnPath()
    {
        using var fake = new TempDir("bin");
        var exe = Path.Combine(fake.Path, "plaude.exe");
        File.WriteAllBytes(exe, [0x00]);
        var original = Environment.GetEnvironmentVariable("PATH")!;
        Environment.SetEnvironmentVariable("PATH", fake.Path + Path.PathSeparator + original);
        try
        {
            Assert.Equal(exe, Plaud.FindPlaud());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    [Fact]
    public void FindPlaud_NullWhenAbsent()
    {
        var original = Environment.GetEnvironmentVariable("PATH")!;
        Environment.SetEnvironmentVariable("PATH", "");
        try
        {
            Assert.Null(Plaud.FindPlaud());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    [Fact]
    public void Constants_MatchThePlaudeContract()
    {
        Assert.Equal(0, Plaud.ExitOk);
        Assert.Equal(69, Plaud.ExitDeviceUnreachable);
        Assert.Equal(77, Plaud.ExitAuthRequired);
        Assert.Equal(78, Plaud.ExitTokenRejected);
        Assert.Equal(ExpectedBackends, Plaud.Backends);
    }

    // -- multi-source audio files ------------------------------------------------------

    [Fact]
    public void FindAudio_ReturnsTheAudioFileWhateverItsFormat()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000000/1730000000.wav", "wav");
        Assert.Equal(Path.Combine(dir.Path, "1730000000", "1730000000.wav"), Plaud.FindAudio(dir.Path, "1730000000"));
        dir.CreateFile("Q3 review/Q3 review.flac", "flac");
        Assert.Equal(Path.Combine(dir.Path, "Q3 review", "Q3 review.flac"), Plaud.FindAudio(dir.Path, "Q3 review"));
        dir.CreateFile("7f3a/7f3a.m4a", "m4a");
        Assert.Equal(Path.Combine(dir.Path, "7f3a", "7f3a.m4a"), Plaud.FindAudio(dir.Path, "7f3a"));
    }

    [Fact]
    public void FindAudio_PrefersTheWavOverOtherFormats()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000000/1730000000.flac", "flac");
        dir.CreateFile("1730000000/1730000000.wav", "wav");
        Assert.Equal(Path.Combine(dir.Path, "1730000000", "1730000000.wav"), Plaud.FindAudio(dir.Path, "1730000000"));
    }

    [Fact]
    public void FindAudio_NullWhenNoAudio()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000000/transcript.txt", "t");
        Assert.Null(Plaud.FindAudio(dir.Path, "1730000000"));
    }

    [Fact]
    public void IsDownloaded_CountsAnyAudioFormat()
    {
        using var dir = new TempDir();
        Assert.False(Plaud.IsDownloaded(dir.Path, "Q3 review"));
        dir.CreateFile("Q3 review/Q3 review.flac");
        Assert.True(Plaud.IsDownloaded(dir.Path, "Q3 review"));
    }

    [Fact]
    public void ListLocal_ReportsImportedAndCloudRecordings()
    {
        using var dir = new TempDir();
        dir.CreateFile("1730000000/1730000000.wav");
        dir.CreateFile("Q3 review/Q3 review.flac");
        dir.CreateFile("7f3a9c2e1b4d5f608192/7f3a9c2e1b4d5f608192.flac");
        dir.CreateFile("notes/readme.txt"); // no audio, not a timestamp: ignored

        var local = Plaud.ListLocal(dir.Path);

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
        var local = Plaud.ListLocal(dir.Path);
        Assert.Single(local);
        Assert.Equal("1730000000", local[0].Id);
        Assert.False(local[0].HasAudio);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1730000000).LocalDateTime, local[0].StartedAt);
    }
}
