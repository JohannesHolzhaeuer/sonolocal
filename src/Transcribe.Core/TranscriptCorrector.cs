using System.Globalization;
using System.Text;

namespace Transcribe.Core;

/// <summary>
/// One spelling error the correction found: the transcript's text (<see
/// cref="Original"/>) and what it was corrected to (<see
/// cref="Corrected"/>); either side is empty when a word was inserted or
/// removed.
/// </summary>
public readonly record struct SpellingCorrection(string Original, string Corrected);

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

    /// <summary>The opening line of the prompt's transcript block.</summary>
    public const string TranscriptOpen = "<<TRANSCRIPT";

    /// <summary>
    /// The model's generation without an echoed opening line of the prompt's
    /// transcript block (<see cref="TranscriptOpen"/>): a model may answer
    /// with that line before the corrected transcript. While the generation
    /// is still writing it (its text so far is the start of the line),
    /// nothing is generated yet.
    /// </summary>
    public static string StripEcho(string generated)
    {
        var text = generated.TrimStart();
        if (TranscriptOpen.StartsWith(text, StringComparison.Ordinal))
        {
            return "";
        }

        return text.StartsWith(TranscriptOpen, StringComparison.Ordinal)
            ? text[TranscriptOpen.Length..].TrimStart()
            : text;
    }

    /// <summary>
    /// Builds the correction prompt around the transcript. The leading
    /// <c>/no_think</c> line switches the Qwen3 models off their
    /// chain-of-thought mode (other models treat it as an inert instruction
    /// line), so the whole output budget goes to the transcript itself. When
    /// <paramref name="dictionary"/> is set, its terms are required to appear
    /// with exactly that spelling (whisper was told to prefer them, the
    /// correction must not "fix" them back).
    /// </summary>
    /// <summary>
    /// The transcript text embedded in the prompt: trimmed, and clipped to
    /// <see cref="MaxTranscriptChars"/> with a truncation marker when longer.
    /// The model re-emits this text (corrected), so its length is the
    /// correction's progress denominator.
    /// </summary>
    public static string PromptTranscript(string transcript)
    {
        var text = transcript.Trim();
        return text.Length > MaxTranscriptChars
            ? text[..MaxTranscriptChars] + "\n[... transcript truncated ...]"
            : text;
    }

    public static string BuildPrompt(string transcript, string? dictionary)
    {
        var text = PromptTranscript(transcript);

        return
            "/no_think\n" +
            "Correct the spelling of the transcript below.\n" +
            "- Only fix spelling mistakes and typos; do not reword, and do not change the meaning, the language, the punctuation or the line structure.\n" +
            "- Keep every speaker label at the start of a line (like \"Speaker 1:\") exactly as it is.\n" +
            (string.IsNullOrWhiteSpace(dictionary) ? "" :
                $"- These terms must appear with exactly this spelling: {dictionary.Trim()}.\n") +
            "- Output the corrected transcript only, without a preamble or a heading.\n\n" +
            "Transcript:\n" +
            TranscriptOpen + "\n" +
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
            // and costs a negligible quality drop for a correction
            "-ctk", "q8_0",
            "-ctv", "q8_0",
        };
        if (cpuOnly)
        {
            command.AddRange(["-ngl", "0"]);
        }

        LlamaRuntime.AddModelArguments(command, modelInfo);
        // a correction should stay close to the input
        command.AddRange(["--temp", "0.1", "-t", threads.ToString(CultureInfo.InvariantCulture)]);
        return [.. command];
    }

    /// <summary>
    /// The transcript shown while a correction runs: the text generated so
    /// far (<paramref name="corrected"/>, the finished part) followed by the
    /// rest of the <paramref name="input"/> the generation has not reached
    /// yet, plus the length of the finished part. The model re-emits the
    /// input's text, so the generated length marks the position it has
    /// reached (clamped to the input's length).
    /// </summary>
    public static (string Text, int FinishedLength) LivePreview(string input, string corrected)
    {
        var finished = Math.Min(corrected.Length, input.Length);
        return (corrected + input[finished..], finished);
    }

    /// <summary>
    /// How far the comparison looks for the texts to match again after a
    /// difference (words on either side): a replacement, a split or merged
    /// words and a re-punctuated sentence resync well inside it.
    /// </summary>
    public const int ResyncLookahead = 24;

    /// <summary>
    /// The spelling errors found in the <paramref name="corrected"/> text so
    /// far, compared word by word with the <paramref name="input"/> the model
    /// re-emits: where the corrected words stop matching the input's, an
    /// error sits, and its original and corrected span (several words when
    /// one was split or merged) are reported in the order of the transcript.
    /// While the correction still writes (<paramref name="complete"/> is
    /// <see langword="false"/>), a difference in the last generated word is
    /// not reported yet - the word may merely be unfinished; it is part of
    /// the final comparison once the correction is done.
    /// </summary>
    public static IReadOnlyList<SpellingCorrection> Corrections(string input, string corrected, bool complete)
    {
        var original = Words(input);
        var replacement = Words(corrected);
        var found = new List<SpellingCorrection>();
        var lastAtEnd = false; // the latest difference ran up to the last generated word
        int i = 0, j = 0;
        while (i < original.Length && j < replacement.Length)
        {
            if (original[i] == replacement[j])
            {
                i++;
                j++;
                lastAtEnd = false;
                continue;
            }

            var (originalSkip, correctedSkip) = Resync(original, i, replacement, j);
            found.Add(new SpellingCorrection(
                string.Join(' ', original[i..(i + originalSkip)]),
                string.Join(' ', replacement[j..(j + correctedSkip)])));
            i += originalSkip;
            j += correctedSkip;
            lastAtEnd = j == replacement.Length;
        }

        // the latest difference ran up to the last generated word: that word
        // may still be growing (the input's "definately" against the
        // "definite" of "definitely" so far), so the difference waits for
        // the words to come - the completed correction reports it
        if (!complete && lastAtEnd)
        {
            found.RemoveAt(found.Count - 1);
        }

        return found;
    }

    /// <summary>The words of a text (runs of non-whitespace; the whitespace between them does not count).</summary>
    private static string[] Words(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Where the texts match again after a difference at word <paramref
    /// name="i"/> of the <paramref name="original"/> and word <paramref
    /// name="j"/> of the <paramref name="corrected"/> text: the numbers of
    /// words to skip on either side to reach the nearest pair of equal
    /// words - the fewest skipped in total, an inserted word before a
    /// removed one, a replacement last. Nothing matches again within the
    /// lookahead: one word of either side is the difference.
    /// </summary>
    private static (int OriginalSkip, int CorrectedSkip) Resync(
        string[] original, int i, string[] corrected, int j)
    {
        for (var total = 1; total <= 2 * ResyncLookahead; total++)
        {
            for (var originalSkip = Math.Max(0, total - ResyncLookahead); originalSkip <= Math.Min(ResyncLookahead, total); originalSkip++)
            {
                var correctedSkip = total - originalSkip;
                if (i + originalSkip < original.Length && j + correctedSkip < corrected.Length
                    && original[i + originalSkip] == corrected[j + correctedSkip])
                {
                    return (originalSkip, correctedSkip);
                }
            }
        }

        return (1, 1);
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
    /// <param name="onProgress">
    /// Receives the correction's estimated percentage (0-100) as the corrected
    /// text is generated: the model re-emits a transcript of the input's length,
    /// so the generated character count over the (clipped) input length is the
    /// estimate. It stays below 100 while generating and reports 100 only after
    /// a successful run; the model load and the prompt processing stay without
    /// a percentage (the caller shows an indeterminate bar until then).
    /// </param>
    /// <param name="onOutput">
    /// Receives the corrected text generated so far (the finished part of the
    /// transcript; see <see cref="LivePreview"/>) while the model writes it.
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
        ProcessRunner.ChunkStreamingRunner? chunkStreaming = null,
        Action<int>? onProgress = null,
        ModelInfo? modelInfo = null,
        Action<string>? onOutput = null,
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
            (int Rc, string Output) Run(bool cpuOnly)
            {
                var command = BuildCommand(llama, model, promptFile, threads, contextSize, modelInfo, cpuOnly);
                if (onProgress is not null || onOutput is not null)
                {
                    // The corrected text mirrors the input's length, so the
                    // generated character count over the (clipped) input
                    // length is the progress. It stays below 100 while
                    // generating; a completed run reports 100.
                    var expectedChars = PromptTranscript(transcript).Length;
                    var stdoutSoFar = new System.Text.StringBuilder();
                    var previousPercent = -1;
                    var (streamRc, stdout, stderr) = (chunkStreaming ?? ProcessRunner.DefaultChunkStreamingRunner("llama"))(
                        command,
                        timeoutMs,
                        chunk =>
                        {
                            stdoutSoFar.Append(chunk);
                            var preview = Summarizer.ExtractLiveAfterMarker(stdoutSoFar.ToString(), Marker);
                            if (preview is null)
                            {
                                return;
                            }

                            preview = StripEcho(preview);
                            onOutput?.Invoke(preview);
                            if (onProgress is null)
                            {
                                return;
                            }

                            var percent = Math.Min(99, preview.Length * 100 / expectedChars);
                            if (percent != previousPercent)
                            {
                                previousPercent = percent;
                                onProgress(percent);
                            }
                        },
                        onLogLine,
                        cancellationToken);
                    return (streamRc, stdout + "\n" + stderr);
                }

                return onLogLine is null && !cancellationToken.CanBeCanceled
                    ? runner(command, null, timeoutMs)
                    : ProcessRunner.RunLogged(streaming ?? ProcessRunner.DefaultStreamingRunner("llama"),
                        command, timeoutMs, onLogLine, cancellationToken);
            }

            var (rc, output) = Run(cpuOnly: false);
            if (rc != 0 && LlamaRuntime.IsGpuMemoryFailure(output))
            {
                milestone("GPU memory is insufficient; retrying on the CPU without another model download ...");
                onProgress?.Invoke(0); // the CPU run generates the text from scratch
                (rc, output) = Run(cpuOnly: true);
            }

            if (rc != 0)
            {
                throw new ProcessingException($"llama failed (exit code {rc}): {Transcriber.Tail(output)}");
            }

            var corrected = StripEcho(Summarizer.ExtractAfterMarker(output, Marker));
            if (string.IsNullOrWhiteSpace(corrected))
            {
                throw new ProcessingException("llama finished, but produced no corrected transcript");
            }

            File.WriteAllText(outPath, corrected + "\n", Encoding.UTF8);
            onProgress?.Invoke(100);
            return outPath;
        }
        finally
        {
            Provisioner.TryDelete(promptFile);
        }
    }
}
