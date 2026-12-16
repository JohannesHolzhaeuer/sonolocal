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

    /// <summary>Smallest context allocated (short prompts still need template + output room).</summary>
    public const int MinContext = 4096;

    /// <summary>
    /// Largest context allocated. The Qwen3 models in the catalog support it
    /// natively; the transcript cap (<see cref="MaxTranscriptChars"/>) is chosen
    /// so that no prompt ever needs more.
    /// </summary>
    public const int MaxContext = 32768;

    /// <summary>
    /// Maximum number of summary tokens to generate. The summary card (title,
    /// overview, up to six sections with badges and items, key figures, tasks,
    /// next steps and open points) needs roughly 1200 to 1800 tokens in
    /// practice; 1024 cut the card off in the middle of its JSON, which then
    /// failed to parse and left the raw text as the summary. 4096 leaves room
    /// for a long card.
    /// </summary>
    public const int MaxTokens = 4096;

    /// <summary>
    /// Longest transcript embedded in the prompt. At ~3 chars/token (a
    /// conservative estimate; measured German transcripts tokenize at ~4) this
    /// keeps the card instructions + transcript + output budget inside
    /// <see cref="MaxContext"/>: (80000 + instructions) / 3 + <see
    /// cref="MaxTokens"/> + 512 stays below 32768.
    /// </summary>
    public const int MaxTranscriptChars = 80000;

    /// <summary>End-of-transcript marker; the model output is extracted after the last occurrence.</summary>
    public const string Marker = "TRANSCRIPT>>>";

    /// <summary>The summarization instructions used when a caller supplies none.</summary>
    public const string DefaultPrompt =
        "Write a summary of the transcript below.\n" +
        "- Write the summary in the same language as the transcript.\n" +
        "- Start with a short overview of 2 to 4 sentences.\n" +
        "- Then list the key points as bullet points.\n" +
        "- If the transcript contains decisions, action items or open questions, " +
        "add a short section for each of those that is present.\n" +
        "- Do not invent facts that are not in the transcript.\n" +
        "- Output the summary only, without a heading or a preamble.";

    /// <summary>
    /// Builds the summarization prompt around the transcript, using
    /// <paramref name="instructions"/> or <see cref="DefaultPrompt"/> when they
    /// are missing or blank. The leading <c>/no_think</c> line switches the
    /// Qwen3 models off their chain-of-thought mode (other models treat it as
    /// an inert instruction line), so the whole output budget goes to the
    /// summary itself.
    /// </summary>
    public static string BuildPrompt(string transcript, string? instructions = null)
    {
        var text = transcript.Trim();
        if (text.Length > MaxTranscriptChars)
        {
            text = text[..MaxTranscriptChars] + "\n[... transcript truncated ...]";
        }

        var prompt = string.IsNullOrWhiteSpace(instructions) ? DefaultPrompt : instructions.Trim();
        return
            "/no_think\n" +
            prompt + "\n\n" +
            "Transcript:\n" +
            "<<TRANSCRIPT\n" +
            text + "\n" +
            Marker + "\n";
    }

    /// <summary>
    /// The prompt context for one summarization: the smallest power of two that
    /// holds the prompt (estimated at a conservative 3 chars/token) plus the
    /// output budget and headroom, clamped to
    /// <c>[<see cref="MinContext"/>, <see cref="MaxContext"/>]</c>.
    /// </summary>
    public static int ContextSizeFor(string prompt)
    {
        var estimatedPromptTokens = (long)prompt.Length / 3;
        var needed = estimatedPromptTokens + MaxTokens + 512;
        var context = MinContext;
        while (context < needed && context < MaxContext)
        {
            context *= 2;
        }

        return Math.Min(context, MaxContext);
    }

    /// <summary>The llama-cli command line for one summarization.</summary>
    public static string[] BuildCommand(
        string llama, string model, string promptFile, int threads, int contextSize,
        ModelInfo? modelInfo = null, bool cpuOnly = false)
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
            // and costs a negligible quality drop for summarization
            "-ctk", "q8_0",
            "-ctv", "q8_0",
        };
        if (cpuOnly)
        {
            command.AddRange(["-ngl", "0"]);
        }

        LlamaRuntime.AddModelArguments(command, modelInfo);
        if (LlamaRuntime.IsQwen4(modelInfo))
        {
            command.AddRange(["--top-p", "0.8", "--top-k", "20", "--min-p", "0.0", "--presence-penalty", "1.5"]);
        }

        command.AddRange(["--temp", LlamaRuntime.IsQwen4(modelInfo) ? "0.7" : "0.3"]);
        command.AddRange(["-t", threads.ToString(CultureInfo.InvariantCulture)]);
        return [.. command];
    }

    /// <summary>
    /// Summarizes <paramref name="transcriptPath"/> and writes the result to
    /// <paramref name="outPath"/>; returns the output path. The prompt is written
    /// to a scratch file for the duration of the run.
    /// </summary>
    /// <param name="instructions">Custom summarization instructions; null or blank uses the default.</param>
    /// <param name="promptDir">
    /// Scratch directory for the prompt file (defaults to the build area); tests
    /// point it at their own scratch.
    /// </param>
    /// <param name="onOutput">
    /// Receives every new clean generation snapshot as stdout arrives, including
    /// partial lines. The output file is updated before each callback. A failed
    /// run deletes the partial file and reports an empty snapshot; a successful
    /// run writes the final trimmed text.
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
        string? instructions = null,
        string? promptDir = null,
        Action<string>? onLogLine = null,
        ProcessRunner.StreamingRunner? streaming = null,
        ModelInfo? modelInfo = null,
        ProcessRunner.ChunkStreamingRunner? chunkStreaming = null,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default)
    {
        var transcript = File.ReadAllText(transcriptPath);
        if (string.IsNullOrWhiteSpace(transcript))
        {
            throw new ProcessingException("the transcript is empty; nothing to summarize");
        }

        promptDir ??= Path.Combine(Provisioner.DefaultBuildArea(), "prompts");
        Directory.CreateDirectory(promptDir);
        var promptFile = Path.Combine(promptDir, $"summary-{Path.GetFileNameWithoutExtension(transcriptPath)}.txt");
        var prompt = BuildPrompt(transcript, instructions);
        var contextSize = ContextSizeFor(prompt);
        File.WriteAllText(promptFile, prompt, Encoding.UTF8);
        try
        {
            milestone("summarizing ...");
            (int Rc, string Output) Run(bool cpuOnly)
            {
                var command = BuildCommand(llama, model, promptFile, threads, contextSize, modelInfo, cpuOnly);
                if (onOutput is not null)
                {
                    var stdoutSoFar = new StringBuilder();
                    string? previousPreview = null;
                    var (streamRc, stdout, stderr) = (chunkStreaming ?? ProcessRunner.DefaultChunkStreamingRunner("llama"))(
                        command,
                        timeoutMs,
                        chunk =>
                        {
                            stdoutSoFar.Append(chunk);
                            var preview = ExtractLiveAfterMarker(stdoutSoFar.ToString(), Marker);
                            if (preview is null || preview == previousPreview)
                            {
                                return;
                            }

                            previousPreview = preview;
                            if (preview.Length > 0)
                            {
                                // The same file the successful run returns is also the live view's source.
                                File.WriteAllText(outPath, preview, Encoding.UTF8);
                                onOutput(preview);
                            }
                        },
                        onLogLine,
                        cancellationToken);
                    return (streamRc, stdout + "\n" + stderr);
                }

                if (onLogLine is null && !cancellationToken.CanBeCanceled)
                {
                    return runner(command, null, timeoutMs);
                }

                return ProcessRunner.RunLogged(streaming ?? ProcessRunner.DefaultStreamingRunner("llama"),
                    command, timeoutMs, onLogLine, cancellationToken);
            }

            var (rc, output) = Run(cpuOnly: false);
            if (rc != 0 && LlamaRuntime.IsGpuMemoryFailure(output))
            {
                milestone("GPU memory is insufficient; retrying on the CPU without another model download ...");
                Provisioner.TryDelete(outPath);
                onOutput?.Invoke("");
                (rc, output) = Run(cpuOnly: true);
            }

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
        catch
        {
            // A partial live summary is not a completed output and must not skip a rerun.
            Provisioner.TryDelete(outPath);
            onOutput?.Invoke("");
            throw;
        }
        finally
        {
            Provisioner.TryDelete(promptFile);
        }
    }

    /// <summary>
    /// Extracts the summarization generation from llama-cli's one-shot stdout
    /// (see <see cref="ExtractAfterMarker"/>).
    /// </summary>
    public static string ExtractSummary(string output) => ExtractAfterMarker(output, Marker);

    /// <summary>
    /// The generation visible in an incomplete llama stdout stream, or
    /// <see langword="null"/> before the prompt marker/truncation line has
    /// arrived. Unlike the final extraction this keeps trailing whitespace and
    /// does not throw while the stream is still before the model's answer.
    /// </summary>
    public static string? ExtractLiveAfterMarker(string output, string marker)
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
        var index = body.LastIndexOf(marker, StringComparison.Ordinal);
        if (index >= 0)
        {
            return body[(index + marker.Length)..].TrimStart();
        }

        for (var i = end - 1; i >= 0; i--)
        {
            if (lines[i].Contains("(truncated)", StringComparison.Ordinal))
            {
                return string.Join('\n', lines[(i + 1)..end]).TrimStart();
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts the model's generation from llama-cli's one-shot stdout:
    /// everything after the last <paramref name="marker"/> line and before
    /// the trailing <c>[ Prompt: ... | Generation: ... ]</c> timing line. The
    /// banner, the echoed prompt and the trailing blank lines are dropped.
    /// For long prompts llama-cli truncates the echoed prompt ("... (truncated)"),
    /// so the marker is missing from the output; then the generation follows the
    /// truncation line instead.
    /// </summary>
    public static string ExtractAfterMarker(string output, string marker)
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
        var index = body.LastIndexOf(marker, StringComparison.Ordinal);
        if (index >= 0)
        {
            return body[(index + marker.Length)..].Trim();
        }

        // the echoed prompt was truncated by llama-cli: the generation starts
        // after the truncation line
        for (var i = end - 1; i >= 0; i--)
        {
            if (lines[i].Contains("(truncated)", StringComparison.Ordinal))
            {
                return string.Join('\n', lines[(i + 1)..end]).Trim();
            }
        }

        throw new ProcessingException("could not locate the model output in llama's stdout");
    }
}
