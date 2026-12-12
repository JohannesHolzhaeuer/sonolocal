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
    public static string[] BuildConvertCommand(string ffmpeg, string source, string dest, bool withProgress = false)
    {
        var command = new List<string>
        {
            ffmpeg,
            "-hide_banner", "-loglevel", "info", "-nostdin", "-y", // info: the stream info and the time= progress lines
        };
        if (withProgress)
        {
            // the machine-readable progress report on stdout (the banner's
            // Duration on stderr gives the denominator); -nostats keeps the
            // human stats line (which uses carriage returns) out of the log
            command.AddRange(["-progress", "pipe:1", "-nostats"]);
        }

        command.AddRange(["-i", source, "-vn", "-c:a", "flac", dest]); // audio only (a video file yields its audio track)
        return [.. command];
    }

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
        string ffmpeg, string source, string dest, AudioEnhanceSettings settings, bool withProgress = false)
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
        };
        if (withProgress)
        {
            // the machine-readable progress report on stdout (the banner's
            // Duration on stderr gives the denominator); -nostats keeps the
            // human stats line (which uses carriage returns) out of the log
            command.AddRange(["-progress", "pipe:1", "-nostats"]);
        }

        command.AddRange(["-i", source, "-vn", "-af", string.Join(",", filters), "-c:a", "flac", dest]);
        return [.. command];
    }

    /// <summary>
    /// Converts <paramref name="source"/> to <paramref name="dest"/> (a <c>.flac</c> file).
    /// When <paramref name="onLogLine"/> is given, the process goes through the
    /// streaming seam and every line of ffmpeg's output (stream info, progress,
    /// errors) is delivered to it. When <paramref name="onProgress"/> is given,
    /// ffmpeg also runs with <c>-progress pipe:1</c> and the conversion's
    /// percentage is derived from the encoded position over the source's
    /// duration - an exact measure, not an estimate. It stays below 100 while
    /// converting and reports 100 only after a successful conversion; without
    /// a parsable duration the caller keeps an indeterminate bar.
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
        Action<int>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        milestone($"converting {Path.GetFileName(source)} to FLAC ...");
        var (rc, output) = RunFfmpeg(
            BuildConvertCommand(ffmpeg, source, dest, withProgress: onProgress is not null),
            timeoutMs, runner, onLogLine, streaming, onProgress, cancellationToken);
        if (rc != 0)
        {
            throw new ProcessingException($"ffmpeg failed (exit code {rc}): {Transcriber.Tail(output)}");
        }

        if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
        {
            throw new ProcessingException("ffmpeg finished, but produced no audio file");
        }

        onProgress?.Invoke(100);
        return dest;
    }

    /// <summary>
    /// Enhances <paramref name="source"/> into <paramref name="dest"/> (a
    /// <c>.flac</c> file) with the <paramref name="settings"/> filter chain.
    /// When <paramref name="onLogLine"/> is given, the process goes through
    /// the streaming seam and every line of ffmpeg's output (stream info,
    /// progress, errors) is delivered to it. When <paramref name="onProgress"/>
    /// is given, ffmpeg also runs with <c>-progress pipe:1</c> and the run's
    /// percentage is derived from the encoded position over the source's
    /// duration - an exact measure, not an estimate. It stays below 100 while
    /// converting and reports 100 only after a successful run; without a
    /// parsable duration the caller keeps an indeterminate bar.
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
        Action<int>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        milestone($"improving {Path.GetFileName(source)} (high-pass + loudness normalization) ...");
        var command = BuildEnhanceCommand(ffmpeg, source, dest, settings, withProgress: onProgress is not null);
        var (rc, output) = RunFfmpeg(command, timeoutMs, runner, onLogLine, streaming, onProgress, cancellationToken);
        if (rc != 0)
        {
            throw new ProcessingException($"ffmpeg failed (exit code {rc}): {Transcriber.Tail(output)}");
        }

        if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
        {
            throw new ProcessingException("ffmpeg finished, but produced no audio file");
        }

        onProgress?.Invoke(100);
        return dest;
    }

    /// <summary>
    /// Runs one ffmpeg command: through the plain runner when no live reporting
    /// is needed, otherwise through the streaming seam. With
    /// <paramref name="onProgress"/>, the <c>-progress</c> lines on stdout give
    /// the encoded position while the banner's <c>Duration:</c> line on stderr
    /// gives the total, so the percentage is exact.
    /// </summary>
    private static (int ReturnCode, string Output) RunFfmpeg(
        string[] command, int timeoutMs, SystemDetector.Runner runner, Action<string>? onLogLine,
        ProcessRunner.StreamingRunner? streaming, Action<int>? onProgress, CancellationToken cancellationToken)
    {
        if (onProgress is null)
        {
            return onLogLine is null && !cancellationToken.CanBeCanceled
                ? runner(command, null, timeoutMs)
                : ProcessRunner.RunLogged(streaming ?? ProcessRunner.DefaultStreamingRunner("ffmpeg"),
                    command, timeoutMs, onLogLine, cancellationToken);
        }

        long totalUs = 0;
        var (rc, stdout, stderr) = (streaming ?? ProcessRunner.DefaultStreamingRunner("ffmpeg"))(
            command, timeoutMs,
            line =>
            {
                if (TryParseOutTimeUs(line, out var current) && totalUs > 0)
                {
                    onProgress((int)Math.Clamp(current * 100 / totalUs, 0, 99));
                }

                onLogLine?.Invoke(line);
            },
            line =>
            {
                if (TryParseDurationUs(line, out var total))
                {
                    totalUs = total;
                }

                onLogLine?.Invoke(line);
            },
            cancellationToken);
        return (rc, stdout + "\n" + stderr);
    }

    /// <summary>
    /// The total duration in microseconds from one ffmpeg banner line
    /// (<c>  Duration: 00:05:23.00, start: ...</c>), or <see langword="false"/>
    /// when the line carries no numeric duration.
    /// </summary>
    public static bool TryParseDurationUs(string line, out long totalUs)
    {
        totalUs = 0;
        const string Marker = "Duration:";
        var start = line.IndexOf(Marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        var text = line[(start + Marker.Length)..];
        var end = text.IndexOf(',');
        if (end >= 0)
        {
            text = text[..end];
        }

        if (!TimeSpan.TryParse(text.Trim(), CultureInfo.InvariantCulture, out var duration))
        {
            return false;
        }

        totalUs = duration.Ticks / 10; // 100 ns ticks to microseconds
        return true;
    }

    /// <summary>
    /// The encoded position in microseconds of one ffmpeg <c>-progress</c>
    /// stdout line (<c>out_time_us=123456789</c>, or the clock format
    /// <c>out_time=00:00:02.123456</c>), or <see langword="false"/> when the
    /// line carries neither.
    /// </summary>
    public static bool TryParseOutTimeUs(string line, out long us)
    {
        us = 0;
        const string Microseconds = "out_time_us=";
        var index = line.IndexOf(Microseconds, StringComparison.Ordinal);
        if (index >= 0)
        {
            return long.TryParse(
                line[(index + Microseconds.Length)..].TrimEnd(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out us);
        }

        const string Clock = "out_time=";
        index = line.IndexOf(Clock, StringComparison.Ordinal);
        if (index < 0)
        {
            return false;
        }

        if (!TimeSpan.TryParse(line[(index + Clock.Length)..].TrimEnd(), CultureInfo.InvariantCulture, out var time))
        {
            return false;
        }

        us = time.Ticks / 10;
        return true;
    }
}
