namespace Transcribe.Core;

/// <summary>
/// Converts one audio file to FLAC with the provisioned <c>ffmpeg</c>, for the
/// locally imported recordings (whisper then gets a uniform, lossless format;
/// whisper's built-in decoder also understands the other formats, so device
/// WAV and cloud files are passed through unconverted). The command is pure
/// data (see <see cref="BuildConvertCommand"/>); the process I/O goes through
/// the injectable runner seam. The call blocks for the duration of the
/// conversion; callers offload it with <c>Task.Run</c>.
/// </summary>
public static class Ffmpeg
{
    /// <summary>How long one conversion may take (a safety net; conversions are fast).</summary>
    public const int DefaultTimeoutMs = 30 * 60 * 1000;

    /// <summary>The ffmpeg command line for one source &rarr; FLAC conversion.</summary>
    public static string[] BuildConvertCommand(string ffmpeg, string source, string dest) =>
    [
        ffmpeg,
        "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
        "-i", source,
        "-vn", // audio only (a video file yields its audio track)
        "-c:a", "flac",
        dest,
    ];

    /// <summary>Converts <paramref name="source"/> to <paramref name="dest"/> (a <c>.flac</c> file).</summary>
    public static string Convert(
        string ffmpeg,
        string source,
        string dest,
        SystemDetector.Runner runner,
        Action<string> milestone,
        int timeoutMs = DefaultTimeoutMs)
    {
        milestone($"converting {Path.GetFileName(source)} to FLAC ...");
        var (rc, output) = runner(BuildConvertCommand(ffmpeg, source, dest), null, timeoutMs);
        if (rc != 0)
        {
            throw new ProcessingException($"ffmpeg failed (exit code {rc}): {Transcriber.Tail(output)}");
        }

        if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
        {
            throw new ProcessingException("ffmpeg finished, but produced no audio file");
        }

        return dest;
    }
}
