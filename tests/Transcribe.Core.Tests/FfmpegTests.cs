using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class FfmpegTests
{
    [Fact]
    public void BuildConvertCommand_MatchesTheContract()
    {
        Assert.Equal(
            new[]
            {
                "ffmpeg", "-hide_banner", "-loglevel", "info", "-nostdin", "-y",
                "-i", "in.mp3",
                "-vn", "-c:a", "flac",
                "out.flac",
            },
            Ffmpeg.BuildConvertCommand("ffmpeg", "in.mp3", "out.flac"));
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
        }, milestones.Add);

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
            streaming: (cmd, _, onStdoutLine, onStderrLine) =>
            {
                command = cmd;
                onStdoutLine("");
                onStderrLine("Stream mapping:");
                onStderrLine("size= 11KiB time=00:00:01.00 speed=34.9x");
                File.WriteAllText(cmd[^1], "flac");
                return (0, "", "Stream mapping:\nsize= 11KiB time=00:00:01.00 speed=34.9x");
            });

        Assert.Equal(dest, result);
        Assert.Equal(Ffmpeg.BuildConvertCommand("ffmpeg", source, dest), command);
        Assert.Equal(new[] { "", "Stream mapping:", "size= 11KiB time=00:00:01.00 speed=34.9x" }, logLines);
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
                streaming: (_, _, _, _) => (1, "bad input", "")));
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
                onLogLine: _ => { }));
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
        }, _ => { }, timeoutMs: 1234);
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
            Ffmpeg.Convert("ffmpeg", source, dest, (_, _, _) => (exit, output), _ => { }));
        Assert.Equal(expected, exc.Message);
    }

    [Fact]
    public void Convert_NoOutputFileThrows()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.mp3", "mp3");
        var dest = Path.Combine(dir.Path, "out.flac");
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Convert("ffmpeg", source, dest, (_, _, _) => (0, ""), _ => { }));
        Assert.Contains("produced no audio file", exc.Message);
    }

    [Fact]
    public void Convert_EmptyOutputFileThrows()
    {
        using var dir = new TempDir();
        var source = dir.CreateFile("in.mp3", "mp3");
        var dest = dir.CreateFile("out.flac");
        var exc = Assert.Throws<ProcessingException>(() =>
            Ffmpeg.Convert("ffmpeg", source, dest, (_, _, _) => (0, ""), _ => { }));
        Assert.Contains("produced no audio file", exc.Message);
    }
}
