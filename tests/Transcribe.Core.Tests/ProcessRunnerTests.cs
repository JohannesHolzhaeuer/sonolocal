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