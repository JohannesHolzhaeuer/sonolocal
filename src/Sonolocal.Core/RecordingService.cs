namespace Sonolocal.Core;

/// <summary>The output file shown by the processing page's live view.</summary>
public enum LiveOutputKind
{
    Transcript,
    Summary,
}

/// <summary>A full snapshot of one growing output file, safe to replace in the live view.</summary>
public sealed record LiveOutputUpdate(string RecordingId, LiveOutputKind Kind, string Text)
{
    /// <summary>
    /// The number of leading characters of <see cref="Text"/> that are
    /// finished while the file is still being written: the corrected part
    /// of a transcript while the spelling correction runs (the view
    /// highlights it). <see langword="null"/> = nothing is highlighted.
    /// </summary>
    public int? FinishedLength { get; init; }

    /// <summary>
    /// The spelling errors the spelling correction found so far, in the
    /// order of the transcript (<see cref="TranscriptCorrector.Corrections"/>):
    /// <see langword="null"/> = the update reports none (every other step).
    /// </summary>
    public IReadOnlyList<SpellingCorrection>? Corrections { get; init; }
}

/// <summary>
/// A pipeline step of one recording in the order the run executes them
/// (<see cref="RecordingService.ProcessItemsAsync"/>): the optional import
/// of a file still outside the recordings directory, the optional audio
/// enhancement, the transcription, the optional speaker attribution, the
/// optional spelling correction and the summarization.
/// </summary>
public enum ProcessingStep
{
    Import,
    Enhance,
    Transcribe,
    Attribute,
    Correct,
    Summarize,
}

/// <summary>The pipeline step of one recording that is about to run.</summary>
public sealed record ProcessingStepUpdate(string RecordingId, ProcessingStep Step);

/// <summary>
/// A stage of the rendering of the summary card's picture and PDF, which the
/// app's renderer (<see cref="CardImageRenderer"/>) reports while it runs:
/// the progress of the rendering in percent (0..100) and the line naming the
/// stage.
/// </summary>
public readonly record struct CardRenderStage(double Percent, string Text);

/// <summary>
/// Renders the picture (<c>summary.png</c>) and the PDF (<c>summary.pdf</c>)
/// of the summary card from the card file (<c>summary.json</c>): the paths
/// of the card, the picture and the PDF. The stages of the rendering are
/// reported to <paramref name="stage"/> as it goes, and a cancelled <paramref
/// name="cancellationToken"/> ends the rendering with an <see
/// cref="OperationCanceledException"/>.
/// </summary>
public delegate Task CardImageRenderer(string cardPath, string imagePath, string pdfPath, Action<CardRenderStage> stage, CancellationToken cancellationToken);

/// <summary>
/// Drives the recordings workbench. Recordings are local audio: either already
/// present in the recordings directory or still on the machine, where an
/// import moves them into the directory as FLAC (converting non-FLAC sources
/// with ffmpeg). Each recording lands in its own subdirectory of the
/// recordings directory and transcribed with whisper and summarized with
/// llama - locally, nothing leaves the machine. Outputs are written next to
/// the audio. Steps are sequential and idempotent (a step is skipped when
/// its output file already exists), so batch runs can be re-run after an
/// interruption. All model/network/ffmpeg I/O goes through injectable seams
/// (no real network or ffmpeg in tests).
/// </summary>
public sealed class RecordingService
{
    private readonly SystemDetector.Runner _runner;
    private readonly Func<ModelInfo, CancellationToken, Task<string>> _ensureModel;
    private readonly Func<ToolSpec, string> _findTool;
    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly Func<string?> _findFfmpeg;
    private readonly Func<Task<ToolStatus>> _ensureFfmpeg;
    private readonly Func<string, (string Python, string Script)?> _findPyannote;
    private readonly Func<string, Task<ToolStatus>> _ensurePyannote;
    private readonly ProcessRunner.StreamingRunner? _lineStreaming;
    private readonly ProcessRunner.ChunkStreamingRunner _chunkStreaming;
    private readonly Func<ToolSpec, ToolStatus> _checkTool;

    /// <summary>Base directory for tools/models/state (e.g. <c>%APPDATA%\sonolocal</c>).</summary>
    public string BaseDir { get; }

    /// <summary>
    /// Directory the per-recording subdirectories are created in. Settable so
    /// the UI can point an existing service at the recordings directory the
    /// setup wizard just saved.
    /// </summary>
    public string RecordingsDir { get; set; }

    /// <summary>
    /// Root directory for cached models. Settable so the UI can apply the
    /// custom directory saved by environment setup.
    /// </summary>
    public string ModelsDir { get; set; }

    /// <summary>How many threads whisper/llama get (processor count by default).</summary>
    public int Threads { get; }

    /// <summary>Milestone lines for the UI log.</summary>
    public Action<string> Milestone { get; }

    /// <summary>
    /// Progress for the current step - a percentage (0..100) when the step can
    /// measure it (whisper), <see langword="null"/> when it cannot (everything
    /// else: indeterminate). <see langword="null"/> when no one listens.
    /// </summary>
    public Action<double?>? Progress { get; }

    /// <summary>
    /// Verbose tool output lines (ffmpeg, whisper, llama) for the UI log,
    /// prefixed with the tool name. <see langword="null"/> when no one listens.
    /// </summary>
    public Action<string>? LogLine { get; }

    /// <summary>
    /// Full snapshots of the current recording's transcript and summary. Local
    /// whisper updates after every segment; local llama updates while it emits
    /// tokens. <see langword="null"/> when no live view listens.
    /// </summary>
    public Action<LiveOutputUpdate>? LiveOutput { get; }

    /// <summary>
    /// Renders the summary card image (<c>summary.png</c>, see
    /// <see cref="Recordings.SummaryImagePath"/>) and the PDF
    /// (<c>summary.pdf</c>, see <see cref="Recordings.SummaryPdfPath"/>) from
    /// the card file (<c>summary.json</c>) right after a summary produced a
    /// card; its stages are shown as the run's progress. <see langword="null"/>
    /// when nobody renders them. A failure is reported as a milestone and
    /// never fails the summary itself; a cancellation ends the run.
    /// </summary>
    public CardImageRenderer? CardImageRenderer { get; }

    /// <summary>
    /// The pipeline step (<see cref="ProcessingStep"/>) that is about to run
    /// for one recording, reported once before each step starts (after the
    /// recording's import, so a step's id is the recording's), so the UI can
    /// show the output of the current step only. <see langword="null"/> when
    /// no one listens.
    /// </summary>
    public Action<ProcessingStepUpdate>? StepStarted { get; }

    private readonly ProcessRunner.StreamingRunner _streaming;
    private readonly Transcribe2Seams? _transcribe2;

    // Only the callers that created their log line callback (a non-null
    // LogLine) ever invoke this, so the invocation itself cannot miss.
    private void LogTool(string tool, string line) => LogLine!.Invoke($"[{tool}] {line}");

    private void PublishLiveOutput(
        string id, LiveOutputKind kind, string text, int? finishedLength = null,
        IReadOnlyList<SpellingCorrection>? corrections = null) =>
        LiveOutput?.Invoke(new LiveOutputUpdate(id, kind, text) { FinishedLength = finishedLength, Corrections = corrections });

    /// <summary>
    /// The transcript as shown while the spelling correction of <paramref
    /// name="id"/> runs: the corrected text generated so far (<paramref
    /// name="corrected"/>) followed by the not yet corrected remainder of the
    /// <paramref name="input"/>, with the finished part marked for the view.
    /// </summary>
    private void PublishCorrection(string id, string input, string corrected)
    {
        var (text, finished) = TranscriptCorrector.LivePreview(input, corrected);
        var errors = TranscriptCorrector.Corrections(input, corrected, complete: false);
        PublishLiveOutput(id, LiveOutputKind.Transcript, text, finished, errors);
    }

    private void PublishStep(string id, ProcessingStep step) =>
        StepStarted?.Invoke(new ProcessingStepUpdate(id, step));

    private void PublishLiveFile(string id, LiveOutputKind kind, string path)
    {
        if (LiveOutput is not null)
        {
            PublishLiveOutput(id, kind, File.ReadAllText(path));
        }
    }

    private Action<string>? LiveOutputFor(string id, LiveOutputKind kind) =>
        LiveOutput is null ? null : text => PublishLiveOutput(id, kind, text);

    /// <summary>
    /// The injectable seams of a <see cref="RecordingService"/>. Every property
    /// is optional: a <see langword="null"/> property falls back to the real
    /// implementation (the same default the old constructor used).
    /// </summary>
    public sealed record RecordingServiceSeams
    {
        public SystemDetector.Runner? Runner { get; init; }
        public Func<ModelInfo, CancellationToken, Task<string>>? EnsureModel { get; init; }
        public Func<ToolSpec, string>? FindTool { get; init; }
        public Provisioner.DownloadFile? DownloadFile { get; init; }
        public Func<string?>? FindFfmpeg { get; init; }
        public Func<Task<ToolStatus>>? EnsureFfmpeg { get; init; }
        public Func<string, (string Python, string Script)?>? FindPyannote { get; init; }
        public Func<string, Task<ToolStatus>>? EnsurePyannote { get; init; }
        public ProcessRunner.StreamingRunner? WhisperStreaming { get; init; }
        public ProcessRunner.StreamingRunner? LineStreaming { get; init; }
        public ProcessRunner.ChunkStreamingRunner? ChunkStreaming { get; init; }
        public Func<ToolSpec, ToolStatus>? CheckTool { get; init; }

        /// <summary>The seams of the Transcribe 2 engine (<see cref="Transcribe2"/>): its server, HTTP and waits.</summary>
        public Transcribe2Seams? Transcribe2 { get; init; }
    }

    public RecordingService(
        string baseDir,
        string recordingsDir,
        Action<string>? milestone = null,
        Action<double?>? progress = null,
        Action<string>? logLine = null,
        RecordingServiceSeams? seams = null,
        Action<ModelDownloadProgress>? modelDownloadProgress = null,
        Action<LiveOutputUpdate>? liveOutput = null,
        CardImageRenderer? cardImageRenderer = null,
        Action<ProcessingStepUpdate>? stepStarted = null)
    {
        BaseDir = baseDir;
        RecordingsDir = recordingsDir;
        ModelsDir = ModelStore.ModelsRoot(baseDir);
        Threads = Environment.ProcessorCount;
        Milestone = milestone ?? (_ => { });
        Progress = progress;
        LogLine = logLine;
        LiveOutput = liveOutput;
        CardImageRenderer = cardImageRenderer;
        StepStarted = stepStarted;
        _streaming = seams?.WhisperStreaming ?? ProcessRunner.DefaultStreamingRunner("whisper");
        _transcribe2 = seams?.Transcribe2;
        _lineStreaming = seams?.LineStreaming;
        _chunkStreaming = seams?.ChunkStreaming ?? ProcessRunner.DefaultChunkStreamingRunner("llama");
        _checkTool = seams?.CheckTool ?? (spec => new Provisioner(BaseDir).Check(spec));
        _runner = seams?.Runner ?? SystemDetector.DefaultRunner;
        _downloadFile = seams?.DownloadFile ?? Provisioner.DefaultDownloadFile;
        // default: the model store reports its downloads through the same
        // milestone lines and progress displays the run uses
        _ensureModel = seams?.EnsureModel ?? ((model, cancellationToken) => new ModelStore(
            BaseDir, _downloadFile, Milestone, Progress, ModelsDir, modelDownloadProgress)
            .EnsureAsync(model, cancellationToken));
        _findTool = seams?.FindTool ?? (spec => DefaultFindTool(BaseDir, spec));
        _findFfmpeg = seams?.FindFfmpeg ?? DefaultFindFfmpeg;
        _ensureFfmpeg = seams?.EnsureFfmpeg ?? (() => new FfmpegToolchain(BaseDir, milestone: Milestone).EnsureAsync());
        _findPyannote = seams?.FindPyannote ?? (device =>
        {
            var toolchain = new PyannoteToolchain(BaseDir, device: device);
            return toolchain.Check().Ok ? PyannoteToolchain.FindInstalled(BaseDir) : null;
        });
        _ensurePyannote = seams?.EnsurePyannote ?? (device =>
            new PyannoteToolchain(BaseDir, milestone: Milestone, device: device).EnsureAsync());
    }

    /// <summary>Lists the recordings already in the recordings directory.</summary>
    public IReadOnlyList<Recordings.LocalRecording> ListLocal() => Recordings.ListLocal(RecordingsDir);

    /// <summary>
    /// Transcribes one local recording; returns the transcript path. A model
    /// of family <c>transcribe</c> (<see cref="Models.TranscribeModels"/>, the
    /// profile's Transcribe 2 choice) runs through llama-server and uses
    /// neither the whisper prompt nor VAD; any other model is a whisper model
    /// (whisper-cli with the prompt and the VAD settings). With <paramref
    /// name="preferEnhanced"/>, the enhanced copy (the preprocessing output)
    /// is transcribed when it exists.
    /// </summary>
    public async Task<string> TranscribeAsync(
        string id, ModelInfo model, string? initialPrompt = null, string language = "auto",
        VadSettings? vad = null, bool preferEnhanced = false, CancellationToken cancellationToken = default)
    {
        var audio = AudioFor(id, preferEnhanced);
        if (audio is null)
        {
            throw new ProcessingException($"no audio for {id}", "import the audio file first");
        }

        var transcript = Recordings.TranscriptPath(RecordingsDir, id);
        PublishLiveOutput(id, LiveOutputKind.Transcript,
            File.Exists(transcript) ? File.ReadAllText(transcript) : "");
        if (File.Exists(transcript) && new FileInfo(transcript).Length > 0)
        {
            Milestone($"{id}: transcript already exists");
            return transcript;
        }

        Progress?.Invoke(null); // indeterminate while the model loads, then the transcriber reports its percentage
        var baseName = Path.ChangeExtension(transcript, null);
        try
        {
            var localTranscript = await RunTranscriberAsync(
                id, model, initialPrompt, language, vad, audio, baseName, cancellationToken).ConfigureAwait(false);
            PublishLiveFile(id, LiveOutputKind.Transcript, localTranscript);
            return localTranscript;
        }
        catch (OperationCanceledException)
        {
            // an interrupted transcription must not leave a transcript that idempotency would treat as done
            Provisioner.TryDelete(transcript);
            Provisioner.TryDelete(baseName + ".json");
            Provisioner.TryDelete(baseName + ".tsv");
            throw;
        }
    }

    /// <summary>
    /// Runs the recording's speech recognition engine on <paramref
    /// name="audio"/> and writes the transcript files under <paramref
    /// name="transcriptBase"/>: Transcribe 2 for a model of family <c>transcribe</c>
    /// (<see cref="Transcribe2Async"/>, the prompt and the VAD settings do not
    /// apply), whisper for any other model. Returns the transcript path.
    /// </summary>
    private async Task<string> RunTranscriberAsync(
        string id, ModelInfo model, string? initialPrompt, string language, VadSettings? vad,
        string audio, string transcriptBase, CancellationToken cancellationToken)
    {
        Action<int>? onProgress = Progress is { } progress
            ? percent => progress((double)percent)
            : null;
        Action<string>? onOutput = LiveOutputFor(id, LiveOutputKind.Transcript);
        if (model.Family == Transcribe2.Family)
        {
            return await Transcribe2Async(model, audio, transcriptBase, language, onProgress, onOutput, cancellationToken)
                .ConfigureAwait(false);
        }

        var whisper = _findTool(Tools.Whisper);
        var modelPath = await _ensureModel(model, cancellationToken).ConfigureAwait(false);
        string? vadModel = null;
        if (vad is not null)
        {
            // the small Silero model (~864 KB), downloaded once like the other models
            vadModel = await _ensureModel(Models.VadModel, cancellationToken).ConfigureAwait(false);
        }

        return await Task.Run(
            () => Transcriber.Transcribe(whisper, modelPath, audio, transcriptBase, _runner, Milestone, Threads,
                initialPrompt: initialPrompt, onProgress: onProgress,
                onLogLine: LogLine is not null ? line => LogTool("whisper", line) : null,
                streaming: _streaming, language: language, vad: vad, vadModel: vadModel,
                onOutput: onOutput, cancellationToken: cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Transcribes <paramref name="audio"/> with Transcribe 2 (<paramref
    /// name="model"/>, the optional speech recognition engine): makes sure
    /// ffmpeg (the audio decode) and the llama.cpp server are at hand, the
    /// model's decoder and encoder are downloaded, and runs the engine. The
    /// server needs a llama.cpp build that speaks Transcribe 2 (<see
    /// cref="LlamaRuntime.SupportsTranscribe2"/>).
    /// </summary>
    private async Task<string> Transcribe2Async(
        ModelInfo model, string audio, string transcriptBase, string language,
        Action<int>? onProgress, Action<string>? onOutput, CancellationToken cancellationToken)
    {
        var ffmpeg = await EnsureFfmpegAsync().ConfigureAwait(false);
        var llamaServer = FindLlamaServer();
        var decoder = await _ensureModel(model, cancellationToken).ConfigureAwait(false);
        var encoder = Path.Combine(Path.GetDirectoryName(decoder)!, model.AdditionalFiles[0]);
        return await Transcribe2.Transcribe(
            ffmpeg, llamaServer, model.Name, decoder, encoder, audio, transcriptBase,
            Path.Combine(Provisioner.DefaultBuildArea(), "transcribe"), _runner, Milestone, Threads,
            seams: _transcribe2, language: language, onProgress: onProgress,
            onLogLine: LogLine is not null ? line => LogTool("transcribe2", line) : null,
            onOutput: onOutput, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The installed llama.cpp's server (<c>llama-server</c>), which
    /// Transcribe 2 runs through. It ships with every llama.cpp build, but
    /// speaks Transcribe 2 only since <see cref="LlamaRuntime.MinimumTranscribe2Build"/>.
    /// </summary>
    private string FindLlamaServer()
    {
        var version = _checkTool(Tools.Llama).Version;
        var server = Transcribe2.LlamaServerPath(Path.Combine(BaseDir, "tools", Tools.Llama.Name));
        if (server is null || !LlamaRuntime.SupportsTranscribe2(version))
        {
            throw new ProcessingException(
                $"the llama-server of llama.cpp {LlamaRuntime.MinimumTranscribe2Build} or v1.2.0+ is required for Transcribe 2 (installed: {version ?? "unknown"})",
                "update llama.cpp in the settings (the Llama or the Transcribe 2 section)");
        }

        return server;
    }

    /// <summary>
    /// The optional audio preprocessing: improves the recording's audio with
    /// ffmpeg (high-pass + loudness normalization, see
    /// <see cref="AudioEnhanceSettings"/>) into <c>&lt;id&gt;.enhanced.flac</c>,
    /// which the transcription and the speaker attribution then use.
    /// Idempotent: an existing, non-empty enhanced file is kept as is.
    /// Returns the enhanced audio path.
    /// </summary>
    public async Task<string> EnhanceAudioAsync(string id, AudioEnhanceSettings? settings = null, CancellationToken cancellationToken = default)
    {
        var source = Recordings.FindAudio(RecordingsDir, id);
        if (source is null)
        {
            throw new ProcessingException($"no audio for {id}", "import the audio file first");
        }

        var dest = Recordings.EnhancedAudioPath(RecordingsDir, id);
        if (File.Exists(dest) && new FileInfo(dest).Length > 0)
        {
            Milestone($"{id}: enhanced audio already exists");
            return dest;
        }

        Progress?.Invoke(null); // indeterminate while ffmpeg starts, then the converted position over the duration
        var ffmpeg = await EnsureFfmpegAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(
                () => Ffmpeg.Enhance(
                    ffmpeg, source, dest, _runner, Milestone, settings ?? new AudioEnhanceSettings(),
                    onLogLine: LogLine is not null ? line => LogTool("ffmpeg", line) : null,
                    streaming: _lineStreaming,
                    onProgress: Progress is not null ? percent => Progress(percent) : null,
                    cancellationToken: cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Provisioner.TryDelete(dest);
            throw;
        }

        Milestone($"{id}: audio improved");
        return dest;
    }

    /// <summary>
    /// The audio to process for one recording: the enhanced copy (the
    /// preprocessing output) when it is preferred and present, else the
    /// original. <see langword="null"/> when no audio is present at all.
    /// </summary>
    private string? AudioFor(string id, bool preferEnhanced)
    {
        if (preferEnhanced)
        {
            var enhanced = Recordings.EnhancedAudioPath(RecordingsDir, id);
            if (File.Exists(enhanced) && new FileInfo(enhanced).Length > 0)
            {
                return enhanced;
            }
        }

        return Recordings.FindAudio(RecordingsDir, id);
    }

    /// <summary>
    /// Summarizes one transcribed recording with the Llama model and the
    /// optional custom instructions; returns the summary path. The model is
    /// asked for the structured summary card (see <see cref="SummaryCard"/>);
    /// when its output parses as a card, the summary is rendered from it and
    /// the card is kept as <c>summary.json</c> for the HTML and image
    /// renderers, otherwise the plain text is kept as the summary. <paramref
    /// name="summaryLanguage"/> is the language the card is written in (a code
    /// of <see cref="Models.Languages"/>; <see langword="null"/> = the
    /// operating system's language).
    /// </summary>
    public async Task<string> SummarizeAsync(
        string id, ModelInfo model, string? summaryPrompt = null, string? summaryLanguage = null,
        CancellationToken cancellationToken = default)
    {
        var transcript = Recordings.TranscriptPath(RecordingsDir, id);
        if (!File.Exists(transcript))
        {
            throw new ProcessingException($"no transcript for {id}", "transcribe the recording first");
        }

        var outPath = Recordings.SummaryPath(RecordingsDir, id);
        PublishLiveOutput(id, LiveOutputKind.Summary,
            File.Exists(outPath) ? File.ReadAllText(outPath) : "");
        if (File.Exists(outPath) && new FileInfo(outPath).Length > 0
            && await CompleteSummaryAsync(id, outPath, cancellationToken).ConfigureAwait(false))
        {
            return outPath;
        }

        // an existing summary that is not finished (an incomplete card) is
        // summarized again below

        // The card schema (in the summary language) plus the caller's free-form
        // instructions (profile summary prompt).
        var instructions = SummaryCardPrompt.Build(
            summaryPrompt, SummaryCardPrompt.LanguageName(summaryLanguage, System.Globalization.CultureInfo.CurrentUICulture));

        Progress?.Invoke(null); // llama-cli has no usable progress; indeterminate
        var llama = FindLlama(model);
        var modelPath = await _ensureModel(model, cancellationToken).ConfigureAwait(false);
        try
        {
            var localSummary = await Task.Run(
                () => Summarizer.Summarize(llama, modelPath, transcript, outPath, _runner, Milestone, Threads,
                    onLogLine: LogLine is not null ? line => LogTool("llama", line) : null, modelInfo: model,
                    streaming: _lineStreaming, chunkStreaming: _chunkStreaming,
                    onOutput: LiveOutputFor(id, LiveOutputKind.Summary),
                    cancellationToken: cancellationToken, instructions: instructions),
                cancellationToken).ConfigureAwait(false);
            await FinalizeSummaryCardAsync(id, localSummary, cancellationToken).ConfigureAwait(false);
            PublishLiveFile(id, LiveOutputKind.Summary, localSummary);
            return localSummary;
        }
        catch (OperationCanceledException)
        {
            Provisioner.TryDelete(outPath);
            RemoveCardOutputs(id);
            throw;
        }
    }

    /// <summary>
    /// Turns a finished summary into the card outputs: when the generation
    /// parses as a <see cref="SummaryCard"/> (a generation that ran out of
    /// tokens is kept up to its last complete part), the readable summary is
    /// re-rendered from it and the card is kept as <c>summary.json</c> (the
    /// source of the HTML export and the card image), the editable slide
    /// <c>summary.pptx</c> is written from it and <see cref="CardImageRenderer"/>
    /// turns it into <c>summary.png</c> and <c>summary.pdf</c>; otherwise the
    /// plain text stays and stale card outputs from an earlier run are
    /// removed.
    /// </summary>
    private async Task FinalizeSummaryCardAsync(string id, string summaryPath, CancellationToken cancellationToken)
    {
        var cardPath = Recordings.SummaryCardPath(RecordingsDir, id);
        var card = SummaryCardParser.Parse(File.ReadAllText(summaryPath), out var truncated);
        if (card is null)
        {
            RemoveCardOutputs(id);
            return;
        }

        if (truncated)
        {
            Milestone($"{id}: the summary card was cut off - keeping its complete part");
        }

        WriteCardFiles(id, summaryPath, cardPath, card);
        await RenderCardImageAsync(id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the existing summary at <paramref name="summaryPath"/> is
    /// finished, so the summary step is done. A summary whose text is a
    /// complete card (the model's JSON, see <see cref="SummaryCardParser.Parse(string, out bool)"/>)
    /// without its card outputs is completed now: the readable summary, the
    /// card file, the slide and (through <see cref="CardImageRenderer"/>) the
    /// image and the PDF are written from it — the state a run leaves that
    /// stopped between the generation and the rendering, or an older
    /// version that could not render the card. A summary that looks like a
    /// card but was cut off (it does not parse, or only leniently) is not
    /// finished and is summarized again. Plain text is a finished summary.
    /// </summary>
    private async Task<bool> CompleteSummaryAsync(string id, string summaryPath, CancellationToken cancellationToken)
    {
        var text = File.ReadAllText(summaryPath);
        var card = SummaryCardParser.Parse(text, out var truncated);
        if (card is not null && !truncated)
        {
            Milestone($"{id}: completing the summary card outputs");
            WriteCardFiles(id, summaryPath, Recordings.SummaryCardPath(RecordingsDir, id), card);
            await RenderCardImageAsync(id, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (!SummaryCardParser.IsJson(text))
        {
            Milestone($"{id}: summary already exists");
            return true;
        }

        // the generation was cut off (before anything usable, or inside the
        // card): summarized again, now with room for the whole card
        Milestone($"{id}: the existing summary is an incomplete card - summarizing again");
        return false;
    }

    /// <summary>The card's files from a parsed card: the readable summary, the card file and the slide.</summary>
    private void WriteCardFiles(string id, string summaryPath, string cardPath, SummaryCard card)
    {
        File.WriteAllText(summaryPath, SummaryCardMarkdown.Render(card) + "\n", System.Text.Encoding.UTF8);
        File.WriteAllText(cardPath, SummaryCardParser.ToJson(card), System.Text.Encoding.UTF8);
        File.WriteAllBytes(Recordings.SummarySlidePath(RecordingsDir, id), SummaryCardPptx.Render(card));
    }

    /// <summary>
    /// Renders the card image and the PDF through <see cref="CardImageRenderer"/>
    /// from the card file. The stages of the rendering are reported as the
    /// run's milestones and its progress (the bar fills while the picture and
    /// the PDF are made). A failure is reported as a milestone and never fails
    /// the summary itself; a cancellation propagates.
    /// </summary>
    private async Task RenderCardImageAsync(string id, CancellationToken cancellationToken)
    {
        if (CardImageRenderer is not { } render)
        {
            return;
        }

        var imagePath = Recordings.SummaryImagePath(RecordingsDir, id);
        var pdfPath = Recordings.SummaryPdfPath(RecordingsDir, id);
        try
        {
            await render(
                Recordings.SummaryCardPath(RecordingsDir, id), imagePath, pdfPath,
                stage =>
                {
                    Milestone($"{id}: {stage.Text}");
                    Progress?.Invoke(stage.Percent);
                },
                cancellationToken).ConfigureAwait(false);
            Milestone($"{id}: summary card image and PDF written (summary.png, summary.pdf)");
            Progress?.Invoke(100);
        }
        catch (Exception exc) when (exc is not OperationCanceledException)
        {
            // the image and the PDF are a bonus: the summary stays valid without them
            Provisioner.TryDelete(imagePath);
            Provisioner.TryDelete(pdfPath);
            Milestone($"{id}: summary card image/PDF skipped: {exc.Message}");
        }
    }

    /// <summary>Removes every card output of the recording (JSON, slide, image, PDF) of an earlier run.</summary>
    private void RemoveCardOutputs(string id)
    {
        Provisioner.TryDelete(Recordings.SummaryCardPath(RecordingsDir, id));
        Provisioner.TryDelete(Recordings.SummarySlidePath(RecordingsDir, id));
        Provisioner.TryDelete(Recordings.SummaryImagePath(RecordingsDir, id));
        Provisioner.TryDelete(Recordings.SummaryPdfPath(RecordingsDir, id));
    }

    /// <summary>Finds a local llama.cpp and rejects versions that predate Qwen4 support.</summary>
    private string FindLlama(ModelInfo model)
    {
        var llama = _findTool(Tools.Llama);
        if (LlamaRuntime.IsQwen4(model))
        {
            var version = _checkTool(Tools.Llama).Version;
            if (!LlamaRuntime.SupportsQwen4(version))
            {
                throw new ProcessingException(
                    $"Qwen4 requires llama.cpp {LlamaRuntime.MinimumQwen4Build} or v1.1.1+ (installed: {version ?? "unknown"})",
                    "update llama.cpp in the settings (the Llama section)");
            }
        }

        return llama;
    }

    /// <summary>
    /// Corrects the spelling of one transcribed recording with the Llama
    /// model (the optional step between the attribution and the
    /// summarization): the LLM re-emits the transcript with its spelling
    /// mistakes fixed, the dictionary's terms keep their spelling, and the
    /// speaker labels stay untouched. Idempotent via the uncorrected copy
    /// (<c>transcript.raw.txt</c>): the raw copy is captured the first time
    /// and on every run where the transcript changed since (a
    /// re-transcription, or a speaker re-label with changed names - see
    /// <see cref="WriteAttributedTranscript"/>), and is kept no older than the corrected transcript after a
    /// successful correction - a transcript no newer than its raw copy is
    /// already corrected and the run is a cheap no-op. Returns the
    /// transcript path.
    /// </summary>
    public async Task<string> CorrectTranscriptAsync(
        string id, ModelInfo model, string? dictionary = null, CancellationToken cancellationToken = default)
    {
        var transcript = Recordings.TranscriptPath(RecordingsDir, id);
        if (!File.Exists(transcript))
        {
            throw new ProcessingException($"no transcript for {id}", "transcribe the recording first");
        }

        if (string.IsNullOrWhiteSpace(File.ReadAllText(transcript)))
        {
            Milestone($"{id}: the transcript is empty - nothing to correct");
            PublishLiveFile(id, LiveOutputKind.Transcript, transcript);
            return transcript;
        }

        var raw = Recordings.RawTranscriptPath(RecordingsDir, id);
        if (File.Exists(raw)
            && new FileInfo(transcript).LastWriteTimeUtc <= new FileInfo(raw).LastWriteTimeUtc)
        {
            Milestone($"{id}: transcript already corrected");
            PublishLiveFile(id, LiveOutputKind.Transcript, transcript);
            return transcript;
        }

        // first correction, or the transcript changed since the raw copy
        // (re-transcription, or a speaker re-label with changed names - see RelabelSpeakers)
        File.Copy(transcript, raw, overwrite: true);
        Progress?.Invoke(null); // indeterminate while the model loads, then the corrected characters are counted
        // the transcript being corrected is shown from the start; the
        // corrected part grows over it while the model writes
        PublishLiveFile(id, LiveOutputKind.Transcript, transcript);
        // the uncorrected text the model re-emits: the preview shows the
        // corrected part of it and the rest of it after that, and the errors
        // are the words it changed
        var input = File.ReadAllText(raw);
        try
        {
            var llama = FindLlama(model);
            var modelPath = await _ensureModel(model, cancellationToken).ConfigureAwait(false);
            await Task.Run(
                () => TranscriptCorrector.Correct(
                    llama, modelPath, raw, dictionary, transcript, _runner, Milestone, Threads,
                    onLogLine: LogLine is not null ? line => LogTool("llama", line) : null,
                    streaming: _lineStreaming, chunkStreaming: _chunkStreaming,
                    onProgress: Progress is not null ? percent => Progress(percent) : null,
                    cancellationToken: cancellationToken, modelInfo: model,
                    onOutput: LiveOutput is null ? null : corrected => PublishCorrection(id, input, corrected)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // the raw copy is what makes the step idempotent; without it the next run corrects again
            Provisioner.TryDelete(raw);
            throw;
        }

        // the corrected transcript is now the newest version of it: the next
        // run must not correct it again (and a real change makes the
        // transcript newer than the raw copy, triggering the re-correction)
        File.SetLastWriteTimeUtc(raw, new FileInfo(transcript).LastWriteTimeUtc);
        Milestone($"{id}: transcript corrected");
        // the whole transcript is corrected now: shown as finished
        var correctedText = File.ReadAllText(transcript);
        PublishLiveOutput(
            id, LiveOutputKind.Transcript, correctedText, correctedText.Length,
            TranscriptCorrector.Corrections(input, correctedText, complete: true));
        return transcript;
    }

    /// <summary>
    /// Attributes the speakers of one transcribed recording (the optional
    /// step): runs the pyannote pipeline (self-provisioned on demand, the
    /// Hugging Face token is required) and labels every transcript line with
    /// the speaker who talked then - inline, "Speaker 1: ...". Idempotent: the
    /// raw diarization (<c>speakers.rttm</c>) is computed once and the
    /// re-labeling is cheap; a transcript that predates the TSV output (no
    /// per-line times) is re-transcribed first. Returns the transcript path.
    /// </summary>
    public async Task<string> AttributeSpeakersAsync(
        string id, ModelInfo whisper, string? initialPrompt = null, string? hfToken = null,
        string language = "auto", VadSettings? vad = null, bool preferEnhanced = false,
        string pyannoteDevice = "cpu", int? numSpeakers = null,
        CancellationToken cancellationToken = default)
    {
        var transcript = Recordings.TranscriptPath(RecordingsDir, id);
        if (!File.Exists(transcript))
        {
            throw new ProcessingException($"no transcript for {id}", "transcribe the recording first");
        }

        if (string.IsNullOrWhiteSpace(hfToken))
        {
            throw new ProcessingException(
                "no Hugging Face token for the speaker attribution",
                "set it in the workbench (speaker attribution - set up) or in the setup wizard");
        }

        var audio = AudioFor(id, preferEnhanced);
        if (audio is null)
        {
            throw new ProcessingException($"no audio for {id}", "import the audio file first");
        }

        var baseName = Path.ChangeExtension(transcript, null);
        var tsv = baseName + ".tsv";
        if (!File.Exists(tsv) || Diarization.ParseTsv(File.ReadAllText(tsv)).Count == 0)
        {
            // transcripts from before the per-line timing lack the times:
            // re-run the recording's transcriber (regenerates the txt and
            // the tsv; the previous transcript is restored on failure)
            Milestone($"{id}: the transcript predates the timing output - re-transcribing ...");
            await RunTranscriberAsync(
                id, whisper, initialPrompt, language, vad, audio, baseName, cancellationToken).ConfigureAwait(false);
        }

        var rttm = Diarization.RtFileFor(RecordingsDir, id);
        if (File.Exists(rttm) && new FileInfo(rttm).Length > 0)
        {
            Milestone($"{id}: diarization already present - relabeling the transcript ...");
        }
        else
        {
            Progress?.Invoke(null); // indeterminate until the driver reports its first stage
            var (python, script) = await RequirePyannoteAsync(pyannoteDevice).ConfigureAwait(false);
            if (Diarization.EnsureDriver(script))
            {
                Milestone($"{id}: updated the speaker attribution driver");
            }

            Milestone($"{id}: attributing speakers ... using {pyannoteDevice} (CPU fallback is automatic)");
            try
            {
                (int rc, string output) = await Task.Run(
                    () => Diarization.Run(
                        python, script, audio, rttm, BaseDir, hfToken, _runner,
                        device: pyannoteDevice, streaming: _lineStreaming, numSpeakers: numSpeakers,
                        // only a listener makes the run stream its stage lines (the plain runner has none)
                        onProgress: Progress is not null
                            ? progress =>
                            {
                                Progress(progress.Percent);
                                if (progress.Next is { } next)
                                {
                                    Milestone($"{id}: {next}");
                                }
                            }
                            : null,
                        cancellationToken: cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                if (rc != 0 || !File.Exists(rttm))
                {
                    throw new ProcessingException(
                        $"speaker attribution failed (exit code {rc}): {Transcriber.Tail(output)}",
                        $"check the Hugging Face token and accept the terms at hf.co/{Diarization.ModelIdFor(pyannoteDevice)}, then try again");
                }
            }
            catch (OperationCanceledException)
            {
                // an interrupted diarization must not leave a half RTTM that idempotency would treat as done
                Provisioner.TryDelete(rttm);
                throw;
            }
        }

        var lines = Diarization.ParseTsv(File.ReadAllText(tsv));
        var segments = Diarization.ParseRttm(File.ReadAllText(rttm));
        WriteAttributedTranscript(
            transcript, Recordings.RawTranscriptPath(RecordingsDir, id),
            Diarization.AttributeTranscript(lines, segments, SpeakerNames(id)));
        Milestone($"{id}: speakers attributed");
        PublishLiveFile(id, LiveOutputKind.Transcript, transcript);
        return transcript;
    }

    /// <summary>
    /// Writes the attributed transcript (<paramref name="attributed"/>) to the
    /// transcript file — unless it is the very text a finished spelling
    /// correction started from (the recording's raw copy, see <see
    /// cref="CorrectTranscriptAsync"/>): the corrected transcript is then the
    /// newer version of it and stays. A resumed run so keeps the correction
    /// it already made (the names, the lines and the segments are the ones
    /// the transcript was corrected for); changed names still rewrite the
    /// transcript, and the next run corrects the relabeled text again.
    /// </summary>
    private static void WriteAttributedTranscript(string transcript, string raw, string attributed)
    {
        // a transcript no newer than its raw copy was corrected from it
        var corrected = File.Exists(raw) && File.Exists(transcript)
            && File.GetLastWriteTimeUtc(transcript) <= File.GetLastWriteTimeUtc(raw);
        if (corrected && File.ReadAllText(raw) == attributed)
        {
            return;
        }

        File.WriteAllText(transcript, attributed);
    }

    /// <summary>
    /// The user-chosen speaker names for one recording (from
    /// <c>sonolocal.json</c>), <see langword="null"/> when none are saved.
    /// </summary>
    public IReadOnlyDictionary<string, string>? SpeakerNames(string id) =>
        AppState.LoadFileSettings(id, BaseDir)?.Speakers;

    /// <summary>
    /// True when the naming dialog still has something to offer for one
    /// recording: at least one attributed speaker has no saved name yet.
    /// False when the recording has no attribution sidecars or every speaker
    /// profile has a saved name - a resumed run then keeps the names instead
    /// of asking again.
    /// </summary>
    public bool SpeakersNeedNames(string id)
    {
        var profiles = SpeakerProfiles(id);
        if (profiles.Count == 0)
        {
            return false;
        }

        var saved = SpeakerNames(id);
        return saved is null
            || profiles.Any(profile => saved.TryGetValue(profile.SpeakerId, out _) is false);
    }

    /// <summary>
    /// The speaker profiles of one attributed recording (the display label,
    /// the total speaking time and up to three sample lines per speaker),
    /// for the naming UI; empty when the recording has no attribution
    /// sidecars.
    /// </summary>
    public IReadOnlyList<Diarization.SpeakerProfile> SpeakerProfiles(string id)
    {
        var tsv = TranscriptTsvFor(id);
        var rttm = Diarization.RtFileFor(RecordingsDir, id);
        if (!File.Exists(tsv) || !File.Exists(rttm))
        {
            return [];
        }

        var lines = Diarization.ParseTsv(File.ReadAllText(tsv));
        var segments = Diarization.ParseRttm(File.ReadAllText(rttm));
        return Diarization.SpeakerProfiles(lines, segments);
    }

    /// <summary>
    /// Re-labels an already-attributed transcript with the saved speaker
    /// names (cheap: re-reads the TSV + RTTM sidecars, rewrites the
    /// transcript, no model involved). Returns the transcript path. The
    /// lines come from the (uncorrected) TSV, so changed names rewrite the
    /// uncorrected text with them — the next processing run notices the
    /// transcript is newer than its raw copy and corrects it again (see
    /// <see cref="CorrectTranscriptAsync"/>); the names the transcript was
    /// corrected for leave a corrected transcript as it is.
    /// </summary>
    public string RelabelSpeakers(string id)
    {
        var transcript = Recordings.TranscriptPath(RecordingsDir, id);
        var tsv = TranscriptTsvFor(id);
        var rttm = Diarization.RtFileFor(RecordingsDir, id);
        if (!File.Exists(tsv) || !File.Exists(rttm))
        {
            throw new ProcessingException(
                $"no speaker attribution for {id}",
                "run the transcription with speaker attribution first");
        }

        var lines = Diarization.ParseTsv(File.ReadAllText(tsv));
        var segments = Diarization.ParseRttm(File.ReadAllText(rttm));
        WriteAttributedTranscript(
            transcript, Recordings.RawTranscriptPath(RecordingsDir, id),
            Diarization.AttributeTranscript(lines, segments, SpeakerNames(id)));
        PublishLiveFile(id, LiveOutputKind.Transcript, transcript);
        return transcript;
    }

    /// <summary>The per-line timing TSV next to a transcript (whisper's derived output).</summary>
    private string TranscriptTsvFor(string id) =>
        Path.ChangeExtension(Recordings.TranscriptPath(RecordingsDir, id), null) + ".tsv";

    /// <summary>
    /// The installed pyannote <c>(venv python, driver script)</c> pair,
    /// self-provisioning it (Python + virtual environment, on the order of a
    /// gigabyte) when it is missing.
    /// </summary>
    private async Task<(string Python, string Script)> RequirePyannoteAsync(string device)
    {
        var installed = _findPyannote(device);
        if (installed is not null)
        {
            return installed.Value;
        }

        Milestone($"pyannote is not installed yet - setting it up ({device}; this can take a while) ...");
        await Task.Run(() => _ensurePyannote(device)).ConfigureAwait(false);
        installed = _findPyannote(device);
        if (installed is null)
        {
            throw new ProcessingException("pyannote could not be installed", "check the log above, then try again");
        }

        return installed.Value;
    }

    /// <summary>
    /// One unit of a processing run: a local recording plus, optionally, the
    /// audio file that still has to be imported (converted to FLAC) first.
    /// <paramref name="Source"/> is the workbench's remembered source and is
    /// always <c>"local"</c> - local audio is the only input.
    /// <paramref name="Language"/> is the recording's language (whisper's
    /// <c>-l</c>, <c>auto</c> = detect); <paramref name="Vad"/> is its Voice
    /// Activity Detection settings (<see langword="null"/> = VAD off). The
    /// model/prompt/attribution parameters are optional per-item overrides
    /// supplied by the caller: <see langword="null"/> keeps the run-wide
    /// value, except <see cref="InitialPrompt"/> where the empty
    /// string is an explicit "no hint". <paramref name="AudioEnhance"/>
    /// turns on the audio preprocessing for this recording (its audio is
    /// enhanced and the enhanced copy is what gets transcribed), and
    /// <paramref name="Spelling"/> the optional spelling correction of the
    /// transcript (between the attribution and the summarization), and
    /// <paramref name="SummaryPrompt"/> the optional summarization instructions
    /// (<see langword="null"/> = <see cref="Summarizer.DefaultPrompt"/>), and
    /// <paramref name="SummaryLanguage"/> the language the summary card is
    /// written in (a code of <see cref="Models.Languages"/>; <see
    /// langword="null"/> = the operating system's language).
    /// </summary>
    public sealed record WorkItem(
        string Id, string Source = "local", string? SourceFile = null,
        string Language = "auto", VadSettings? Vad = null,
        ModelInfo? WhisperModel = null, ModelInfo? LlamaModel = null,
        string? InitialPrompt = null, bool? AttributeSpeakers = null,
        int? SpeakerCount = null,
        bool AudioEnhance = false, SpellingSettings? Spelling = null,
        string? SummaryPrompt = null, string? SummaryLanguage = null,
        /// <summary>
        /// The speech recognition engine of this recording (<see
        /// cref="Transcribe2.Engine"/> = Transcribe 2 with the run's Transcribe
        /// 2 model; <see langword="null"/> or <see cref="Transcribe2.WhisperEngine"/>
        /// = whisper). The profile of the recording decides (<see
        /// cref="ResolvedProfile.Transcriber"/>).
        /// </summary>
        string? Transcriber = null);

    /// <summary>
    /// The optional spelling correction of one recording's transcript: the
    /// llama model that corrects it and the dictionary whose terms must keep
    /// their spelling (whisper was told to prefer them; see
    /// <see cref="TranscriptCorrector.BuildPrompt"/>). <see langword="null"/>
    /// on the <see cref="WorkItem"/> = no correction.
    /// </summary>
    public sealed record SpellingSettings(ModelInfo Model, string? Dictionary);

    /// <summary>
    /// Processes the given work items sequentially: imports the audio (when
    /// the item carries a source file), enhances it (when the item asks for
    /// the audio preprocessing), transcribes, attributes the speakers (when
    /// enabled), gives the caller a chance to assign speaker names, corrects
    /// the spelling (when the item carries one), then summarizes. Each item
    /// carries its own language and VAD settings, and optional per-item
    /// overrides (whisper/llama model, whisper prompt, speaker attribution,
    /// audio enhancement, spelling correction); the run-wide values are the
    /// fallback. The workbench supplies the environment's models and does
    /// not set model overrides from profiles. For an item in a concrete
    /// non-English language without an item llama model, an English-centric
    /// run-wide Llama 3.2 is replaced with the multilingual Qwen recommendation
    /// for <paramref name="system"/>. A selected Qwen model and its exact
    /// quantization are preserved. Sequential, one
    /// recording at a time; steps are idempotent, a
    /// failure stops the run and the remaining items can be selected again.
    /// <paramref name="nameSpeakers"/> is awaited after attribution and before
    /// correction/summarization, so the UI can save names and relabel the
    /// transcript before the next model reads. It is not called when
    /// attribution is disabled, nor when every speaker of the recording
    /// already has a saved name (a resumed run keeps the names instead of
    /// asking again - see <see cref="SpeakersNeedNames"/>). Returns the number
    /// of recordings processed. <paramref name="transcribe"/> is the
    /// environment's Transcribe 2 model for the items whose profile selects
    /// the Transcribe 2 engine (<see langword="null"/> = the catalog's
    /// default); whisper transcribes every other item.
    /// </summary>
    public async Task<int> ProcessItemsAsync(
        IReadOnlyList<WorkItem> items, ModelInfo whisper, ModelInfo llama,
        string? initialPrompt = null, bool attributeSpeakers = false, string? hfToken = null,
        SystemInfo? system = null, string backend = "cpu",
        Func<string, CancellationToken, Task>? nameSpeakers = null,
        ModelInfo? transcribe = null, CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            Milestone("nothing to process");
            return 0;
        }

        Milestone($"processing {items.Count} recording(s) ...");
        var done = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = item.Id;
            if (item.Source != "local")
            {
                throw new ProcessingException(
                    $"unsupported source '{item.Source}' for {id}",
                    "only local audio files can be processed");
            }

            Milestone($"processing {id} ...");
            if (item.SourceFile is not null)
            {
                // the import owns the id (SanitizeId of the file name); for an
                // empty stem it differs from the precomputed one
                PublishStep(id, ProcessingStep.Import);
                var audio = await ImportAsync(item.SourceFile, cancellationToken).ConfigureAwait(false);
                id = Path.GetFileNameWithoutExtension(audio);
            }

            // optional caller-supplied item overrides; null = run-wide. A
            // recording whose profile selects Transcribe 2 uses the run's
            // Transcribe 2 model instead of whisper.
            var itemModel = item.Transcriber == Transcribe2.Engine
                ? transcribe ?? Models.TranscribeModels[0]
                : item.WhisperModel ?? whisper;
            var itemPrompt = item.InitialPrompt ?? initialPrompt;
            if (item.AudioEnhance)
            {
                PublishStep(id, ProcessingStep.Enhance);
                await EnhanceAudioAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            PublishStep(id, ProcessingStep.Transcribe);
            await TranscribeAsync(
                id, itemModel, itemPrompt, item.Language, item.Vad, preferEnhanced: item.AudioEnhance,
                cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (item.AttributeSpeakers ?? attributeSpeakers)
            {
                PublishStep(id, ProcessingStep.Attribute);
                await AttributeSpeakersAsync(
                    id, itemModel, itemPrompt, hfToken, item.Language, item.Vad,
                    preferEnhanced: item.AudioEnhance, pyannoteDevice: Diarization.PickDevice(system),
                    cancellationToken: cancellationToken, numSpeakers: item.SpeakerCount)
                    .ConfigureAwait(false);
                if (nameSpeakers is not null)
                {
                    if (SpeakersNeedNames(id))
                    {
                        Milestone($"{id}: assign speaker names");
                        await nameSpeakers(id, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        // a resumed run whose speakers are all named keeps the
                        // saved names (the attribution step relabeled already)
                        Milestone($"{id}: speakers already named - keeping the saved names");
                    }
                }
            }

            if (item.Spelling is { } spelling)
            {
                PublishStep(id, ProcessingStep.Correct);
                await CorrectTranscriptAsync(id, spelling.Model, spelling.Dictionary, cancellationToken)
                    .ConfigureAwait(false);
            }

            PublishStep(id, ProcessingStep.Summarize);
            await SummarizeAsync(
                id, item.LlamaModel ?? LlamaForItem(item, llama, system, backend),
                item.SummaryPrompt, item.SummaryLanguage, cancellationToken).ConfigureAwait(false);
            Milestone($"{id}: done");
            done++;
        }

        return done;
    }

    /// <summary>
    /// The summarization model for one item: replace an English-centric run-wide
    /// Llama 3.2 with the multilingual Qwen recommendation for a concrete
    /// non-English language. An explicitly selected Qwen model is already
    /// multilingual, so keep its exact size and quantization instead of
    /// replacing it with another recommendation.
    /// </summary>
    private static ModelInfo LlamaForItem(WorkItem item, ModelInfo fallback, SystemInfo? system, string backend) =>
        Models.LlamaForRecordingLanguage(fallback, system, backend, item.Language);

    // -- local file import -----------------------------------------------------------

    /// <summary>
    /// Imports one audio file from the machine: it gets a recording
    /// subdirectory named after the file, and its audio is moved there as FLAC
    /// (already-FLAC files are moved as-is; other formats are converted with
    /// ffmpeg and the source is removed only after a successful conversion).
    /// Returns the audio path. Re-running with the same file is a no-op.
    /// </summary>
    public async Task<string> ImportAsync(string sourceFile, CancellationToken cancellationToken = default)
    {
        Progress?.Invoke(null); // indeterminate while ffmpeg starts, then the converted position over the duration
        var id = SanitizeId(Path.GetFileNameWithoutExtension(sourceFile));
        var existing = Recordings.FindAudio(RecordingsDir, id);
        if (existing is not null)
        {
            // A retry after a successful move/convert no longer has the source.
            Milestone($"{id}: already imported");
            return existing;
        }

        if (!File.Exists(sourceFile))
        {
            throw new ProcessingException($"no such file: {sourceFile}");
        }

        var dest = Path.Combine(Recordings.RecordingDir(RecordingsDir, id), id + ".flac");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var extension = Path.GetExtension(sourceFile).ToLowerInvariant();
        try
        {
            if (extension == ".flac")
            {
                Milestone($"importing {Path.GetFileName(sourceFile)} ...");
                await Task.Run(() => File.Move(sourceFile, dest), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var ffmpeg = await EnsureFfmpegAsync().ConfigureAwait(false);
                await Task.Run(
                    () => Ffmpeg.Convert(ffmpeg, sourceFile, dest, _runner, Milestone,
                        onLogLine: LogLine is not null ? line => LogTool("ffmpeg", line) : null,
                        streaming: _lineStreaming,
                        onProgress: Progress is not null ? percent => Progress(percent) : null,
                        cancellationToken: cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // an interrupted import must not leave a half FLAC that idempotency would treat as done
            Provisioner.TryDelete(dest);
            throw;
        }

        // A converted source is removed only after ffmpeg has produced the FLAC;
        // a FLAC source was already relocated above.
        if (extension != ".flac")
        {
            Provisioner.TryDelete(sourceFile);
        }

        Milestone($"{id}: audio saved");
        return dest;
    }

    /// <summary>
    /// Imports one audio file and runs the full pipeline on it - convert,
    /// transcribe, summarize - like the batch processing does. Re-importing
    /// the same file is a no-op for the conversion; the transcription and the
    /// summary are simply produced (or overwritten). Returns the recording id.
    /// </summary>
    public async Task<string> ImportAndProcessAsync(
        string sourceFile, ModelInfo whisper, ModelInfo llama,
        string? initialPrompt = null, bool attributeSpeakers = false, string? hfToken = null,
        string language = "auto", VadSettings? vad = null, SystemInfo? system = null,
        string computeBackend = "cpu", bool audioEnhance = false, CancellationToken cancellationToken = default)
    {
        // the id the import is expected to produce (an empty stem gets a unique one instead)
        PublishStep(SanitizeId(Path.GetFileNameWithoutExtension(sourceFile)), ProcessingStep.Import);
        var audio = await ImportAsync(sourceFile, cancellationToken).ConfigureAwait(false);
        var id = Path.GetFileNameWithoutExtension(audio);
        if (audioEnhance)
        {
            PublishStep(id, ProcessingStep.Enhance);
            await EnhanceAudioAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        PublishStep(id, ProcessingStep.Transcribe);
        await TranscribeAsync(
            id, whisper, initialPrompt, language, vad, preferEnhanced: audioEnhance,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (attributeSpeakers)
        {
            PublishStep(id, ProcessingStep.Attribute);
            await AttributeSpeakersAsync(
                id, whisper, initialPrompt, hfToken, language, vad, preferEnhanced: audioEnhance,
                pyannoteDevice: Diarization.PickDevice(system), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        PublishStep(id, ProcessingStep.Summarize);
        await SummarizeAsync(
            id, LlamaForItem(new WorkItem(id, "local", Language: language), llama, system, computeBackend),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        Milestone($"{id}: done");
        return id;
    }

    /// <summary>
    /// A recording directory name from a file name: invalid path characters
    /// become '-', leading/trailing dots and spaces are removed, and the result
    /// is capped at 80 characters. An empty result yields a unique
    /// <c>import-&lt;unix-seconds&gt;</c> name.
    /// </summary>
    public static string SanitizeId(string fileNameStem)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string([.. fileNameStem.Select(ch => invalid.Contains(ch) ? '-' : ch)]);
        cleaned = cleaned.Trim().Trim('.');
        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80].TrimEnd();
        }

        return cleaned.Length == 0
            ? $"import-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}"
            : cleaned;
    }

    private async Task<string> EnsureFfmpegAsync()
    {
        var ffmpeg = _findFfmpeg();
        if (ffmpeg is not null)
        {
            return ffmpeg;
        }

        Milestone("ffmpeg is not installed yet - downloading it for the first import (~90 MB) ...");
        await Task.Run(() => _ensureFfmpeg()).ConfigureAwait(false);
        ffmpeg = _findFfmpeg();
        if (ffmpeg is null)
        {
            throw new ProcessingException("ffmpeg could not be installed", "check the log above, then try the import again");
        }

        return ffmpeg;
    }

    private string? DefaultFindFfmpeg()
    {
        // Check reports a path exactly when the tool is installed.
        var status = new Provisioner(BaseDir).Check(Tools.Ffmpeg);
        if (status.Path is null)
        {
            return null;
        }

        return Path.Combine(BaseDir, status.Path.Replace('/', Path.DirectorySeparatorChar));
    }

    private static string DefaultFindTool(string baseDir, ToolSpec spec)
    {
        // a tool built for a different backend than the recorded one is not usable
        var state = EnvironmentState.Load(baseDir);
        var backend = state is null || state.TryGetValue("backend", out var b) is false ? null : b as string;
        var status = new Provisioner(baseDir).Check(spec, backend);
        if (status.Ok is false || status.Path is null)
        {
            throw new ProcessingException(
                $"the {spec.Name} tool is not set up ({status.Detail})",
                "re-run the setup wizard");
        }

        return Path.Combine(baseDir, status.Path.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>Human-friendly length ("<c>~3 min</c>", "<c>~1 h 20 min</c>", "<c>length unknown</c>").</summary>
    public static string DescribeDuration(double seconds)
    {
        if (seconds <= 0)
        {
            return "length unknown";
        }

        var minutes = (int)Math.Round(seconds / 60.0);
        return minutes < 60 ? $"~{minutes} min" : $"~{minutes / 60} h {minutes % 60} min";
    }
}
