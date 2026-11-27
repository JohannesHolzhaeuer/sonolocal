using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Transcribe.Core;

/// <summary>
/// Transcribes one audio file (WAV, FLAC, ...) with the provisioned
/// <c>whisper-cli</c>; whisper's built-in decoder picks the format from the
/// file's content, so the extension is irrelevant. The command is pure data
/// (see <see cref="BuildCommand"/>) so it is unit-testable; the process I/O
/// goes through the injectable runner seam. The call blocks for the duration
/// of the transcription; callers offload it with <c>Task.Run</c>.
/// </summary>
public static class Transcriber
{
    /// <summary>
    /// How long one transcription may take. On a CPU with a large model a
    /// long recording can need hours; this is a safety net, not an estimate.
    /// </summary>
    public const int DefaultTimeoutMs = 8 * 60 * 60 * 1000;

    /// <summary>
    /// A process seam that streams stderr lines while the process runs (whisper's
    /// progress lines arrive this way); returns the exit code and the combined
    /// output.
    /// </summary>
    public delegate (int ReturnCode, string Output) StreamingRunner(
        string[] command, int timeoutMs, Action<string> onStderrLine);

    /// <summary>The default streaming seam: the shared process runner, stderr line by line.</summary>
    [ExcludeFromCodeCoverage] // process I/O seam; the logic is tested via injected runners
    public static StreamingRunner DefaultStreamingRunner() => (command, timeoutMs, onStderrLine) =>
    {
        var (rc, stdout, stderr) = ProcessRunner.Run(command, timeoutMs, null, "whisper", onStderrLine);
        return (rc, stdout + "\n" + stderr);
    };

    /// <summary>The whisper-cli command line for one transcription.</summary>
    public static string[] BuildCommand(
        string whisper, string model, string audio, string transcriptBase, int threads,
        string? initialPrompt = null, bool progress = false)
    {
        var command = new List<string>
        {
            whisper,
            "-m", model,
            "-f", audio,
            "-l", "auto", // language auto-detect; the default ("en") mistranscribes other languages
            "-otxt", "-of", transcriptBase,
            "-t", threads.ToString(CultureInfo.InvariantCulture),
        };
        if (string.IsNullOrWhiteSpace(initialPrompt) is false)
        {
            // the initial prompt has no short flag in whisper.cpp (-p is --processors)
            command.Add("--prompt");
            command.Add(initialPrompt);
        }

        if (progress)
        {
            // whisper prints "progress =  NN%" lines to stderr (at least every 5 %)
            command.Add("--print-progress");
        }

        return [.. command];
    }

    /// <summary>
    /// The percentage (0..100) of one whisper progress line
    /// (<c>whisper_print_progress_callback: progress =  42%</c>), or
    /// <see langword="false"/> when the line carries none.
    /// </summary>
    public static bool TryParseProgress(string line, out int percent)
    {
        percent = 0;
        const string marker = "progress ="; // whisper right-aligns the percentage ("=  42%")
        var start = line.LastIndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        start += marker.Length;
        while (start < line.Length && line[start] == ' ')
        {
            start++;
        }

        var end = start;
        while (end < line.Length && char.IsDigit(line[end]))
        {
            end++;
        }

        if (end == start || end >= line.Length || line[end] != '%')
        {
            return false;
        }

        return int.TryParse(line[start..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out percent);
    }

    /// <summary>
    /// Runs whisper on <paramref name="audio"/> and returns the path of the
    /// resulting <c>&lt;transcriptBase&gt;.txt</c>. When <paramref name="onProgress"/>
    /// is given, whisper runs with <c>--print-progress</c> and the percentage
    /// from its stderr lines is reported through the callback. When
    /// <paramref name="onProgress"/> or <paramref name="onLogLine"/> is given,
    /// the process goes through the streaming seam (not <paramref name="runner"/>)
    /// and every stderr line - whisper's verbose output - is delivered to
    /// <paramref name="onLogLine"/> when it is set.
    /// </summary>
    public static string Transcribe(
        string whisper,
        string model,
        string audio,
        string transcriptBase,
        SystemDetector.Runner runner,
        Action<string> milestone,
        int threads,
        int timeoutMs = DefaultTimeoutMs,
        string? initialPrompt = null,
        Action<int>? onProgress = null,
        Action<string>? onLogLine = null,
        StreamingRunner? streaming = null)
    {
        milestone($"transcribing {Path.GetFileName(audio)} ...");
        (int rc, string output) = onProgress is null && onLogLine is null
            ? runner(BuildCommand(whisper, model, audio, transcriptBase, threads, initialPrompt), null, timeoutMs)
            : (streaming ??= DefaultStreamingRunner())(
                BuildCommand(whisper, model, audio, transcriptBase, threads, initialPrompt,
                    progress: onProgress is not null),
                timeoutMs,
                line =>
                {
                    if (onProgress is not null && TryParseProgress(line, out var percent))
                    {
                        onProgress(percent);
                    }

                    onLogLine?.Invoke(line);
                });
        if (rc != 0)
        {
            throw new ProcessingException($"whisper failed (exit code {rc}): {Tail(output)}");
        }

        var transcript = transcriptBase + ".txt";
        if (!File.Exists(transcript) || new FileInfo(transcript).Length == 0)
        {
            throw new ProcessingException("whisper finished, but produced no transcript");
        }

        return transcript;
    }

    /// <summary>Up to the last <paramref name="maxChars"/> characters of a process output (for error messages).</summary>
    public static string Tail(string output, int maxChars = 500)
    {
        var text = output.Trim();
        return text.Length <= maxChars ? text : "..." + text[^maxChars..];
    }
}
