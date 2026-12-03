using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class FfmpegTests
{
    private static readonly string[] ExpectedConvertCommand =
    [
        "ffmpeg", "-hide_banner", "-loglevel", "info", "-nostdin", "-y",
        "-i", "in.mp3", "-vn", "-c:a", "flac", "out.flac",
    ];
    private static readonly string[] ExpectedEnhanceCommand =
    [
        "ffmpeg", "-hide_banner", "-loglevel", "info", "-nostdin", "-y",
        "-i", "in.wav", "-vn",
        "-af", "highpass=f=80,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=16000,aformat=sample_fmts=s16",
        "-c:a", "flac", "out.flac",
    ];
    private static readonly string[] ExpectedClipCommand =
    [
        "ffmpeg", "-hide_banner", "-loglevel", "info", "-nostdin", "-y",
        "-ss", "2.500", "-t", "4.750", "-i", "in.flac", "-vn",
        "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "clip.wav",
    ];
    private static readonly string[] ExpectedConvertLog = ["", "Stream mapping:", "size= 11KiB time=00:00:01.00 speed=34.9x"];
    private static readonly string[] ExpectedEnhanceLog = ["size= 11KiB time=00:00:01.00 speed=34.9x"];

    [Fact]
    public void BuildConvertCommand_MatchesTheContract()
    {
        Assert.Equal(ExpectedConvertCommand, Ffmpeg.BuildConvertCommand("ffmpeg", "in.mp3", "out.flac"));
    }

    [Fact]
    public void BuildClipCommand_SeeksAndUsesPcmWav()
    {
        var command = Ffmpeg.BuildClipCommand("ffmpeg", "in.flac", "clip.wav", 2.5, 7.25);
        Assert.Equal(ExpectedClipCommand, command);
    }

    [Fact]
    public void ExtractClip_RunsAndReturnsTheValidAudioFile()
    {
        using var dir = new TempDir();
        var output = Path.Combine(dir.Path, "nested", "clip.wav");
        var milestones = new List<string>();
        var result = Ffmpeg.ExtractClip("ffmpeg", "in.flac", output, 1, 3, (command, _, _) =>
        {
            Assert.Equal(Ffmpeg.BuildClipCommand("ffmpeg", "in.flac", output, 1, 3), command);
            File.WriteAllText(command[^1], "wav");
            return (0, "");
        }, milestones.Add);

        Assert.Equal(output, result);
        Assert.Contains("extracting the sentence audio", milestones[0]);
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    public void ExtractClip_RejectsInvalidRanges(double start, double end)
    {
        Assert.Throws<ProcessingException>(() =>
            Ffmpeg.ExtractClip("ffmpeg", "in.flac", "clip.wav", start, end, (_, _, _) => (0, ""), _ => { }));
    }

    [Fact]
    public void ExtractClip_FailsWhenFfmpegFails()
    {
        using var dir = new TempDir();
        var output = Path.Combine(dir.Path, "clip.wav");
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.ExtractClip("ffmpeg", "in.flac", output, 0, 1, (_, _, _) => (9, "bad audio"), _ => { }));
        Assert.Contains("bad audio", exc.Message);
    }

    [Fact]
    public void ExtractClip_RequiresANonEmptyOutputFile()
    {
        using var dir = new TempDir();
        var output = Path.Combine(dir.Path, "clip.wav");
        Assert.Throws<ProcessingException>(() =>
            Ffmpeg.ExtractClip("ffmpeg", "in.flac", output, 0, 1, (_, _, _) => (0, ""), _ => { }));
    }

    [Fact]
    public void Convert_RunsFfmpegAndReturnsTheOutput()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.mp3", "mp3");
        var dest = Path.Combine(dir.Path, "out.flac");
        var commands = new List<string[]>();
        var milestones = new List<string>();
        var result = Ffmpeg.Convert("ffmpeg", source, dest, (c, e, t) =>
        {
            commands.Add(c);
            File.WriteAllText(c[^1], "flac");
            return (0, "");
        }, milestones.Add, cancellationToken: CancellationToken.None);

        Assert.Equal(dest, result);
        Assert.Equal(Ffmpeg.BuildConvertCommand("ffmpeg", source, dest), commands[0]);
        Assert.Contains("converting in.mp3 to FLAC ...", milestones);
    }

    [Fact]
    public void Convert_WithLogLineStreamsTheLines()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.mp3", "mp3");
        var dest = Path.Combine(dir.Path, "out.flac");
        var logLines = new List<string>();
        string[]? command = null;

        var result = Ffmpeg.Convert(
            "ffmpeg", source, dest, (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { },
            onLogLine: logLines.Add,
            streaming: (cmd, _, onStdoutLine, onStderrLine, _) =>
            {
                command = cmd;
                onStdoutLine!("");
                onStderrLine!("Stream mapping:");
                onStderrLine!("size= 11KiB time=00:00:01.00 speed=34.9x");
                File.WriteAllText(cmd[^1], "flac");
                return (0, "", "Stream mapping:\nsize= 11KiB time=00:00:01.00 speed=34.9x");
            }, cancellationToken: CancellationToken.None);

        Assert.Equal(dest, result);
        Assert.Equal(Ffmpeg.BuildConvertCommand("ffmpeg", source, dest), command);
        Assert.Equal(ExpectedConvertLog, logLines);
    }

    [Fact]
    public void Convert_WithLogLineSurfacesFailures()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.mp3", "mp3");
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Convert(
                "ffmpeg", source, dir.CreateFile("out.flac"),
                (_, _, _) => (0, ""), _ => { },
                onLogLine: _ => { },
                streaming: (_, _, _, _, _) => (1, "bad input", ""), cancellationToken: CancellationToken.None));
        Assert.Contains("ffmpeg failed (exit code 1)", exc.Message);
        Assert.Contains("bad input", exc.Message);
    }

    [Fact]
    public void Convert_WithLogLineUsesTheDefaultStreamingSeam()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Convert(
                "definitely-not-a-real-binary", dir.CreateFile("in.mp3"), dir.CreateFile("out.flac"),
                (_, _, _) => (0, ""), _ => { },
                onLogLine: _ => { }, cancellationToken: CancellationToken.None));
        Assert.Contains("ffmpeg failed (exit code 1)", exc.Message);
    }

    [Fact]
    public void Convert_PassesTheTimeout()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.mp3", "mp3");
        var dest = dir.CreateFile("out.flac", "flac");
        int? timeout = null;
        Ffmpeg.Convert("ffmpeg", source, dest, (c, e, t) =>
        {
            timeout = t;
            return (0, "");
        }, _ => { }, timeoutMs: 1234, cancellationToken: CancellationToken.None);
        Assert.Equal(1234, timeout);
    }

    [Theory]
    [InlineData(1, "bad input", "ffmpeg failed (exit code 1): bad input")]
    [InlineData(2, "x", "ffmpeg failed (exit code 2): x")]
    public void Convert_FailureThrowsWithTheTail(int exit, string output, string expected)
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.mp3", "mp3");
        var dest = Path.Combine(dir.Path, "out.flac");
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Convert("ffmpeg", source, dest, (_, _, _) => (exit, output), _ => { }, cancellationToken: CancellationToken.None));
        Assert.Equal(expected, exc.Message);
    }

    [Fact]
    public void Convert_NoOutputFileThrows()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.mp3", "mp3");
        var dest = Path.Combine(dir.Path, "out.flac");
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Convert("ffmpeg", source, dest, (_, _, _) => (0, ""), _ => { }, cancellationToken: CancellationToken.None));
        Assert.Contains("produced no audio file", exc.Message);
    }

    [Fact]
    public void Convert_EmptyOutputFileThrows()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.mp3", "mp3");
        var dest = dir.CreateFile("out.flac");
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Convert("ffmpeg", source, dest, (_, _, _) => (0, ""), _ => { }, cancellationToken: CancellationToken.None));
        Assert.Contains("produced no audio file", exc.Message);
    }

    // -- enhance -------------------------------------------------------------------

    [Fact]
    public void BuildEnhanceCommand_DefaultSettingsAreHighPassPlusLoudnorm()
    {
        Assert.Equal(ExpectedEnhanceCommand,
            Ffmpeg.BuildEnhanceCommand("ffmpeg", "in.wav", "out.flac", new AudioEnhanceSettings()));
    }

    [Fact]
    public void BuildEnhanceCommand_DenoiseGoesBetweenHighPassAndLoudnorm()
    {
        var command = Ffmpeg.BuildEnhanceCommand(
            "ffmpeg", "in.wav", "out.flac", new AudioEnhanceSettings(Denoise: true));
        Assert.Equal("highpass=f=80,afftdn=nf=-25,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=16000,aformat=sample_fmts=s16",
            command[Array.IndexOf(command, "-af") + 1]);
    }

    [Fact]
    public void BuildEnhanceCommand_UsesTheConfiguredHighPassFrequency()
    {
        var command = Ffmpeg.BuildEnhanceCommand(
            "ffmpeg", "in.wav", "out.flac", new AudioEnhanceSettings(HighPassHz: 120));
        Assert.Equal("highpass=f=120,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=16000,aformat=sample_fmts=s16",
            command[Array.IndexOf(command, "-af") + 1]);
    }

    [Theory]
    [InlineData(false, true, "loudnorm=I=-16:TP=-1.5:LRA=11")]
    [InlineData(true, false, "highpass=f=80")]
    public void BuildEnhanceCommand_SingleFilterWhenTheOtherIsOff(bool highPass, bool loudnorm, string filter)
    {
        var command = Ffmpeg.BuildEnhanceCommand(
            "ffmpeg", "in.wav", "out.flac",
            new AudioEnhanceSettings(HighPass: highPass, Loudnorm: loudnorm));
        // the resample to whisper's format is always part of the chain
        Assert.Equal(filter + ",aresample=16000,aformat=sample_fmts=s16",
            command[Array.IndexOf(command, "-af") + 1]);
    }

    [Fact]
    public void BuildEnhanceCommand_AllFiltersOffStillResamplesForWhisper()
    {
        var command = Ffmpeg.BuildEnhanceCommand(
            "ffmpeg", "in.wav", "out.flac",
            new AudioEnhanceSettings(HighPass: false, Loudnorm: false));
        Assert.Equal("aresample=16000,aformat=sample_fmts=s16",
            command[Array.IndexOf(command, "-af") + 1]);
        Assert.Equal("out.flac", command[^1]);
    }

    [Fact]
    public void BuildEnhanceCommand_AZeroHighPassFrequencyIsTreatedAsOff()
    {
        var command = Ffmpeg.BuildEnhanceCommand(
            "ffmpeg", "in.wav", "out.flac",
            new AudioEnhanceSettings(HighPassHz: 0));
        Assert.Equal("loudnorm=I=-16:TP=-1.5:LRA=11,aresample=16000,aformat=sample_fmts=s16",
            command[Array.IndexOf(command, "-af") + 1]);
    }

    [Fact]
    public void Enhance_RunsFfmpegAndReturnsTheOutput()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.wav", "wav");
        var dest = Path.Combine(dir.Path, "out.flac");
        var commands = new List<string[]>();
        var milestones = new List<string>();
        var settings = new AudioEnhanceSettings(Denoise: true);
        var result = Ffmpeg.Enhance("ffmpeg", source, dest, (c, e, t) =>
        {
            commands.Add(c);
            File.WriteAllText(c[^1], "flac");
            return (0, "");
        }, milestones.Add, settings, cancellationToken: CancellationToken.None);

        Assert.Equal(dest, result);
        Assert.Equal(Ffmpeg.BuildEnhanceCommand("ffmpeg", source, dest, settings), commands[0]);
        Assert.Contains("improving in.wav (high-pass + loudness normalization) ...", milestones);
    }

    [Fact]
    public void Enhance_WithLogLineStreamsTheLines()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.wav", "wav");
        var dest = Path.Combine(dir.Path, "out.flac");
        var logLines = new List<string>();
        string[]? command = null;

        var result = Ffmpeg.Enhance(
            "ffmpeg", source, dest, (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, new AudioEnhanceSettings(),
            onLogLine: logLines.Add,
            streaming: (cmd, _, onStdoutLine, onStderrLine, _) =>
            {
                command = cmd;
                onStderrLine!("size= 11KiB time=00:00:01.00 speed=34.9x");
                File.WriteAllText(cmd[^1], "flac");
                return (0, "", "size= 11KiB time=00:00:01.00 speed=34.9x");
            }, cancellationToken: CancellationToken.None);

        Assert.Equal(dest, result);
        Assert.Equal(Ffmpeg.BuildEnhanceCommand("ffmpeg", source, dest, new AudioEnhanceSettings()), command);
        Assert.Equal(ExpectedEnhanceLog, logLines);
    }

    [Fact]
    public void Enhance_WithLogLineUsesTheDefaultStreamingSeam()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Enhance(
                "definitely-not-a-real-binary", dir.CreateFile("in.wav"), dir.CreateFile("out.flac"),
                (_, _, _) => (0, ""), _ => { }, new AudioEnhanceSettings(),
                onLogLine: _ => { }, cancellationToken: CancellationToken.None));
        Assert.Contains("ffmpeg failed (exit code 1)", exc.Message);
    }

    [Fact]
    public void Enhance_FailureThrowsWithTheTail()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.wav", "wav");
        var dest = Path.Combine(dir.Path, "out.flac");
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Enhance("ffmpeg", source, dest, (_, _, _) => (3, "boom"), _ => { }, new AudioEnhanceSettings(), cancellationToken: CancellationToken.None));
        Assert.Contains("ffmpeg failed (exit code 3)", exc.Message);
        Assert.Contains("boom", exc.Message);
    }

    [Fact]
    public void Enhance_NoOutputFileThrows()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.wav", "wav");
        var dest = Path.Combine(dir.Path, "out.flac");
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Enhance("ffmpeg", source, dest, (_, _, _) => (0, ""), _ => { }, new AudioEnhanceSettings(), cancellationToken: CancellationToken.None));
        Assert.Contains("produced no audio file", exc.Message);
    }

    [Fact]
    public void Enhance_PassesTheTimeout()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.wav", "wav");
        int? timeout = null;
        Ffmpeg.Enhance("ffmpeg", source, Path.Combine(dir.Path, "out.flac"), (c, e, t) =>
        {
            timeout = t;
            File.WriteAllText(c[^1], "flac");
            return (0, "");
        }, _ => { }, new AudioEnhanceSettings(), timeoutMs: 4321, cancellationToken: CancellationToken.None);
        Assert.Equal(4321, timeout);
    }
}
