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
    /// The whisper-cli command line for one transcription. <paramref name="language"/>
    /// is the recording's language (whisper's <c>-l</c> code); the default
    /// <c>auto</c> lets whisper detect it (the whisper default, <c>en</c>, would
    /// mistranscribe other languages). When <paramref name="vad"/> is set,
    /// whisper runs with Voice Activity Detection (the Silero model at
    /// <paramref name="vadModel"/>) and the given VAD settings.
    /// </summary>
    public static string[] BuildCommand(
        string whisper, string model, string audio, string transcriptBase, int threads,
        string? initialPrompt = null, bool progress = false, string language = "auto",
        VadSettings? vad = null, string? vadModel = null)
    {
        var command = new List<string>
        {
            whisper,
            "-m", model,
            "-f", audio,
            "-l", language,
            // the JSON output carries the per-segment times the speaker attribution needs;
            // it is available in every whisper.cpp build (the TSV flag is not)
            "-otxt", "-oj", "-of", transcriptBase,
            "-t", threads.ToString(CultureInfo.InvariantCulture),
            // Whisper feeds the previously decoded text back as context for the
            // next window, which reinforces a repetition loop once it starts
            // (typically over the quiet tail of a recording); without the text
            // context a loop stays confined to the window it began in.
            "--max-context", "0",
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

        if (vad is not null)
        {
            command.AddRange
            (
                [
                    "--vad",
                    "--vad-model", vadModel ?? "",
                    "--vad-threshold", vad.Threshold.ToString(CultureInfo.InvariantCulture),
                    "--vad-min-speech-duration-ms", vad.MinSpeechDurationMs.ToString(CultureInfo.InvariantCulture),
                    "--vad-min-silence-duration-ms", vad.MinSilenceDurationMs.ToString(CultureInfo.InvariantCulture),
                    "--vad-speech-pad-ms", vad.SpeechPadMs.ToString(CultureInfo.InvariantCulture),
                    "--vad-samples-overlap", vad.SamplesOverlap.ToString(CultureInfo.InvariantCulture),
                ]
            );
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
    /// Extracts the text from one completed whisper stdout segment
    /// (<c>[00:00:00.000 --&gt; 00:00:02.000]  Hello</c>). Diagnostic lines and
    /// blank segments are ignored.
    /// </summary>
    public static bool TryParseTranscriptSegment(string line, out string text)
    {
        text = "";
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith('[') is false)
        {
            return false;
        }

        var close = trimmed.IndexOf(']');
        if (close < 0 || trimmed[..close].Contains("-->", StringComparison.Ordinal) is false)
        {
            return false;
        }

        text = trimmed[(close + 1)..].Trim();
        return text.Length > 0;
    }

    /// <summary>
    /// How many repeats of a loop cycle count as whisper's repetition loop:
    /// on hard-to-decode audio (quiet or noisy stretches) the decoder can get
    /// stuck and emit the same line hundreds of times, or alternate a few
    /// lines ("Genau." / "Dann machen wir uns halt zwei." / ...). A real
    /// conversation never repeats a line three times in a row, so runs of
    /// <see cref="RepeatedLineThreshold"/> or more repeats of one cycle are
    /// collapsed to a single cycle.
    /// </summary>
    public const int RepeatedLineThreshold = 3;

    /// <summary>The longest loop cycle (lines per period) the detection considers.</summary>
    public const int MaxLoopCycle = 8;

    /// <summary>
    /// Collapses whisper's repetition loops in a transcript: a run of
    /// <see cref="RepeatedLineThreshold"/> or more repeats of one cycle -
    /// one identical line, or a few alternating lines (case- and
    /// whitespace-insensitive) - is reduced to one cycle. Lines that are not
    /// part of such a run - and all line endings - are kept as they are.
    /// </summary>
    public static string DeduplicateRepeatedLines(string text)
    {
        var lines = text.Split('\n');
        var result = new List<string>(lines.Length);
        for (var start = 0; start < lines.Length;)
        {
            var run = LoopRunLength(lines, start, out var cycle);
            var kept = run > 0 ? cycle : 1; // a loop keeps one cycle, other lines stay
            for (var i = start; i < start + kept; i++)
            {
                result.Add(lines[i]);
            }

            start += run > 0 ? run : 1;
        }

        return string.Join("\n", result);
    }

    /// <summary>
    /// The repetition loop starting at <paramref name="start"/> of
    /// <paramref name="lines"/>: the shortest cycle (1 to
    /// <see cref="MaxLoopCycle"/> lines) that repeats consecutively at least
    /// <see cref="RepeatedLineThreshold"/> times. Returns the run length in
    /// lines (0 when no loop starts there); <paramref name="cycle"/> receives
    /// the cycle length.
    /// </summary>
    public static int LoopRunLength(IReadOnlyList<string> lines, int start, out int cycle)
    {
        cycle = 0;
        // a cycle of c lines needs RepeatedLineThreshold * c lines to qualify
        var longest = Math.Min(MaxLoopCycle, (lines.Count - start) / RepeatedLineThreshold);
        for (var length = 1; length <= longest; length++)
        {
            var repeats = 1;
            while (start + (repeats + 1) * length <= lines.Count && MatchesCycle(lines, start, length, repeats))
            {
                repeats++;
            }

            if (repeats >= RepeatedLineThreshold)
            {
                cycle = length;
                return repeats * length;
            }
        }

        return 0;
    }

    /// <summary>Whether the repeats-th copy matches the cycle that starts at <paramref name="start"/>.</summary>
    private static bool MatchesCycle(IReadOnlyList<string> lines, int start, int cycle, int repeats)
    {
        for (var i = 0; i < cycle; i++)
        {
            if (!SameLine(lines[start + repeats * cycle + i], lines[start + i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether two transcript lines are the same line (ignoring case and surrounding whitespace).</summary>
    private static bool SameLine(string a, string b) =>
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs whisper on <paramref name="audio"/> and returns the path of the
    /// resulting <c>&lt;transcriptBase&gt;.txt</c>. When <paramref name="onProgress"/>
    /// is given, whisper runs with <c>--print-progress</c> and the percentage
    /// from its stderr lines is reported through the callback. When
    /// <paramref name="onProgress"/>, <paramref name="onLogLine"/> or
    /// <paramref name="onOutput"/> is given, the process goes through the
    /// streaming seam (not <paramref name="runner"/>) and every stderr line -
    /// whisper's verbose output - is delivered to <paramref name="onLogLine"/>
    /// when it is set. With <paramref name="onOutput"/>, every completed stdout
    /// segment also updates the transcript file and reports its full clean text.
    /// Failure or cancellation removes a new partial file, or restores the
    /// previous non-empty transcript when this was a re-transcription.
    /// Repetition loops in the resulting transcript are collapsed (see
    /// <see cref="DeduplicateRepeatedLines"/>). The recording's language goes
    /// to whisper's <c>-l</c> flag (<paramref name="language"/>, default
    /// <c>auto</c> = auto-detect); <paramref name="vad"/> (with the Silero
    /// model path <paramref name="vadModel"/>) turns on Voice Activity
    /// Detection.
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
        ProcessRunner.StreamingRunner? streaming = null,
        string language = "auto",
        VadSettings? vad = null,
        string? vadModel = null,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default)
    {
        milestone($"transcribing {Path.GetFileName(audio)} ...");
        var transcript = transcriptBase + ".txt";
        var liveTranscript = onOutput is null ? null : new System.Text.StringBuilder();
        var previousTranscript = File.Exists(transcript) && new FileInfo(transcript).Length > 0
            ? File.ReadAllText(transcript)
            : null;
        // a fresh transcription must not mistake an older JSON for whisper's
        // result (the timing file and the exit-code check below read it)
        if (previousTranscript is null)
        {
            Provisioner.TryDelete(transcriptBase + ".json");
            Provisioner.TryDelete(transcriptBase + ".tsv");
        }

        try
        {
            int rc;
            string output;
            // the plain runner has no cancellation token, so a cancellable run goes
            // through the streaming seam (which forwards the token to the process)
            if (onProgress is null && onLogLine is null && onOutput is null && !cancellationToken.CanBeCanceled)
            {
                (rc, output) = runner(BuildCommand(whisper, model, audio, transcriptBase, threads, initialPrompt,
                    language: language, vad: vad, vadModel: vadModel), null, timeoutMs);
            }
            else
            {
                var (streamRc, stdout, stderr) = (streaming ??= ProcessRunner.DefaultStreamingRunner("whisper"))(
                    BuildCommand(whisper, model, audio, transcriptBase, threads, initialPrompt,
                        progress: onProgress is not null, language: language, vad: vad, vadModel: vadModel),
                    timeoutMs,
                    onStdoutLine: liveTranscript is null ? null : line =>
                    {
                        if (TryParseTranscriptSegment(line, out var text))
                        {
                            liveTranscript.Append(text).Append('\n');
                            var preview = DeduplicateRepeatedLines(liveTranscript.ToString());
                            // The real output file grows with every completed whisper segment.
                            // whisper writes the same file itself at the end: when that
                            // write is in progress (the last segment), this one is skipped -
                            // whisper's is complete.
                            try
                            {
                                File.WriteAllText(transcript, preview);
                            }
                            catch (IOException)
                            {
                            }

                            onOutput!(preview);
                        }
                    },
                    onStderrLine: line =>
                    {
                        if (onProgress is not null && TryParseProgress(line, out var percent))
                        {
                            onProgress(percent);
                        }

                        onLogLine?.Invoke(line);
                    },
                    cancellationToken);
                rc = streamRc;
                output = stdout + "\n" + stderr;
            }

            if (rc != 0 && !HasTranscriptJson(transcriptBase))
            {
                throw new ProcessingException($"whisper failed (exit code {rc}): {Tail(WithoutTimings(output))}");
            }

            if (rc != 0)
            {
                // whisper wrote a complete transcript and then exited with an
                // error (a teardown problem of the tool): the transcript is
                // used, the exit code is reported
                milestone($"whisper exited with code {rc} after writing the whole transcript - the transcript is used ({Tail(WithoutTimings(output), 200)})");
            }

            if (!File.Exists(transcript) || new FileInfo(transcript).Length == 0)
            {
                throw new ProcessingException("whisper finished, but produced no transcript");
            }

            WriteTsvFromJson(transcriptBase);
            CollapseRepetitionLoop(transcript);
            return transcript;
        }
        catch
        {
            // Retranscribing an older transcript must not destroy the last good
            // version; a newly started run must not leave an idempotent partial.
            if (previousTranscript is null)
            {
                Provisioner.TryDelete(transcript);
                onOutput?.Invoke("");
            }
            else
            {
                File.WriteAllText(transcript, previousTranscript);
                onOutput?.Invoke(previousTranscript);
            }

            throw;
        }
    }

    /// <summary>
    /// Derives the per-line timing file (<c>&lt;base&gt;.tsv</c>, which the
    /// speaker attribution merges) from whisper's JSON output
    /// (<c>&lt;base&gt;.json</c>); nothing happens when whisper wrote no
    /// usable JSON, in which case the attribution re-transcribes later.
    /// </summary>
    private static void WriteTsvFromJson(string transcriptBase)
    {
        var jsonPath = transcriptBase + ".json";
        if (!File.Exists(jsonPath))
        {
            return;
        }

        try
        {
            File.WriteAllText(transcriptBase + ".tsv", Diarization.TsvFromJson(File.ReadAllText(jsonPath)));
        }
        catch (System.Text.Json.JsonException)
        {
            // a corrupt JSON must not fail the transcription; without the TSV
            // the speaker attribution simply re-transcribes
        }
    }

    /// <summary>
    /// Collapses repetition loops in a finished transcript file in place (see
    /// <see cref="DeduplicateRepeatedLines"/>); nothing happens when the
    /// transcript has no loop.
    /// </summary>
    private static void CollapseRepetitionLoop(string transcript)
    {
        var text = File.ReadAllText(transcript);
        var cleaned = DeduplicateRepeatedLines(text);
        if (!string.Equals(cleaned, text, StringComparison.Ordinal))
        {
            File.WriteAllText(transcript, cleaned);
        }
    }

    /// <summary>Up to the last <paramref name="maxChars"/> characters of a process output (for error messages).</summary>
    public static string Tail(string output, int maxChars = 500)
    {
        var text = output.Trim();
        return text.Length <= maxChars ? text : "..." + text[^maxChars..];
    }

    /// <summary>
    /// Whether whisper's JSON output (<c>&lt;transcriptBase&gt;.json</c>) is
    /// a complete transcript: it parses and holds at least one segment. A
    /// whisper run that exited with an error after writing it produced
    /// everything the app needs.
    /// </summary>
    public static bool HasTranscriptJson(string transcriptBase)
    {
        var jsonPath = transcriptBase + ".json";
        if (!File.Exists(jsonPath))
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonPath));
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty("transcription", out var segments)
                && segments.ValueKind == System.Text.Json.JsonValueKind.Array
                && segments.GetArrayLength() > 0;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
        catch (IOException)
        {
            // unreadable (open elsewhere): no transcript
            return false;
        }
    }

    /// <summary>
    /// The output without whisper's timing lines (<c>whisper_print_timings:
    /// ...</c>): they end every whisper run, successful or not, and would
    /// fill the tail of an error message that is meant to show the error.
    /// </summary>
    public static string WithoutTimings(string output)
    {
        var lines = output.Split('\n').Where(line => !line.TrimStart().StartsWith("whisper_print_timings:", StringComparison.Ordinal));
        return string.Join('\n', lines);
    }
}
