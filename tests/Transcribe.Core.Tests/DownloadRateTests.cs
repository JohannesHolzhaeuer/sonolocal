using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class DownloadRateTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    private static readonly ModelInfo Model = new("whisper", "base", "org/repo", "ggml-base.bin", 1f, 1f, 1f, 1f);

    [Fact]
    public void BytesPerSecond_IsTheAverageSinceTheOldestSnapshotInTheWindow()
    {
        var rate = new DownloadRate();
        Assert.Null(rate.BytesPerSecond); // nothing before two snapshots
        Assert.Null(rate.Remaining);
        Assert.Equal("0 B", rate.Describe());

        rate.Update(0, 1000, Start);
        Assert.Null(rate.BytesPerSecond); // one snapshot: no time between
        Assert.Equal("0 B / 1000 B (0 %)", rate.Describe());
        Assert.Null(rate.Remaining); // without a speed

        rate.Update(100, 1000, Start + TimeSpan.FromSeconds(2));
        Assert.Equal(50, rate.BytesPerSecond);
        Assert.Equal(100, rate.Bytes);
        Assert.Equal(1000, rate.Total);
        Assert.Equal(TimeSpan.FromSeconds(18), rate.Remaining);
        Assert.Equal("100 B / 1000 B (10 %) · 50 B/s · 18 s left", rate.Describe());
    }

    [Fact]
    public void Update_KeepsTheSnapshotsOfTheLastTenSeconds()
    {
        var rate = new DownloadRate();
        rate.Update(0, 10_000, Start);
        rate.Update(1000, 10_000, Start + TimeSpan.FromSeconds(5));
        rate.Update(3000, 10_000, Start + TimeSpan.FromSeconds(15)); // the first snapshot left the window
        Assert.Equal(200, rate.BytesPerSecond);

        rate.Update(4000, 10_000, Start + TimeSpan.FromSeconds(16)); // only the two newest are inside
        Assert.Equal(1000, rate.BytesPerSecond);
    }

    [Fact]
    public void Update_KeepsTheTwoNewestSnapshotsHoweverFarApartTheyLie()
    {
        var rate = new DownloadRate();
        rate.Update(0, 10_000, Start);
        rate.Update(1000, 10_000, Start + TimeSpan.FromSeconds(30));
        Assert.Equal(1000.0 / 30, rate.BytesPerSecond);
    }

    [Fact]
    public void Update_BeginsAFreshEstimateWhenTheBytesGoDown()
    {
        var rate = new DownloadRate();
        rate.Update(500, 1000, Start);
        rate.Update(800, 1000, Start + TimeSpan.FromSeconds(1));
        Assert.Equal(300, rate.BytesPerSecond);

        rate.Update(0, 1000, Start + TimeSpan.FromSeconds(2)); // the next file (or a retry) starts
        Assert.Null(rate.BytesPerSecond);
        Assert.Equal(0, rate.Bytes);

        rate.Update(100, 1000, Start + TimeSpan.FromSeconds(3));
        Assert.Equal(100, rate.BytesPerSecond);
    }

    [Fact]
    public void BytesPerSecond_IsUnknownWithoutTimeBetweenTheSnapshots()
    {
        var rate = new DownloadRate();
        rate.Update(0, 1000, Start);
        rate.Update(100, 1000, Start);
        Assert.Null(rate.BytesPerSecond);
        Assert.Null(rate.Remaining);
        Assert.Equal("100 B / 1000 B (10 %)", rate.Describe());
    }

    [Fact]
    public void Remaining_NeedsATotalAndASpeed()
    {
        var rate = new DownloadRate();
        rate.Update(100, null, Start);
        rate.Update(200, null, Start + TimeSpan.FromSeconds(1)); // no total: no time left
        Assert.Equal(100, rate.BytesPerSecond);
        Assert.Null(rate.Remaining);
        Assert.Equal("200 B · 100 B/s", rate.Describe());

        rate.Update(200, 1000, Start + TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(16), rate.Remaining); // 800 bytes at the average since the start (50 bytes per second)

        rate.Update(1100, 1000, Start + TimeSpan.FromSeconds(3)); // beyond the total: nothing is left
        Assert.Equal(TimeSpan.Zero, rate.Remaining);
        Assert.Equal("1.1 KB / 1000 B (100 %) · 333 B/s · 0 s left", rate.Describe());
    }

    [Fact]
    public void Remaining_IsUnknownWhileTheDownloadIsStalled()
    {
        var rate = new DownloadRate();
        rate.Update(200, 1000, Start);
        rate.Update(200, 1000, Start + TimeSpan.FromSeconds(1));
        Assert.Equal(0, rate.BytesPerSecond);
        Assert.Null(rate.Remaining);
        Assert.Equal("200 B / 1000 B (20 %) · 0 B/s", rate.Describe());
    }

    [Fact]
    public void Describe_ShowsTheBytesAloneWhenTheTotalIsZero()
    {
        var rate = new DownloadRate();
        rate.Update(500, 0, Start);
        Assert.Equal("500 B", rate.Describe()); // no percentage of zero
    }

    [Fact]
    public void Describe_FormatsLargeSpeedsAndDurations()
    {
        var rate = new DownloadRate();
        var gigabyte = 1024L * 1024 * 1024;
        rate.Update(100L * 1024 * 1024, 9 * gigabyte, Start);
        rate.Update(200L * 1024 * 1024, 9 * gigabyte, Start + TimeSpan.FromSeconds(2));
        Assert.Equal("200.0 MB / 9.0 GB (2 %) · 50.0 MB/s · 3 min 00 s left", rate.Describe());
    }

    [Fact]
    public void Update_TakesTheTimeOfTheProgressOrNow()
    {
        var rate = new DownloadRate();
        var old = new DateTimeOffset(2020, 1, 1, 10, 0, 0, TimeSpan.Zero);
        rate.Update(new ModelDownloadProgress(Model, 100, 1000, old));
        rate.Update(new ModelDownloadProgress(Model, 200, 1000, old + TimeSpan.FromSeconds(1)));
        Assert.Equal(100, rate.BytesPerSecond);

        rate.Update(new ModelDownloadProgress(Model, 300, 1000, null)); // dated now: long after the others
        Assert.True(rate.BytesPerSecond > 0);
        Assert.Equal(300, rate.Bytes);
    }

    [Fact]
    public void Clear_ForgetsTheSnapshots()
    {
        var rate = new DownloadRate();
        rate.Update(500, 1000, Start);
        rate.Update(600, 1000, Start + TimeSpan.FromSeconds(1));
        rate.Clear();
        Assert.Equal(0, rate.Bytes);
        Assert.Null(rate.Total);
        Assert.Null(rate.BytesPerSecond);
        Assert.Equal("0 B", rate.Describe());
    }
}
