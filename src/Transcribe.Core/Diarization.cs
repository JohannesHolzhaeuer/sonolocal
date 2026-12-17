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

    /// <summary>Validates an ONNX Runtime compute device.</summary>
    public static string ValidateDevice(string device) =>
        device is "cpu" or "cuda" or "directml"
            ? device
            : throw new ArgumentException($"unknown pyannote device '{device}'", nameof(device));

    /// <summary>Picks CUDA for NVIDIA, DirectML for Windows AMD/Intel GPUs, then CPU.</summary>
    public static string PickDevice(SystemInfo? system) =>
        system?.HasGpu == true ? "cuda"
        : system is { OsName: "windows" } && (system.HasAmdGpu || system.HasIntelGpu) ? "directml"
        : "cpu";

    /// <summary>The model used by every ONNX provider.</summary>
    public static string ModelIdFor(string device)
    {
        ValidateDevice(device);
        return ModelId;
    }

    /// <summary>The per-recording RTTM sidecar path, next to the audio.</summary>
    public static string RtFileFor(string recordingsDir, string recordingId) =>
        Path.Combine(Recordings.RecordingDir(recordingsDir, recordingId), RtFile);

    /// <summary>
    /// The Python driver that loads the pipeline and writes the RTTM; written
    /// into the tool directory at provisioning time. <c>argv</c> carries only
    /// the audio and the RTTM path; the HF token and the model cache location
    /// come from the environment (see <see cref="Environment"/>).
    /// </summary>
    public const string DriverScript =
        "import io\n" +
        "import os\n" +
        "import sys\n" +
        "\n" +
        "import av\n" +
        "import numpy as np\n" +
        "import onnxruntime as ort\n" +
        "from huggingface_hub import hf_hub_download\n" +
        "from pyannote_onnx_community import ONNXSpeakerDiarization\n" +
        "\n" +
        "audio, rttm = sys.argv[1], sys.argv[2]\n" +
        "requested_device = os.environ.get(\"PYANNOTE_DEVICE\", \"cpu\")\n" +
        "embedding_counter = None  # the run's embedding pass counter (create_pipeline sets it)\n" +
        "\n" +
        "def model_path(repo):\n" +
        "    return hf_hub_download(repo_id=repo, filename=\"onnx/model.onnx\")\n" +
        "\n" +
        "def load_audio(path):\n" +
        "    # Keep decoding local: pyannote_onnx_community.audio passes the removed\n" +
        "    # an obsolete keyword to av.open (PyAV 19), so use the compatible call.\n" +
        "    resampler = av.audio.resampler.AudioResampler(format=\"s16\", layout=\"mono\", rate=16000)\n" +
        "    raw = io.BytesIO()\n" +
        "    with av.open(path, mode=\"r\") as container:\n" +
        "        for frame in container.decode(audio=0):\n" +
        "            frame.pts = None\n" +
        "            for resampled in resampler.resample(frame):\n" +
        "                raw.write(resampled.to_ndarray().tobytes())\n" +
        "        for resampled in resampler.resample(None):\n" +
        "            raw.write(resampled.to_ndarray().tobytes())\n" +
        "    return np.frombuffer(raw.getbuffer(), dtype=np.int16).astype(np.float32) / 32768.0\n" +
        "\n" +
        "def create_pipeline(device):\n" +
        "    provider = \"CPUExecutionProvider\"\n" +
        "    if device == \"cuda\":\n" +
        "        ort.preload_dlls(directory=\"\")  # NVIDIA packages from the venv, never torch\n" +
        "        provider = \"CUDAExecutionProvider\"\n" +
        "    elif device == \"directml\":\n" +
        "        provider = \"DmlExecutionProvider\"\n" +
        "\n" +
        "    options = ort.SessionOptions()\n" +
        "    if device == \"directml\":\n" +
        "        options.enable_mem_pattern = False\n" +
        "        options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL\n" +
        "    providers = [provider] if device == \"cpu\" else [provider, \"CPUExecutionProvider\"]\n" +
        "    segmentation = ort.InferenceSession(\n" +
        "        model_path(\"onnx-community/pyannote-segmentation-3.0\"), options, providers=providers)\n" +
        "    embedding = ort.InferenceSession(\n" +
        "        model_path(\"onnx-community/wespeaker-voxceleb-resnet34-LM\"), options, providers=providers)\n" +
        "    if device != \"cpu\" and segmentation.get_providers()[0] != provider:\n" +
        "        raise RuntimeError(f\"ONNX Runtime could not enable {provider}\")\n" +
        "    global embedding_counter\n" +
        "    embedding_counter = EmbeddingCounter(embedding)\n" +
        "    return ONNXSpeakerDiarization(seg_session=segmentation, emb_session=embedding_counter, providers=[provider])\n" +
        "\n" +
        "class EmbeddingCounter:\n" +
        "    # The embedding pass runs once per (chunk, speaker) mask - the longest\n" +
        "    # stage. It counts its passes against the mask count (set once the\n" +
        "    # segmentation is done) and prints the progress for the app (see\n" +
        "    # Diarization.ParseEmbeddingProgress): 'pyannote embedding: done/total'.\n" +
        "    def __init__(self, session):\n" +
        "        self.session = session\n" +
        "        self.total = 0\n" +
        "        self.done = 0\n" +
        "        self.every = 1\n" +
        "\n" +
        "    def set_total(self, chunks):\n" +
        "        try:\n" +
        "            from pyannote_onnx_community._pipeline import binarize_per_chunk, _ONSET, _OFFSET\n" +
        "            masks = binarize_per_chunk(chunks, onset=_ONSET, offset=_OFFSET)\n" +
        "            self.total = max(1, len(masks))\n" +
        "            self.every = max(1, self.total // 100)\n" +
        "        except Exception:\n" +
        "            self.total = 0  # no mask count: no progress inside the stage\n" +
        "\n" +
        "    def run(self, *args, **kwargs):\n" +
        "        result = self.session.run(*args, **kwargs)\n" +
        "        if self.total:\n" +
        "            self.done += 1\n" +
        "            if self.done % self.every == 0 or self.done >= self.total:\n" +
        "                print(f'pyannote embedding: {self.done}/{self.total}', file=sys.stderr, flush=True)\n" +
        "        return result\n" +
        "\n" +
        "    def __getattr__(self, name):\n" +
        "        return getattr(self.session, name)\n" +
        "\n" +
        "def stage_hook(step, artifact=None):\n" +
        "    # the pipeline calls this at every stage boundary; the app maps the\n" +
        "    # stages to the progress bar (see Diarization.ProgressFor)\n" +
        "    print(f\"pyannote stage: {step}\", file=sys.stderr, flush=True)\n" +
        "    if step == \"segmentation\" and artifact is not None and embedding_counter is not None:\n" +
        "        embedding_counter.set_total(artifact)\n" +
        "\n" +
        "try:\n" +
        "    pipeline = create_pipeline(requested_device)\n" +
        "    waveform = load_audio(audio)\n" +
        "    # an optional speaker count keeps the clustering from merging similar\n" +
        "    # voices into one speaker (the app passes it when the user set one)\n" +
        "    requested_speakers = os.environ.get(\"PYANNOTE_NUM_SPEAKERS\", \"\").strip()\n" +
        "    if requested_speakers:\n" +
        "        output = pipeline(waveform, num_speakers=int(requested_speakers), hook=stage_hook)\n" +
        "    else:\n" +
        "        output = pipeline(waveform, hook=stage_hook)\n" +
        "    print(f\"pyannote device: {requested_device}\", file=sys.stderr, flush=True)\n" +
        "except Exception as exc:\n" +
        "    if requested_device == \"cpu\":\n" +
        "        raise\n" +
        "    print(f\"pyannote {requested_device} failed ({exc}); retrying on CPU\", file=sys.stderr, flush=True)\n" +
        "    pipeline = create_pipeline(\"cpu\")\n" +
        "    if requested_speakers:\n" +
        "        output = pipeline(waveform, num_speakers=int(requested_speakers), hook=stage_hook)\n" +
        "    else:\n" +
        "        output = pipeline(waveform, hook=stage_hook)\n" +
        "    print(\"pyannote device: cpu (fallback)\", file=sys.stderr, flush=True)\n" +
        "with open(rttm, \"w\", encoding=\"utf-8\") as f:\n" +
        "    output.speaker_diarization.write_rttm(f)\n";

    /// <summary>The driver command line for one diarization run.</summary>
    public static string[] BuildCommand(string python, string script, string audio, string rttm) =>
        [python, script, audio, rttm];

    /// <summary>
    /// Environment for a diarization run: the Hugging Face token (the models
    /// are gated), the model cache inside the tool directory (no system
    /// <c>~/.cache</c>), pyannote's telemetry disabled (local-only) and the
    /// optional speaker count the clustering must produce
    /// (<paramref name="numSpeakers"/>, <see langword="null"/> = let
    /// pyannote guess).
    /// </summary>
    public static IDictionary<string, string> Environment(
        string baseDir, string hfToken, string device = "cpu", int? numSpeakers = null)
    {
        var environment = new Dictionary<string, string>
        {
            ["HF_TOKEN"] = hfToken,
            ["HF_HOME"] = Path.Combine(baseDir, "tools", "pyannote", "hf-cache"),
            ["PYANNOTE_METRICS_ENABLED"] = "0",
            ["PYANNOTE_DEVICE"] = ValidateDevice(device),
        };
        if (numSpeakers is { } speakers)
        {
            environment["PYANNOTE_NUM_SPEAKERS"] = speakers.ToString(CultureInfo.InvariantCulture);
        }

        return environment;
    }

    /// <summary>
    /// The expected number of speakers for a diarization (1 to
    /// <see cref="MaxSpeakers"/>), or <see langword="null"/> when unset.
    /// </summary>
    public const int MaxSpeakers = 16;

    /// <summary>Validates an optional speaker count (1 to <see cref="MaxSpeakers"/>).</summary>
    public static int? ValidateNumSpeakers(int? numSpeakers) =>
        numSpeakers is null || numSpeakers is >= 1 and <= MaxSpeakers
            ? numSpeakers
            : throw new ArgumentException($"the speaker count must be between 1 and {MaxSpeakers}", nameof(numSpeakers));

    /// <summary>
    /// Makes sure the driver script at <paramref name="scriptPath"/> is the
    /// current one: a script written by an earlier app version (before the
    /// speaker count hint) is rewritten in place, so an existing installation
    /// needs no new provisioning. Returns true when the script was rewritten.
    /// </summary>
    public static bool EnsureDriver(string scriptPath)
    {
        if (File.Exists(scriptPath) && File.ReadAllText(scriptPath) == DriverScript)
        {
            return false;
        }

        File.WriteAllText(scriptPath, DriverScript);
        return true;
    }

    /// <summary>What the pyannote driver prints on stderr at every stage boundary.</summary>
    public const string StageMarker = "pyannote stage: ";

    /// <summary>What the pyannote driver prints on stderr while the embedding passes run.</summary>
    public const string EmbeddingMarker = "pyannote embedding: ";

    /// <summary>The embedding passes made so far and the total expected (one per chunk and speaker mask).</summary>
    public readonly record struct EmbeddingProgress(int Done, int Total);

    /// <summary>
    /// The embedding pass count a driver stderr line reports ("pyannote
    /// embedding: 12/1500"); <see langword="null"/> when it is not such a
    /// line or malformed (no two counts, a done count below one, a total
    /// below the done count).
    /// </summary>
    public static EmbeddingProgress? ParseEmbeddingProgress(string line)
    {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith(EmbeddingMarker, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = trimmed[EmbeddingMarker.Length..].Split('/');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var done)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)
            && done > 0 && total >= done
            ? new EmbeddingProgress(done, total)
            : null;
    }

    /// <summary>The progress after a diarization stage finished, and the stage that starts then.</summary>
    public sealed record StageProgress(double Percent, string? Next);

    // The pipeline reports its stage boundaries; the two ONNX passes
    // (segmentation, embeddings) dominate the run time, so they get most of the
    // range. The percentages are what the bar shows once a stage is done.
    private static readonly Dictionary<string, StageProgress> Stages = new(StringComparer.Ordinal)
    {
        ["segmentation"] = new(45, "computing speaker embeddings ..."),
        ["embeddings"] = new(90, "clustering speakers ..."),
        ["clustering"] = new(95, "building the speaker timeline ..."),
        ["diarization"] = new(100, null),
    };

    /// <summary>The stage a driver stderr line reports (<see langword="null"/> when it is not a stage line).</summary>
    public static string? ParseStage(string line)
    {
        var trimmed = line.Trim();
        return trimmed.StartsWith(StageMarker, StringComparison.Ordinal)
            ? trimmed[StageMarker.Length..].Trim()
            : null;
    }

    /// <summary>The progress a finished stage stands for (<see langword="null"/> for an unknown stage).</summary>
    public static StageProgress? ProgressFor(string stage) =>
        Stages.TryGetValue(stage, out var progress) ? progress : null;

    /// <summary>
    /// Runs the pyannote driver for one recording and returns the exit code and
    /// the combined output. The plain runner has no cancellation token, so a
    /// cancellable run goes through the streaming seam (which forwards the token
    /// to the process). <paramref name="onProgress"/> receives the progress of
    /// every stage the driver reports; a listener forces the streaming seam too
    /// (the plain runner discards the lines the stages arrive on).
    /// </summary>
    public static (int ReturnCode, string Output) Run(
        string python,
        string script,
        string audio,
        string rttm,
        string baseDir,
        string hfToken,
        SystemDetector.Runner runner,
        string device = "cpu",
        ProcessRunner.StreamingRunner? streaming = null,
        int? numSpeakers = null,
        Action<StageProgress>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var command = BuildCommand(python, script, audio, rttm);
        var environment = Environment(baseDir, hfToken, device, numSpeakers);
        if (cancellationToken.CanBeCanceled || onProgress is not null)
        {
            void OnStderrLine(string line)
            {
                if (ParseEmbeddingProgress(line) is { } embedding)
                {
                    // the embedding passes move the bar from the segmentation's
                    // end to the embedding stage's end (no new status text)
                    var from = Stages["segmentation"].Percent;
                    var to = Stages["embeddings"].Percent;
                    onProgress?.Invoke(new StageProgress(from + (to - from) * embedding.Done / embedding.Total, null));
                }
                else if (ParseStage(line) is { } stage && ProgressFor(stage) is { } progress)
                {
                    onProgress?.Invoke(progress);
                }
            }

            var (rc, stdout, stderr) = (streaming ?? ProcessRunner.DefaultStreamingRunner("pyannote", environment))(
                command, TimeoutMs, onStdoutLine: null, onStderrLine: OnStderrLine, cancellationToken);
            return (rc, stdout + "\n" + stderr);
        }

        return runner(command, environment, TimeoutMs);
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

        // collapse repetition loops (same semantics as the transcript text,
        // including alternating loops)
        var texts = rows.Select(r => r.Text).ToList();
        var builder = new StringBuilder("start\tend\tspeaker\ttext\n");
        for (var start = 0; start < rows.Count;)
        {
            var run = Transcriber.LoopRunLength(texts, start, out var cycle);
            var kept = run > 0 ? cycle : 1; // a loop keeps one cycle, other rows stay
            for (var i = start; i < start + kept; i++)
            {
                AppendRow(builder, rows[i]);
            }

            start += run > 0 ? run : 1;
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

    /// <summary>A transcript line for the naming UI, with its audio time range.</summary>
    public sealed record SpeakerSample(string Text, double Start, double End);

    /// <summary>
    /// The sample text of a speaker that got no transcript line (its turns lie
    /// within other speakers' lines): its longest turn is offered for playback
    /// instead, so the speaker can still be heard and named.
    /// </summary>
    public const string NoTextSample = "(no transcribed text - listen to hear this speaker)";

    /// <summary>
    /// One speaker of a recording for the naming UI: the raw id, the default
    /// display label, the total speaking time (from the RTTM) and up to three
    /// of the speaker's longest transcript lines (in their original order),
    /// including the line timestamps used for audio playback.
    /// </summary>
    public sealed record SpeakerProfile(
        string SpeakerId,
        string Label,
        double TotalSeconds,
        IReadOnlyList<string> SampleLines,
        IReadOnlyList<SpeakerSample>? Samples = null);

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
        var perSpeaker = new Dictionary<string, List<TranscriptLine>>(StringComparer.Ordinal);
        var attributed = AttributeLineSpeakers(lines, segments);
        for (var i = 0; i < lines.Count; i++)
        {
            var (speaker, text) = attributed[i];
            var trimmed = text.Trim();
            if (speaker is null || trimmed.Length == 0)
            {
                continue;
            }

            if (perSpeaker.TryGetValue(speaker, out var collected))
            {
                collected.Add(lines[i] with { Text = trimmed });
            }
            else
            {
                perSpeaker[speaker] = [lines[i] with { Text = trimmed }];
            }
        }

        return speakers
            .Select(id =>
            {
                var samples = (perSpeaker.TryGetValue(id, out var ofSpeaker) ? ofSpeaker : [])
                    .Select((line, index) => (Line: line, Index: index))
                    .OrderByDescending(t => t.Line.Text.Length)
                    .ThenBy(t => t.Index)
                    .Take(3)
                    .OrderBy(t => t.Index)
                    .Select(t => new SpeakerSample(t.Line.Text, t.Line.Start, t.Line.End))
                    .ToList();
                if (samples.Count == 0)
                {
                    var turn = segments.Where(s => s.Speaker == id).OrderByDescending(s => s.End - s.Start).First();
                    samples = [new SpeakerSample(NoTextSample, turn.Start, turn.End)];
                }

                return new SpeakerProfile(
                    id,
                    LabelFor(id),
                    segments.Where(s => s.Speaker == id).Sum(s => s.End - s.Start),
                    samples.Select(s => s.Text).ToList(),
                    samples);
            })
            .ToList();
    }

    /// <summary>
    /// Collapses whisper's repetition loops in parsed transcript lines: a run
    /// of <see cref="Transcriber.RepeatedLineThreshold"/> or more repeats of
    /// one cycle - one identical line or a few alternating lines - is reduced
    /// to a single cycle (see <see cref="Transcriber.LoopRunLength"/>).
    /// </summary>
    public static IReadOnlyList<TranscriptLine> CollapseLoopLines(IReadOnlyList<TranscriptLine> lines)
    {
        var texts = lines.Select(l => l.Text).ToList();
        var result = new List<TranscriptLine>(lines.Count);
        for (var start = 0; start < lines.Count;)
        {
            var run = Transcriber.LoopRunLength(texts, start, out var cycle);
            var kept = run > 0 ? cycle : 1; // a loop keeps one cycle, other lines stay
            for (var i = start; i < start + kept; i++)
            {
                result.Add(lines[i]);
            }

            start += run > 0 ? run : 1;
        }

        return result;
    }
}
