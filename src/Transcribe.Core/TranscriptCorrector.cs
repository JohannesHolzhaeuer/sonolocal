using System.Globalization;
using System.Text;

namespace Transcribe.Core;

/// <summary>
/// Corrects the spelling of a transcript with the provisioned <c>llama-cli</c>
/// in single-turn, non-interactive mode (mirroring <see cref="Summarizer"/>).
/// Unlike the summary, the output is as long as the input - the corrected
/// transcript - so the transcript is capped lower (<see cref="MaxTranscriptChars"/>)
/// and the generation budget is correspondingly larger, and the context is
/// sized for prompt + an output of the same size. The model output is
/// extracted from the CLI's stdout with the shared
/// <see cref="Summarizer.ExtractAfterMarker"/>. The process I/O goes through
/// the injectable runner seam; the call blocks for the duration of the
/// correction, so callers offload it with <c>Task.Run</c>.
/// </summary>
public static class TranscriptCorrector
{
    /// <summary>How long one correction may take (safety net, not an estimate).</summary>
    public const int DefaultTimeoutMs = 2 * 60 * 60 * 1000;

    /// <summary>Smallest context allocated (short prompts still need template + output room).</summary>
    public const int MinContext = 4096;

    /// <summary>Largest context allocated (the catalog's models support it natively; see <see cref="Summarizer.MaxContext"/>).</summary>
    public const int MaxContext = Summarizer.MaxContext;

    /// <summary>
    /// Maximum number of tokens to generate. The corrected transcript is as
    /// long as the input, so the budget covers <see cref="MaxTranscriptChars"/>
    /// at ~3 chars/token (15 000) with margin.
    /// </summary>
    public const int MaxTokens = 16384;

    /// <summary>
    /// Longest transcript embedded in the prompt. The model has to re-emit the
    /// whole transcript, so prompt and output need the context twice over: at
    /// ~3 chars/token this keeps 2 x (prompt + instructions) + headroom inside
    /// <see cref="MaxContext"/> (90 000 chars, the summarizer's cap, would not
    /// fit).
    /// </summary>
    public const int MaxTranscriptChars = 45000;

    /// <summary>End-of-transcript marker; the model output is extracted after the last occurrence.</summary>
    public const string Marker = "CORRECTION>>>";

    /// <summary>
    /// Builds the correction prompt around the transcript. The leading
    /// <c>/no_think</c> line switches the Qwen3 models off their
    /// chain-of-thought mode (other models treat it as an inert instruction
    /// line), so the whole output budget goes to the transcript itself. When
    /// <paramref name="dictionary"/> is set, its terms are required to appear
    /// with exactly that spelling (whisper was told to prefer them, the
    /// correction must not "fix" them back).
    /// </summary>
    public static string BuildPrompt(string transcript, string? dictionary)
    {
        var text = transcript.Trim();
        if (text.Length > MaxTranscriptChars)
        {
            text = text[..MaxTranscriptChars] + "\n[... transcript truncated ...]";
        }

        return
            "/no_think\n" +
            "Correct the spelling of the transcript below.\n" +
            "- Only fix spelling mistakes and typos; do not reword, and do not change the meaning, the language, the punctuation or the line structure.\n" +
            "- Keep every speaker label at the start of a line (like \"Speaker 1:\") exactly as it is.\n" +
            (string.IsNullOrWhiteSpace(dictionary) ? "" :
                $"- These terms must appear with exactly this spelling: {dictionary.Trim()}.\n") +
            "- Output the corrected transcript only, without a preamble or a heading.\n\n" +
            "Transcript:\n" +
            "<<TRANSCRIPT\n" +
            text + "\n" +
            Marker + "\n";
    }

    /// <summary>
    /// The prompt context for one correction: the smallest power of two that
    /// holds the prompt (estimated at a conservative 3 chars/token) plus an
    /// output of the same size and headroom, clamped to
    /// <c>[<see cref="MinContext"/>, <see cref="MaxContext"/>]</c>.
    /// </summary>
    public static int ContextSizeFor(string prompt)
    {
        var estimatedPromptTokens = (long)prompt.Length / 3;
        var needed = estimatedPromptTokens * 2 + 512;
        var context = MinContext;
        while (context < needed && context < MaxContext)
        {
            context *= 2;
        }

        return Math.Min(context, MaxContext);
    }

    /// <summary>The llama-cli command line for one correction.</summary>
    public static string[] BuildCommand(
        string llama, string model, string promptFile, int threads, int contextSize,
        ModelInfo? modelInfo = null)
    {
        var command = new List<string>
        {
            llama,
            "-m", model,
            "-f", promptFile, // the prompt can be long; pass it via file, not argv
            "-st", // single turn; with a predefined prompt this is non-interactive
            "--no-display-prompt",
            "--no-warmup",
            "-c", contextSize.ToString(CultureInfo.InvariantCulture),
            "-n", MaxTokens.ToString(CultureInfo.InvariantCulture),
            // q8_0 KV cache: at the 32768 context the f16 cache alone is ~10 GB;
            // quantized it is ~5 GB, which fits on integrated GPUs (shared memory)
            // and costs a negligible quality drop for a correction
            "-ctk", "q8_0",
            "-ctv", "q8_0",
        };
        LlamaRuntime.AddModelArguments(command, modelInfo);
        // a correction should stay close to the input
        command.AddRange(["--temp", "0.1", "-t", threads.ToString(CultureInfo.InvariantCulture)]);
        return [.. command];
    }

    /// <summary>
    /// Corrects the spelling of the transcript at <paramref name="transcriptPath"/>
    /// and writes the result to <paramref name="outPath"/>; returns the output
    /// path. The prompt is written to a scratch file for the duration of the run.
    /// </summary>
    /// <param name="promptDir">
    /// Scratch directory for the prompt file (defaults to the build area); tests
    /// point it at their own scratch.
    /// </param>
    public static string Correct(
        string llama,
        string model,
        string transcriptPath,
        string? dictionary,
        string outPath,
        SystemDetector.Runner runner,
        Action<string> milestone,
        int threads,
        int timeoutMs = DefaultTimeoutMs,
        string? promptDir = null,
        Action<string>? onLogLine = null,
        ProcessRunner.StreamingRunner? streaming = null,
        ModelInfo? modelInfo = null,
        CancellationToken cancellationToken = default)
    {
        var transcript = File.ReadAllText(transcriptPath);
        if (string.IsNullOrWhiteSpace(transcript))
        {
            throw new ProcessingException("the transcript is empty; nothing to correct");
        }

        promptDir ??= Path.Combine(Provisioner.DefaultBuildArea(), "prompts");
        Directory.CreateDirectory(promptDir);
        var promptFile = Path.Combine(promptDir, $"correction-{Path.GetFileNameWithoutExtension(transcriptPath)}.txt");
        var prompt = BuildPrompt(transcript, dictionary);
        var contextSize = ContextSizeFor(prompt);
        File.WriteAllText(promptFile, prompt, Encoding.UTF8);
        try
        {
            milestone("correcting the transcript's spelling ...");
            var (rc, output) = onLogLine is null && !cancellationToken.CanBeCanceled
                ? runner(BuildCommand(llama, model, promptFile, threads, contextSize, modelInfo), null, timeoutMs)
                : ProcessRunner.RunLogged(streaming ?? ProcessRunner.DefaultStreamingRunner("llama"),
                    BuildCommand(llama, model, promptFile, threads, contextSize, modelInfo), timeoutMs, onLogLine,
                    cancellationToken);
            if (rc != 0)
            {
                throw new ProcessingException($"llama failed (exit code {rc}): {Transcriber.Tail(output)}");
            }

            var corrected = Summarizer.ExtractAfterMarker(output, Marker);
            if (string.IsNullOrWhiteSpace(corrected))
            {
                throw new ProcessingException("llama finished, but produced no corrected transcript");
            }

            File.WriteAllText(outPath, corrected + "\n", Encoding.UTF8);
            return outPath;
        }
        finally
        {
            Provisioner.TryDelete(promptFile);
        }
    }
}
