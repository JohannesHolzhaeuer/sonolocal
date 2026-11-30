using System.Globalization;
using System.Text;

namespace Transcribe.Core;

/// <summary>One speaker segment of a diarization (times in seconds).</summary>
public sealed record SpeakerSegment(string Speaker, double Start, double End);

/// <summary>One whisper transcript line with its time range (from the TSV output).</summary>
public sealed record TranscriptLine(double Start, double End, string Text);

/// <summary>
/// Speaker attribution: runs the pyannote speaker-diarization pipeline
/// (see <see cref="PyannoteToolchain"/>) on a recording and merges its RTTM
/// output with the whisper transcript (TSV, with per-line times) so every
/// line is labeled with the speaker that talked then. The merge is pure data
/// (unit-testable); the HF token is passed through the environment, never the
/// command line.
/// </summary>
public static class Diarization
{
    /// <summary>The pinned pyannote pipeline (language-agnostic; models are HF-gated).</summary>
    public const string ModelId = "pyannote/speaker-diarization-community-1";

    /// <summary>Per-recording sidecar file with the raw diarization (RTTM).</summary>
    public const string RtFile = "speakers.rttm";

    /// <summary>The RTTM placeholder for an unused field.</summary>
    private const string NaField = "<NA>";

    /// <summary>
    /// How long one diarization may take: on a CPU the pipeline is roughly a
    /// few times real time, so a long recording can need an hour.
    /// </summary>
    public const int TimeoutMs = 4 * 60 * 60 * 1000;

    /// <summary>The per-recording RTTM sidecar path, next to the audio.</summary>
    public static string RtFileFor(string recordingsDir, string recordingId) =>
        Path.Combine(Plaud.RecordingDir(recordingsDir, recordingId), RtFile);

    /// <summary>
    /// The Python driver that loads the pipeline and writes the RTTM; written
    /// into the tool directory at provisioning time. <c>argv</c> carries only
    /// the audio and the RTTM path; the HF token and the model cache location
    /// come from the environment (see <see cref="Environment"/>).
    /// </summary>
    public const string DriverScript =
        "import os\n" +
        "import sys\n" +
        "\n" +
        "audio, rttm = sys.argv[1], sys.argv[2]\n" +
        "\n" +
        "# pyannote 4.x reads audio *paths* through torchcodec, whose Windows wheels\n" +
        "# need FFmpeg DLLs of one exact major version - the app's self-provisioned\n" +
        "# ffmpeg is a moving target, so the driver decodes the audio itself (soundfile\n" +
        "# bundles libsndfile) and hands the pipeline a waveform dict instead.\n" +
        "import soundfile\n" +
        "import torch\n" +
        "\n" +
        "frames, sample_rate = soundfile.read(audio, dtype=\"float32\", always_2d=True)\n" +
        "waveform = torch.from_numpy(frames.T)  # (channel, time)\n" +
        "if waveform.shape[0] > 1:\n" +
        "    waveform = waveform.mean(dim=0, keepdim=True)\n" +
        "if sample_rate != 16000:\n" +
        "    import torchaudio\n" +
        "    waveform = torchaudio.transforms.Resample(sample_rate, 16000)(waveform)\n" +
        "    sample_rate = 16000\n" +
        "\n" +
        "from pyannote.audio import Pipeline\n" +
        "\n" +
        "pipeline = Pipeline.from_pretrained(\n" +
        $"    \"{ModelId}\",\n" +
        "    token=os.environ[\"HF_TOKEN\"],\n" +
        ")\n" +
        "output = pipeline({\"waveform\": waveform, \"sample_rate\": sample_rate})\n" +
        "# pyannote 4.x wraps the Annotation in a DiarizationOutput; 3.x returns it directly\n" +
        "annotation = getattr(output, \"speaker_diarization\", output)\n" +
        "with open(rttm, \"w\", encoding=\"utf-8\") as f:\n" +
        "    annotation.write_rttm(f)\n";

    /// <summary>The driver command line for one diarization run.</summary>
    public static string[] BuildCommand(string python, string script, string audio, string rttm) =>
        [python, script, audio, rttm];

    /// <summary>
    /// Environment for a diarization run: the Hugging Face token (the models
    /// are gated), the model cache inside the tool directory (no system
    /// <c>~/.cache</c>), and pyannote's telemetry disabled (local-only).
    /// </summary>
    public static IDictionary<string, string> Environment(string baseDir, string hfToken) => new Dictionary<string, string>
    {
        ["HF_TOKEN"] = hfToken,
        ["HF_HOME"] = Path.Combine(baseDir, "tools", "pyannote", "hf-cache"),
        ["PYANNOTE_METRICS_ENABLED"] = "0",
    };

    /// <summary>
    /// Runs the pyannote driver for one recording and returns the exit code and
    /// the combined output. The plain runner has no cancellation token, so a
    /// cancellable run goes through the streaming seam (which forwards the token
    /// to the process).
    /// </summary>
    public static (int ReturnCode, string Output) Run(
        string python,
        string script,
        string audio,
        string rttm,
        string baseDir,
        string hfToken,
        SystemDetector.Runner runner,
        ProcessRunner.StreamingRunner? streaming = null,
        CancellationToken cancellationToken = default)
    {
        var command = BuildCommand(python, script, audio, rttm);
        if (cancellationToken.CanBeCanceled)
        {
            var (rc, stdout, stderr) = (streaming ?? ProcessRunner.DefaultStreamingRunner("pyannote"))(
                command, TimeoutMs, onStdoutLine: null, onStderrLine: null, cancellationToken);
            return (rc, stdout + "\n" + stderr);
        }

        return runner(command, Environment(baseDir, hfToken), TimeoutMs);
    }

    /// <summary>
    /// Parses RTTM lines: <c>SPEAKER &lt;file&gt; &lt;channel&gt; &lt;start&gt;
    /// &lt;duration&gt; [...]</c> - the first field must be the <c>SPEAKER</c>
    /// type, and the speaker id is the first non-<c>&lt;NA&gt;</c> field after
    /// the duration (its position varies by writer: the NIST minimal form puts
    /// it at index 6, pyannote's ten-field lines at index 7). Comment lines
    /// (<c>#</c>), other RTTM types, lines without a speaker id and malformed
    /// lines are skipped.
    /// </summary>
    public static IReadOnlyList<SpeakerSegment> ParseRttm(string text)
    {
        var result = new List<SpeakerSegment>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#', StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split(' ');
            if (parts.Length < 7 || !string.Equals(parts[0], "SPEAKER", StringComparison.Ordinal))
            {
                continue;
            }

            if (double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var start) is false
                || double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) is false
                || start < 0 || duration < 0)
            {
                continue;
            }

            string? speaker = null;
            for (var i = 6; i < parts.Length; i++)
            {
                if (!string.Equals(parts[i], NaField, StringComparison.Ordinal))
                {
                    speaker = parts[i];
                    break;
                }
            }

            if (speaker is null)
            {
                continue;
            }

            result.Add(new SpeakerSegment(speaker, start, start + duration));
        }

        return result;
    }

    /// <summary>
    /// Parses whisper's TSV output (header <c>start end speaker text</c>);
    /// the text is everything after the third tab (it may itself contain
    /// tabs). The header and malformed lines are skipped.
    /// </summary>
    public static IReadOnlyList<TranscriptLine> ParseTsv(string text)
    {
        var result = new List<TranscriptLine>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split('\t');
            if (parts.Length < 4
                || double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var start) is false
                || double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var end) is false
                || start < 0 || end < start)
            {
                continue; // the header line ("start ...") and any malformed line
            }

            result.Add(new TranscriptLine(start, end, string.Join("\t", parts[3..])));
        }

        return result;
    }

    /// <summary>
    /// Derives the per-line timing TSV (the format of <see cref="ParseTsv"/>)
    /// from whisper's JSON output: one row per entry of <c>transcription</c>,
    /// the times from its <c>offsets</c> (milliseconds), the speaker column
    /// empty (whisper assigns no speakers). The text is left-aligned -
    /// whisper's text writer drops the leading space of each segment. Entries
    /// without numeric offsets are skipped; malformed JSON throws. Repetition
    /// loops (runs of <see cref="Transcriber.RepeatedLineThreshold"/> or more
    /// identical lines) are collapsed the same way the transcript text is, so
    /// a labeled transcript does not resurrect the loop.
    /// </summary>
    public static string TsvFromJson(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("transcription", out var transcription) is false
            || transcription.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return "start\tend\tspeaker\ttext\n";
        }

        var rows = new List<(string Start, string End, string Text)>();
        foreach (var entry in transcription.EnumerateArray())
        {
            if (entry.ValueKind != System.Text.Json.JsonValueKind.Object
                || entry.TryGetProperty("offsets", out var offsets) is false
                || offsets.ValueKind != System.Text.Json.JsonValueKind.Object
                || offsets.TryGetProperty("from", out var from) is false
                || offsets.TryGetProperty("to", out var to) is false
                || from.ValueKind != System.Text.Json.JsonValueKind.Number
                || to.ValueKind != System.Text.Json.JsonValueKind.Number)
            {
                continue;
            }

            // GetString() is never null once ValueKind is String
            var text = entry.TryGetProperty("text", out var textElement) && textElement.ValueKind == System.Text.Json.JsonValueKind.String
                ? textElement.GetString()!.TrimStart()
                : "";
            rows.Add((
                (from.GetDouble() / 1000.0).ToString("0.000", CultureInfo.InvariantCulture),
                (to.GetDouble() / 1000.0).ToString("0.000", CultureInfo.InvariantCulture),
                text));
        }

        // collapse repetition loops (same semantics as the transcript text)
        var builder = new StringBuilder("start\tend\tspeaker\ttext\n");
        for (var start = 0; start < rows.Count;)
        {
            var end = start + 1;
            while (end < rows.Count && SameText(rows[end].Text, rows[start].Text))
            {
                end++;
            }

            if (end - start < Transcriber.RepeatedLineThreshold)
            {
                for (var i = start; i < end; i++)
                {
                    AppendRow(builder, rows[i]);
                }
            }
            else
            {
                AppendRow(builder, rows[start]);
            }

            start = end;
        }

        return builder.ToString();
    }

    private static void AppendRow(StringBuilder builder, (string Start, string End, string Text) row) =>
        builder
            .Append(row.Start)
            .Append('\t')
            .Append(row.End)
            .Append("\t\t")
            .Append(row.Text)
            .Append('\n');

    /// <summary>Whether two transcript lines are the same line (ignoring case and surrounding whitespace).</summary>
    private static bool SameText(string a, string b) =>
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private const string SpeakerIdMarker = "SPEAKER_";

    /// <summary>
    /// The display label for a diarization speaker id: <c>SPEAKER_00</c> is
    /// <c>Speaker 1</c> (the ids are assigned in order of appearance, so the
    /// numbers read chronologically). An id without a numeric suffix is used
    /// as-is.
    /// </summary>
    public static string LabelFor(string speakerId) => LabelFor(speakerId, null);

    /// <summary>
    /// The display label for a diarization speaker id, using the user-chosen
    /// <paramref name="names"/> (keyed by the raw speaker id) when one is
    /// saved; blank names fall back to the default label.
    /// </summary>
    public static string LabelFor(string speakerId, IReadOnlyDictionary<string, string>? names)
    {
        if (names is not null
            && names.TryGetValue(speakerId, out var name)
            && !string.IsNullOrWhiteSpace(name))
        {
            return name.Trim();
        }

        var id = speakerId.Trim();
        if (id.StartsWith(SpeakerIdMarker, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(id[SpeakerIdMarker.Length..].TrimStart('_'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            && n >= 0)
        {
            return $"Speaker {n + 1}";
        }

        return id;
    }

    /// <summary>
    /// The distinct speaker ids of a diarization, ordered by their numeric
    /// suffix (so <c>SPEAKER_10</c> sorts after <c>SPEAKER_2</c>), ties by
    /// the id itself.
    /// </summary>
    public static IReadOnlyList<string> OrderedSpeakers(IReadOnlyList<SpeakerSegment> segments)
    {
        var ids = new HashSet<string>(segments.Select(s => s.Speaker), StringComparer.Ordinal);
        return ids
            .OrderBy(id => id.StartsWith(SpeakerIdMarker, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(id[SpeakerIdMarker.Length..].TrimStart('_'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                ? n
                : int.MaxValue)
            .ThenBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Attributes every transcript line to the speaker that talked then: the
    /// speaker whose segments overlap the line the most wins (ties go to the
    /// lower speaker number); a line without any overlap keeps the previous
    /// line's speaker. Empty lines stay empty (whisper writes one per silent
    /// stretch). Returns one <c>(speaker id, text)</c> pair per input line;
    /// the speaker id is <see langword="null"/> for empty lines and when the
    /// diarization has no speakers at all.
    /// </summary>
    public static IReadOnlyList<(string? Speaker, string Text)> AttributeLineSpeakers(
        IReadOnlyList<TranscriptLine> lines,
        IReadOnlyList<SpeakerSegment> segments)
    {
        var speakers = OrderedSpeakers(segments);
        var result = new List<(string?, string)>(lines.Count);
        string? current = null;
        foreach (var line in lines)
        {
            if (line.Text.Trim().Length == 0)
            {
                result.Add((null, line.Text));
                continue;
            }

            string? best = null;
            var bestOverlap = 0.0;
            foreach (var speaker in speakers)
            {
                var overlap = segments
                    .Where(s => s.Speaker == speaker)
                    .Sum(s => Math.Max(0.0, Math.Min(s.End, line.End) - Math.Max(s.Start, line.Start)));
                if (overlap > bestOverlap)
                {
                    bestOverlap = overlap;
                    best = speaker;
                }
            }

            best ??= current ?? (speakers.Count > 0 ? speakers[0] : null); // inherit, or the first speaker at all
            current = best;
            result.Add((best, line.Text));
        }

        return result;
    }

    /// <summary>
    /// Labels every transcript line with the speaker that talked then (see
    /// <see cref="AttributeLineSpeakers"/>); a saved <paramref name="names"/>
    /// entry (keyed by the raw speaker id) is used as the label instead of
    /// "Speaker N". Returns the labeled lines, one per input line.
    /// </summary>
    public static IReadOnlyList<string> AttributeLines(
        IReadOnlyList<TranscriptLine> lines,
        IReadOnlyList<SpeakerSegment> segments,
        IReadOnlyDictionary<string, string>? names = null)
    {
        return AttributeLineSpeakers(lines, segments)
            .Select(l => l.Speaker is null ? l.Text : $"{LabelFor(l.Speaker, names)}: {l.Text}")
            .ToList();
    }

    /// <summary>
    /// The full labeled transcript for one recording: the TSV lines are
    /// collapsed first (whisper's repetition loops - see
    /// <see cref="Transcriber.DeduplicateRepeatedLines"/> - would otherwise
    /// be reintroduced from the TSV), then attributed (with the saved
    /// <paramref name="names"/>, when given).
    /// </summary>
    public static string AttributeTranscript(
        IReadOnlyList<TranscriptLine> lines,
        IReadOnlyList<SpeakerSegment> segments,
        IReadOnlyDictionary<string, string>? names = null)
    {
        var attributed = AttributeLines(CollapseLoopLines(lines), segments, names);
        return string.Join("\n", attributed) + "\n";
    }

    /// <summary>
    /// One speaker of a recording for the naming UI: the raw id, the default
    /// display label, the total speaking time (from the RTTM) and up to three
    /// of the speaker's longest transcript lines (in their original order),
    /// so the user can recognize who is who.
    /// </summary>
    public sealed record SpeakerProfile(
        string SpeakerId,
        string Label,
        double TotalSeconds,
        IReadOnlyList<string> SampleLines);

    /// <summary>
    /// Profiles the speakers of one recording for the naming UI: per speaker
    /// id (in display order) the total speaking time and up to three of the
    /// speaker's longest attributed transcript lines.
    /// </summary>
    public static IReadOnlyList<SpeakerProfile> SpeakerProfiles(
        IReadOnlyList<TranscriptLine> lines,
        IReadOnlyList<SpeakerSegment> segments)
    {
        var speakers = OrderedSpeakers(segments);
        var perSpeaker = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (speaker, text) in AttributeLineSpeakers(lines, segments))
        {
            var trimmed = text.Trim();
            if (speaker is null || trimmed.Length == 0)
            {
                continue;
            }

            if (perSpeaker.TryGetValue(speaker, out var collected))
            {
                collected.Add(trimmed);
            }
            else
            {
                perSpeaker[speaker] = [trimmed];
            }
        }

        return speakers
            .Select(id => new SpeakerProfile(
                id,
                LabelFor(id),
                segments.Where(s => s.Speaker == id).Sum(s => s.End - s.Start),
                (perSpeaker.TryGetValue(id, out var ofSpeaker) ? ofSpeaker : [])
                    .Select((text, index) => (Text: text, Index: index))
                    .OrderByDescending(t => t.Text.Length)
                    .ThenBy(t => t.Index)
                    .Take(3)
                    .OrderBy(t => t.Index)
                    .Select(t => t.Text)
                    .ToList()))
            .ToList();
    }

    /// <summary>
    /// Collapses whisper's repetition loops in parsed transcript lines: a run
    /// of <see cref="Transcriber.RepeatedLineThreshold"/> or more consecutive
    /// lines with the same text (case- and whitespace-insensitive) is reduced
    /// to its first line.
    /// </summary>
    public static IReadOnlyList<TranscriptLine> CollapseLoopLines(IReadOnlyList<TranscriptLine> lines)
    {
        var result = new List<TranscriptLine>(lines.Count);
        for (var start = 0; start < lines.Count;)
        {
            var end = start + 1;
            while (end < lines.Count
                && string.Equals(
                    lines[end].Text.Trim(), lines[start].Text.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                end++;
            }

            result.Add(lines[start]);
            if (end - start < Transcriber.RepeatedLineThreshold)
            {
                for (var i = start + 1; i < end; i++)
                {
                    result.Add(lines[i]);
                }
            }

            start = end;
        }

        return result;
    }
}
