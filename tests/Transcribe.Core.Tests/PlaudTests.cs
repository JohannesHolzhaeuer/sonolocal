using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class PlaudTests
{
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

    [Fact]
    public void ListRecordings_BuildsCommandAndParses()
    {
        string[]? seen = null;
        var runner = (Plaud.PlaudRunner)(cmd =>
        {
            seen = cmd;
            return (Plaud.ExitOk, ValidPayload, "");
        });
        var recordings = Plaud.ListRecordings("plaude", runner);
        Assert.Equal(2, recordings.Count);
        Assert.Equal(new[] { "plaude", "--backend", "ble", "files", "list", "--output", "json" }, seen);
    }

    [Fact]
    public void ListRecordings_UsbWithMount()
    {
        string[]? seen = null;
        var runner = (Plaud.PlaudRunner)(cmd =>
        {
            seen = cmd;
            return (Plaud.ExitOk, "[]", "");
        });
        Assert.Empty(Plaud.ListRecordings("plaude", runner, backend: "usb", mount: "E:\\"));
        Assert.Equal(new[] { "plaude", "--backend", "usb", "--mount", "E:\\", "files", "list", "--output", "json" }, seen);
    }

    [Fact]
    public void ListRecordings_UnknownBackendThrows()
    {
        var runner = (Plaud.PlaudRunner)(_ => (Plaud.ExitOk, "[]", ""));
        var exc = Assert.Throws<PlaudException>(() => Plaud.ListRecordings("plaude", runner, backend: "wifi"));
        Assert.Contains("unknown plaude backend", exc.Message);
    }

    [Fact]
    public void ListRecordings_NonZeroExitThrowsMappedError()
    {
        var runner = (Plaud.PlaudRunner)(_ => (Plaud.ExitDeviceUnreachable, "gone", ""));
        Assert.Throws<PlaudException>(() => Plaud.ListRecordings("plaude", runner));
    }

    [Fact]
    public void ListRecordings_EmptyList()
    {
        var runner = (Plaud.PlaudRunner)(_ => (Plaud.ExitOk, "[]", ""));
        Assert.Empty(Plaud.ListRecordings("plaude", runner));
    }

    [Fact]
    public void IsDownloaded_ChecksBothExtensions()
    {
        using var dir = new TempDir();
        Assert.False(Plaud.IsDownloaded(dir.Path, "rec-1"));
        dir.CreateFile("rec-1.asr");
        Assert.True(Plaud.IsDownloaded(dir.Path, "rec-1"));
        dir.CreateFile("rec-2.wav");
        Assert.True(Plaud.IsDownloaded(dir.Path, "rec-2"));
        Assert.False(Plaud.IsDownloaded(dir.Path, "rec-3"));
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
        Assert.Equal(new[] { "ble", "usb" }, Plaud.Backends);
    }
}
