using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class FfmpegToolchainTests
{
    /// <summary>The BtbN shared build puts ffmpeg.exe plus its DLLs in <c>bin/</c>.</summary>
    private static void WriteFfmpegZip(string dest) => Zip.CreateFlat(dest,
        ("bin/ffmpeg.exe", "ffmpeg"),
        ("bin/ffprobe.exe", "ffprobe"),
        ("bin/avcodec-61.dll", "dll"),
        ("lib/pkgconfig/ffmpeg.pc", "pc"));

    private static Provisioner.DownloadFile ArchiveDownload() => (uri, dest, _, _) =>
    {
        if (uri.ToString().Contains("github.com/BtbN/FFmpeg-Builds", StringComparison.Ordinal) is false)
        {
            throw new HttpRequestException($"unexpected download {uri}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        WriteFfmpegZip(dest);
        return Task.FromResult(FfmpegToolchain.ExpectedSha256);
    };

    private static (FfmpegToolchain Chain, List<string> Milestones) Create(
        TempDir baseDir, TempDir area,
        Provisioner.DownloadFile? download = null)
    {
        var milestones = new List<string>();
        var chain = new FfmpegToolchain(baseDir.Path, area.Path, download ?? ArchiveDownload(), milestones.Add);
        return (chain, milestones);
    }

    private static void InstallFake(TempDir baseDir)
    {
        var toolDir = Path.Combine(baseDir.Path, "tools", "ffmpeg", "bin");
        Directory.CreateDirectory(toolDir);
        File.WriteAllText(Path.Combine(toolDir, "ffmpeg.exe"), "ffmpeg");
        File.WriteAllText(Path.Combine(baseDir.Path, "tools", "ffmpeg", "manifest.json"),
            """{"tool": "ffmpeg", "version": "autobuild-2026-11-25-12-41"}""");
    }

    // -- check / find -------------------------------------------------------------

    [Fact]
    public void Check_NotInstalled()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("not installed", status.Detail);
    }

    [Fact]
    public void Check_Installed()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        var status = Create(baseDir, area).Chain.Check();
        Assert.True(status.Ok);
        Assert.Equal("tools/ffmpeg/bin/ffmpeg.exe", status.Path);
        Assert.Equal("autobuild-2026-11-25-12-41", status.Version);
    }

    [Fact]
    public void Check_UnreadableManifest()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        Directory.CreateDirectory(Path.Combine(baseDir.Path, "tools", "ffmpeg"));
        File.WriteAllText(Path.Combine(baseDir.Path, "tools", "ffmpeg", "manifest.json"), "{broken");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("manifest unreadable", status.Detail);
    }

    [Fact]
    public void Check_BinaryMissing()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        Directory.CreateDirectory(Path.Combine(baseDir.Path, "tools", "ffmpeg"));
        File.WriteAllText(Path.Combine(baseDir.Path, "tools", "ffmpeg", "manifest.json"), """{"version": "x"}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("binary missing", status.Detail);
    }

    [Fact]
    public void Check_MissingVersionShowsQuestionMark()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            Path.Combine(baseDir.Path, "tools", "ffmpeg", "manifest.json"),
            """{"tool": "ffmpeg"}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.True(status.Ok);
        Assert.Equal("?", status.Version);
    }

    [Fact]
    public void FindInstalled_FoundOrNull()
    {
        using var baseDir = new TempDir();
        Assert.Null(FfmpegToolchain.FindInstalled(baseDir.Path));
        InstallFake(baseDir);
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "ffmpeg", "bin", "ffmpeg.exe"), FfmpegToolchain.FindInstalled(baseDir.Path));
    }

    [Fact]
    public void Constructor_DefaultsPointAtTheBuildArea()
    {
        using var baseDir = new TempDir();
        var chain = new FfmpegToolchain(baseDir.Path);
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "ffmpeg"), chain.ToolDir);
        Assert.EndsWith(Path.Combine("transcribe", "ffmpeg"), chain.BuildArea);
    }

    // -- ensure ---------------------------------------------------------------------

    [Fact]
    public async Task EnsureAsync_HappyPath_DownloadsAndExtracts()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, milestones) = Create(baseDir, area);
        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "ffmpeg", "bin", "ffmpeg.exe"), FfmpegToolchain.FindInstalled(baseDir.Path));
        var manifest = File.ReadAllText(Path.Combine(chain.ToolDir, "manifest.json"));
        Assert.Contains(FfmpegToolchain.ExpectedSha256, manifest);
        Assert.Contains(FfmpegToolchain.Release, manifest);
        Assert.Contains("release:" + FfmpegToolchain.Asset, manifest);
        var log = string.Join('\n', milestones);
        Assert.Contains("downloading ffmpeg", log);
        Assert.Contains("extracting ffmpeg", log);
        Assert.Contains("ffmpeg installed.", log);
        // the download archive is cleaned up
        Assert.False(File.Exists(Path.Combine(area.Path, "ffmpeg", FfmpegToolchain.Asset)));
    }

    [Fact]
    public async Task EnsureAsync_IdempotentWhenInstalled()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        var (chain, _) = Create(
            baseDir, area,
            download: (_, _, _, _) => throw new HttpRequestException("must not download"));
        var status = await chain.EnsureAsync();
        Assert.True(status.Ok);
    }

    [Fact]
    public async Task EnsureAsync_DownloadFailure()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, milestones) = Create(
            baseDir, area,
            download: (_, _, _, _) => throw new HttpRequestException("offline"));
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("could not download ffmpeg: offline", status.Detail);
        Assert.Contains("ERROR ffmpeg:", string.Join('\n', milestones));
    }

    [Fact]
    public async Task EnsureAsync_ArchiveWithoutFfmpeg()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                Zip.CreateFlat(dest, ("bin/ffprobe.exe", "ffprobe"));
                return Task.FromResult(FfmpegToolchain.ExpectedSha256);
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("ffmpeg.exe not found in the archive", status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_ChecksumMismatchFails()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, milestones) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                WriteFfmpegZip(dest);
                return Task.FromResult("deadbeef");
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("checksum mismatch for", status.Detail);
        Assert.Contains("ERROR ffmpeg:", string.Join('\n', milestones));
    }
}
