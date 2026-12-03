using System.Globalization;

namespace Transcribe.Core;

/// <summary>
/// The optional audio enhancement (the preprocessing step before the
/// transcription): the ffmpeg filter chain, applied in this order - a high
/// pass that cuts the rumble below the speech band, an optional spectral
/// denoise, and the loudness normalization (EBU R128) last, because it
/// measures the whole file. <see cref="Ffmpeg.BuildEnhanceCommand"/> builds
/// the command; <see cref="Ffmpeg.Enhance"/> runs it.
/// </summary>
public sealed record AudioEnhanceSettings(
    bool HighPass = true,
    int HighPassHz = 80,
    bool Denoise = false,
    bool Loudnorm = true);

/// <summary>
/// Converts one audio file to FLAC with the provisioned <c>ffmpeg</c>, for the
/// locally imported recordings (whisper then gets a uniform, lossless format;
/// whisper's built-in decoder also understands the other formats, so device
/// WAV and cloud files are passed through unconverted), and enhances a
/// recording's audio (see <see cref="AudioEnhanceSettings"/>). The command is
/// pure data (see <see cref="BuildConvertCommand"/>,
/// <see cref="BuildEnhanceCommand"/>); the process I/O goes through the
/// injectable runner seam. The call blocks for the duration of the
/// conversion; callers offload it with <c>Task.Run</c>.
/// </summary>
public static class Ffmpeg
{
    /// <summary>How long one conversion may take (a safety net; conversions are fast).</summary>
    public const int DefaultTimeoutMs = 30 * 60 * 1000;

    /// <summary>Command line for one sentence clip as mono 16 kHz PCM WAV.</summary>
    public static string[] BuildClipCommand(
        string ffmpeg, string source, string dest, double startSeconds, double endSeconds) =>
    [
        ffmpeg,
        "-hide_banner", "-loglevel", "info", "-nostdin", "-y",
        "-ss", startSeconds.ToString("0.000", CultureInfo.InvariantCulture),
        "-t", (endSeconds - startSeconds).ToString("0.000", CultureInfo.InvariantCulture),
        "-i", source,
        "-vn",
        "-ac", "1",
        "-ar", "16000",
        "-c:a", "pcm_s16le",
        dest,
    ];

    /// <summary>Extracts exactly one spoken sentence into a PCM WAV file for NAudio playback.</summary>
    public static string ExtractClip(
        string ffmpeg,
        string source,
        string dest,
        double startSeconds,
        double endSeconds,
        SystemDetector.Runner runner,
        Action<string> milestone,
        int timeoutMs = DefaultTimeoutMs)
    {
        if (startSeconds < 0 || endSeconds <= startSeconds)
        {
            throw new ProcessingException($"invalid clip range {startSeconds} ... {endSeconds} seconds");
        }

        milestone($"extracting the sentence audio ({startSeconds:0.0} ... {endSeconds:0.0} s) ...");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        Provisioner.TryDelete(dest);
        var (rc, output) = runner(BuildClipCommand(ffmpeg, source, dest, startSeconds, endSeconds), null, timeoutMs);
        if (rc != 0)
        {
            throw new ProcessingException($"ffmpeg clip extraction failed (exit code {rc}): {Transcriber.Tail(output)}");
        }

        if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
        {
            throw new ProcessingException("ffmpeg finished, but produced no audio clip");
        }

        return dest;
    }

    /// <summary>The ffmpeg command line for one source &rarr; FLAC conversion.</summary>
    public static string[] BuildConvertCommand(string ffmpeg, string source, string dest) =>
    [
        ffmpeg,
        "-hide_banner", "-loglevel", "info", "-nostdin", "-y", // info: the stream info and the time= progress lines
        "-i", source,
        "-vn", // audio only (a video file yields its audio track)
        "-c:a", "flac",
        dest,
    ];

    /// <summary>
    /// The ffmpeg command line for one enhancement run: the source audio with
    /// the <paramref name="settings"/> filter chain (in the order high pass,
    /// denoise, loudness) re-encoded to FLAC. With every filter off there is
    /// no <c>-af</c> (a plain re-encode). The chain always ends by resampling
    /// to 16 kHz / 16-bit - whisper's native format, and the rate loudnorm's
    /// single-pass mode would otherwise upsample to 192 kHz (a much larger
    /// file for the same transcription).
    /// </summary>
    public static string[] BuildEnhanceCommand(
        string ffmpeg, string source, string dest, AudioEnhanceSettings settings)
    {
        var filters = new List<string>();
        if (settings.HighPass && settings.HighPassHz > 0)
        {
            filters.Add("highpass=f=" + settings.HighPassHz.ToString(CultureInfo.InvariantCulture));
        }

        if (settings.Denoise)
        {
            filters.Add("afftdn=nf=-25");
        }

        if (settings.Loudnorm)
        {
            filters.Add("loudnorm=I=-16:TP=-1.5:LRA=11");
        }

        // whisper always works on 16 kHz mono s16; the enhanced file is an
        // intermediate for it, so it is produced in exactly that format
        filters.Add("aresample=16000,aformat=sample_fmts=s16");

        var command = new List<string>
        {
            ffmpeg,
            "-hide_banner", "-loglevel", "info", "-nostdin", "-y",
            "-i", source,
            "-vn",
            "-af", string.Join(",", filters),
            "-c:a", "flac",
            dest,
        };
        return [.. command];
    }

    /// <summary>
    /// Converts <paramref name="source"/> to <paramref name="dest"/> (a <c>.flac</c> file).
    /// When <paramref name="onLogLine"/> is given, the process goes through the
    /// streaming seam and every line of ffmpeg's output (stream info, progress,
    /// errors) is delivered to it.
    /// </summary>
    public static string Convert(
        string ffmpeg,
        string source,
        string dest,
        SystemDetector.Runner runner,
        Action<string> milestone,
        int timeoutMs = DefaultTimeoutMs,
        Action<string>? onLogLine = null,
        ProcessRunner.StreamingRunner? streaming = null,
        CancellationToken cancellationToken = default)
    {
        milestone($"converting {Path.GetFileName(source)} to FLAC ...");
        var (rc, output) = onLogLine is null && !cancellationToken.CanBeCanceled
            ? runner(BuildConvertCommand(ffmpeg, source, dest), null, timeoutMs)
            : ProcessRunner.RunLogged(streaming ?? ProcessRunner.DefaultStreamingRunner("ffmpeg"),
                BuildConvertCommand(ffmpeg, source, dest), timeoutMs, onLogLine, cancellationToken);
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

    /// <summary>
    /// Enhances <paramref name="source"/> into <paramref name="dest"/> (a
    /// <c>.flac</c> file) with the <paramref name="settings"/> filter chain.
    /// When <paramref name="onLogLine"/> is given, the process goes through
    /// the streaming seam and every line of ffmpeg's output (stream info,
    /// progress, errors) is delivered to it.
    /// </summary>
    public static string Enhance(
        string ffmpeg,
        string source,
        string dest,
        SystemDetector.Runner runner,
        Action<string> milestone,
        AudioEnhanceSettings settings,
        int timeoutMs = DefaultTimeoutMs,
        Action<string>? onLogLine = null,
        ProcessRunner.StreamingRunner? streaming = null,
        CancellationToken cancellationToken = default)
    {
        milestone($"improving {Path.GetFileName(source)} (high-pass + loudness normalization) ...");
        var command = BuildEnhanceCommand(ffmpeg, source, dest, settings);
        var (rc, output) = onLogLine is null && !cancellationToken.CanBeCanceled
            ? runner(command, null, timeoutMs)
            : ProcessRunner.RunLogged(streaming ?? ProcessRunner.DefaultStreamingRunner("ffmpeg"),
                command, timeoutMs, onLogLine, cancellationToken);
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
