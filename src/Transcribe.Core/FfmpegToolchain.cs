using System.Globalization;
using System.Text.Json;

namespace Transcribe.Core;

/// <summary>
/// Self-provisions <c>ffmpeg</c> into <c>&lt;base&gt;/tools/ffmpeg/</c> from a
/// pinned BtbN build (an immutable, dated GitHub release tag - the rolling
/// "latest" tag is deliberately not used) - used to convert locally imported
/// audio files to FLAC for whisper. The download is injectable, so the flow
/// is unit-testable offline.
/// </summary>
public sealed class FfmpegToolchain
{
    /// <summary>Pinned BtbN autobuild (an immutable, dated GitHub release tag).</summary>
    public const string Release = "autobuild-2026-11-25-12-41";

    /// <summary>The pinned win64 asset of that release (shared build: ffmpeg.exe plus its DLLs in <c>bin/</c>).</summary>
    public const string Asset = "ffmpeg-N-129288-gc81e35cf2b-win64-gpl-shared.zip";

    /// <summary>SHA-256 of the pinned asset (the GitHub release asset digest).</summary>
    public const string ExpectedSha256 = "cfbd8d1c44942ff93e213ff16f61118c1a982aa0e6a2b3187dec0cf31fdf5462";

    private static readonly Uri AssetUrl =
        new($"https://github.com/BtbN/FFmpeg-Builds/releases/download/{Release}/{Asset}");

    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly Action<string> _milestone;

    /// <summary>Base directory for the install (e.g. <c>%APPDATA%\transcribe</c>).</summary>
    public string BaseDir { get; }

    /// <summary>Scratch area for the download (default: <c>%TEMP%\transcribe\ffmpeg</c>).</summary>
    public string BuildArea { get; }

    /// <summary>Directory ffmpeg installs into (<c>&lt;base&gt;/tools/ffmpeg</c>).</summary>
    public string ToolDir => Path.Combine(BaseDir, "tools", Tools.Ffmpeg.Name);

    public FfmpegToolchain(
        string baseDir,
        string? buildArea = null,
        Provisioner.DownloadFile? downloadFile = null,
        Action<string>? milestone = null)
    {
        BaseDir = baseDir;
        BuildArea = Path.Combine(buildArea ?? Provisioner.DefaultBuildArea(), "ffmpeg");
        _downloadFile = downloadFile ?? Provisioner.DefaultDownloadFile;
        _milestone = milestone ?? (_ => { });
    }

    /// <summary>The installed ffmpeg binary, or <see langword="null"/> when not installed.</summary>
    public static string? FindInstalled(string baseDir) =>
        Provisioner.FindBinary(Path.Combine(baseDir, "tools", Tools.Ffmpeg.Name), Tools.Ffmpeg.BinaryNames);

    /// <summary>Checks whether ffmpeg is already installed in the base directory.</summary>
    public ToolStatus Check()
    {
        var manifestPath = Path.Combine(ToolDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return new ToolStatus(Tools.Ffmpeg, false, Detail: "not installed");
        }

        string? version;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            version = document.RootElement.TryGetProperty("version", out var v) ? v.GetString() : "?";
        }
        catch (Exception)
        {
            return new ToolStatus(Tools.Ffmpeg, false, Detail: "manifest unreadable");
        }

        var binary = FindInstalled(BaseDir);
        if (binary is null)
        {
            return new ToolStatus(Tools.Ffmpeg, false, Detail: "binary missing");
        }

        var relative = Path.GetRelativePath(BaseDir, binary).Replace('\\', '/');
        return new ToolStatus(Tools.Ffmpeg, true, Path: relative, Version: version);
    }

    /// <summary>
    /// Makes sure ffmpeg is installed: download (when missing) and extract.
    /// Never fails the flow: errors are reported through the milestone stream
    /// and a non-OK <see cref="ToolStatus"/>.
    /// </summary>
    public async Task<ToolStatus> EnsureAsync()
    {
        var status = Check();
        if (status.Ok)
        {
            return status;
        }

        try
        {
            // The download is long-running; keep it off the caller's thread.
            await Task.Run(async () =>
            {
                _milestone($"downloading ffmpeg ({Asset}, ~90 MB) ...");
                var archive = Path.Combine(BuildArea, Asset);
                Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
                Provisioner.TryDelete(archive); // a leftover of an interrupted download
                string sha256;
                try
                {
                    sha256 = await _downloadFile(AssetUrl, archive, null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exc)
                {
                    throw new ProvisionException($"could not download ffmpeg: {exc.Message}");
                }

                Provisioner.VerifySha256(archive, sha256, ExpectedSha256, Asset);
                Provisioner.DeleteDirectoryTree(ToolDir); // a partial extract from a failed attempt
                Directory.CreateDirectory(ToolDir);
                _milestone("extracting ffmpeg ...");
                Provisioner.ExtractArchive(archive, ToolDir);
                if (FindInstalled(BaseDir) is null)
                {
                    throw new ProvisionException("ffmpeg.exe not found in the archive");
                }

                WriteManifest(sha256);
                Provisioner.TryDelete(archive);
            }).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            _milestone($"ERROR ffmpeg: {exc.Message}");
            return new ToolStatus(Tools.Ffmpeg, false, Detail: exc.Message);
        }

        return Check();
    }

    private void WriteManifest(string sha256)
    {
        var manifest = new Dictionary<string, object?>
        {
            ["tool"] = Tools.Ffmpeg.Name,
            ["version"] = Release,
            ["source"] = $"release:{Asset}",
            ["sha256"] = sha256,
            ["installed_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        File.WriteAllText(
            Path.Combine(ToolDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, Provisioner.IndentedJsonOptions) + "\n");
        _milestone("ffmpeg installed.");
    }
}
