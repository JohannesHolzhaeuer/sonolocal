using System.Globalization;
using System.Text;

namespace Transcribe.Core;

/// <summary>
/// Summarizes a transcript with the provisioned <c>llama-cli</c> in
/// single-turn, non-interactive mode (<c>-st</c> with a predefined prompt).
/// The model's output is extracted from the CLI's stdout, which also carries
/// the banner, the prompt echo and a trailing timing line (see
/// <see cref="ExtractSummary"/>). The process I/O goes through the injectable
/// runner seam; the call blocks for the duration of the summarization, so
/// callers offload it with <c>Task.Run</c>.
/// </summary>
public static class Summarizer
{
    /// <summary>How long one summarization may take (safety net, not an estimate).</summary>
    public const int DefaultTimeoutMs = 2 * 60 * 60 * 1000;

    /// <summary>Prompt context. Holds roughly 90 minutes of transcript plus the summary.</summary>
    public const int ContextSize = 16384;

    /// <summary>Maximum number of summary tokens to generate.</summary>
    public const int MaxTokens = 1024;

    /// <summary>
    /// Longest transcript embedded in the prompt. At ~3.5 chars/token this keeps
    /// prompt + instructions + output budget inside <see cref="ContextSize"/>.
    /// </summary>
    public const int MaxTranscriptChars = 48000;

    /// <summary>End-of-transcript marker; the model output is extracted after the last occurrence.</summary>
    public const string Marker = "TRANSCRIPT>>>";

    /// <summary>Builds the summarization prompt around the transcript.</summary>
    public static string BuildPrompt(string transcript)
    {
        var text = transcript.Trim();
        if (text.Length > MaxTranscriptChars)
        {
            text = text[..MaxTranscriptChars] + "\n[... transcript truncated ...]";
        }

        return
            "Write a summary of the transcript below.\n" +
            "- Write the summary in the same language as the transcript.\n" +
            "- Start with a short overview of 2 to 4 sentences.\n" +
            "- Then list the key points as bullet points.\n" +
            "- If the transcript contains decisions, action items or open questions, " +
            "add a short section for each of those that is present.\n" +
            "- Do not invent facts that are not in the transcript.\n" +
            "- Output the summary only, without a heading or a preamble.\n\n" +
            "Transcript:\n" +
            "<<TRANSCRIPT\n" +
            text + "\n" +
            Marker + "\n";
    }

    /// <summary>The llama-cli command line for one summarization.</summary>
    public static string[] BuildCommand(string llama, string model, string promptFile, int threads) =>
    [
        llama,
        "-m", model,
        "-f", promptFile, // the prompt can be long; pass it via file, not argv
        "-st", // single turn; with a predefined prompt this is non-interactive
        "--no-display-prompt",
        "--no-warmup",
        "-c", ContextSize.ToString(CultureInfo.InvariantCulture),
        "-n", MaxTokens.ToString(CultureInfo.InvariantCulture),
        "--temp", "0.3",
        "-t", threads.ToString(CultureInfo.InvariantCulture),
    ];

    /// <summary>
    /// Summarizes <paramref name="transcriptPath"/> and writes the result to
    /// <paramref name="outPath"/>; returns the output path. The prompt is written
    /// to a scratch file for the duration of the run.
    /// </summary>
    /// <param name="promptDir">
    /// Scratch directory for the prompt file (defaults to the build area); tests
    /// point it at their own scratch.
    /// </param>
    public static string Summarize(
        string llama,
        string model,
        string transcriptPath,
        string outPath,
        SystemDetector.Runner runner,
        Action<string> milestone,
        int threads,
        int timeoutMs = DefaultTimeoutMs,
        string? promptDir = null)
    {
        var transcript = File.ReadAllText(transcriptPath);
        if (string.IsNullOrWhiteSpace(transcript))
        {
            throw new ProcessingException("the transcript is empty; nothing to summarize");
        }

        promptDir ??= Path.Combine(Provisioner.DefaultBuildArea(), "prompts");
        Directory.CreateDirectory(promptDir);
        var promptFile = Path.Combine(promptDir, $"summary-{Path.GetFileNameWithoutExtension(transcriptPath)}.txt");
        File.WriteAllText(promptFile, BuildPrompt(transcript), Encoding.UTF8);
        try
        {
            milestone("summarizing ...");
            var (rc, output) = runner(BuildCommand(llama, model, promptFile, threads), null, timeoutMs);
            if (rc != 0)
            {
                throw new ProcessingException($"llama failed (exit code {rc}): {Transcriber.Tail(output)}");
            }

            var summary = ExtractSummary(output);
            if (string.IsNullOrWhiteSpace(summary))
            {
                throw new ProcessingException("llama finished, but produced no summary");
            }

            File.WriteAllText(outPath, summary + "\n", Encoding.UTF8);
            return outPath;
        }
        finally
        {
            Provisioner.TryDelete(promptFile);
        }
    }

    /// <summary>
    /// Extracts the model's generation from llama-cli's one-shot stdout:
    /// everything after the last <see cref="Marker"/> line and before the
    /// trailing <c>[ Prompt: ... | Generation: ... ]</c> timing line. The
    /// banner, the echoed prompt and the trailing blank lines are dropped.
    /// </summary>
    public static string ExtractSummary(string output)
    {
        var lines = output.Split('\n');
        var end = lines.Length;
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (lines[i].TrimStart().StartsWith("[ Prompt:", StringComparison.Ordinal))
            {
                end = i;
                break;
            }
        }

        var body = string.Join('\n', lines[..end]);
        var index = body.LastIndexOf(Marker, StringComparison.Ordinal);
        if (index < 0)
        {
            throw new ProcessingException("could not locate the model output in llama's stdout");
        }

        return body[(index + Marker.Length)..].Trim();
    }
}
