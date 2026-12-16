using System.Diagnostics;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class ProcessRunnerTests
{
    [Fact]
    public void Run_TimesOutAHungProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var sw = Stopwatch.StartNew();
        var (rc, stdout, stderr) = ProcessRunner.Run(
            ["powershell", "-NoProfile", "-Command", "Start-Sleep -Seconds 30"], 1000, cancellationToken: TestContext.Current.CancellationToken);
        sw.Stop();

        Assert.Equal(1, rc);
        Assert.Contains("timed out", stderr);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }

    [Fact]
    public void Run_DeliversAndCapturesStdoutWithoutANewline()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var chunks = new List<string>();
        var (rc, stdout, stderr) = ProcessRunner.Run(
            ["powershell", "-NoProfile", "-Command", "[Console]::Out.Write('hello'); Start-Sleep -Milliseconds 100; [Console]::Out.Write(' world')"],
            5000,
            toolName: "test process",
            onStdoutChunk: chunks.Add,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, rc);
        Assert.Equal("hello world", stdout);
        Assert.Equal("hello world", string.Concat(chunks));
        Assert.Equal("", stderr);
    }

    [Fact]
    public void Run_ChunkHandlerFailureKillsTheProcessAndReturnsTheError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (rc, stdout, stderr) = ProcessRunner.Run(
            ["powershell", "-NoProfile", "-Command", "[Console]::Out.Write('partial'); Start-Sleep -Seconds 30"],
            5000,
            toolName: "test process",
            onStdoutChunk: _ => throw new InvalidOperationException("disk full"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, rc);
        Assert.Equal("partial", stdout);
        Assert.Contains("test process output handler failed: disk full", stderr);
    }

    [Fact]
    public void Run_LineHandlerFailureKillsTheProcessAndReturnsTheError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (rc, _, stderr) = ProcessRunner.Run(
            ["powershell", "-NoProfile", "-Command", "[Console]::Out.WriteLine('partial'); Start-Sleep -Seconds 30"],
            5000,
            toolName: "test process",
            onStdoutLine: _ => throw new InvalidOperationException("disk full"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, rc);
        Assert.Contains("test process output handler failed: disk full", stderr);
    }

    [Fact]
    public void Run_AnnouncesTheProcessToTheThermalThrottle()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var started = new List<Process>();
        var exited = 0;
        ProcessControl.Started = started.Add;
        ProcessControl.Exited = () => exited++;
        try
        {
            var (rc, _, _) = ProcessRunner.Run(
                ["powershell", "-NoProfile", "-Command", "[Console]::Out.Write('x')"],
                5000, cancellationToken: CancellationToken.None);

            Assert.Equal(0, rc);
        }
        finally
        {
            ProcessControl.Started = null;
            ProcessControl.Exited = null;
        }

        // the process was announced while it ran and its end was announced once
        var process = Assert.Single(started);
        Assert.Equal(1, exited);
    }

    [Fact]
    public void DefaultRunner_TimesOutAHungProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var sw = Stopwatch.StartNew();
        var (rc, _) = SystemDetector.DefaultRunner(
            ["powershell", "-NoProfile", "-Command", "Start-Sleep -Seconds 30"], null, 1000);
        sw.Stop();

        Assert.Equal(1, rc);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }
}