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

    /// <summary>The whisper-cli command line for one transcription.</summary>
    public static string[] BuildCommand(
        string whisper, string model, string audio, string transcriptBase, int threads, string? initialPrompt = null)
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

        return [.. command];
    }

    /// <summary>
    /// Runs whisper on <paramref name="audio"/> and returns the path of the
    /// resulting <c>&lt;transcriptBase&gt;.txt</c>.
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
        string? initialPrompt = null)
    {
        milestone($"transcribing {Path.GetFileName(audio)} ...");
        var (rc, output) = runner(BuildCommand(whisper, model, audio, transcriptBase, threads, initialPrompt), null, timeoutMs);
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
