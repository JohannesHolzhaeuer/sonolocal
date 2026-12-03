namespace Transcribe.Core;

/// <summary>
/// Drives the recordings workbench. Recordings arrive from three sources:
/// the Plaud Note device (BLE/USB via the plaude CLI), local audio files
/// (imported and converted to FLAC with ffmpeg), and the Plaud cloud
/// (presigned URL from the official plaud CLI). Each recording lands in its
/// own subdirectory of the recordings directory, and is transcribed with
/// whisper and summarized with a Llama model - everything local, everything
/// next to the audio. Steps are sequential and idempotent (a step is skipped
/// when its output file already exists), so batch runs can be re-run after an
/// interruption. All device/model/network I/O goes through injectable seams
/// (no real device, network or ffmpeg in tests).
/// </summary>
public sealed class RecordingService
{
    private readonly Func<string?> _findPlaud;
    private readonly ProcessRunner.CommandRunner _plaude;
    private readonly SystemDetector.Runner _runner;
    private readonly Func<ModelInfo, CancellationToken, Task<string>> _ensureModel;
    private readonly Func<ToolSpec, string> _findTool;
    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly Func<(string Node, string Cli)?> _findPlaudCloud;
    private readonly ProcessRunner.CommandRunner _cloudCommand;
    private readonly Func<string?> _findFfmpeg;
    private readonly Func<Task<ToolStatus>> _ensureFfmpeg;
    private readonly Func<string, (string Python, string Script)?> _findPyannote;
    private readonly Func<string, Task<ToolStatus>> _ensurePyannote;
    private readonly ProcessRunner.StreamingRunner? _lineStreaming;

    /// <summary>Base directory for tools/models/state (e.g. <c>%APPDATA%\transcribe</c>).</summary>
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

    private readonly ProcessRunner.StreamingRunner _streaming;

        // Only the callers that created their log line callback (a non-null
        // LogLine) ever invoke this, so the invocation itself cannot miss.
        private void LogTool(string tool, string line) => LogLine!.Invoke($"[{tool}] {line}");

        /// <summary>
        /// The injectable seams of a <see cref="RecordingService"/>. Every property
        /// is optional: a <see langword="null"/> property falls back to the real
        /// implementation (the same default the old constructor used).
        /// </summary>
        public sealed record RecordingServiceSeams
        {
            public Func<string?>? FindPlaud { get; init; }
            public ProcessRunner.CommandRunner? PlaudeCommand { get; init; }
            public SystemDetector.Runner? Runner { get; init; }
            public Func<ModelInfo, CancellationToken, Task<string>>? EnsureModel { get; init; }
            public Func<ToolSpec, string>? FindTool { get; init; }
            public Provisioner.DownloadFile? DownloadFile { get; init; }
            public Func<(string Node, string Cli)?>? FindPlaudCloud { get; init; }
            public ProcessRunner.CommandRunner? CloudCommand { get; init; }
            public Func<string?>? FindFfmpeg { get; init; }
            public Func<Task<ToolStatus>>? EnsureFfmpeg { get; init; }
            public Func<string, (string Python, string Script)?>? FindPyannote { get; init; }
            public Func<string, Task<ToolStatus>>? EnsurePyannote { get; init; }
            public ProcessRunner.StreamingRunner? WhisperStreaming { get; init; }
            public ProcessRunner.StreamingRunner? LineStreaming { get; init; }
        }

        public RecordingService(
            string baseDir,
            string recordingsDir,
            Action<string>? milestone = null,
            Action<double?>? progress = null,
            Action<string>? logLine = null,
            RecordingServiceSeams? seams = null,
            Action<ModelDownloadProgress>? modelDownloadProgress = null)
        {
            BaseDir = baseDir;
            RecordingsDir = recordingsDir;
            ModelsDir = ModelStore.ModelsRoot(baseDir);
            Threads = Environment.ProcessorCount;
            Milestone = milestone ?? (_ => { });
            Progress = progress;
            LogLine = logLine;
            _streaming = seams?.WhisperStreaming ?? ProcessRunner.DefaultStreamingRunner("whisper");
            _lineStreaming = seams?.LineStreaming;
            _findPlaud = seams?.FindPlaud ?? (() => PlaudToolchain.FindInstalled(BaseDir) ?? Plaud.FindPlaud());
            _plaude = seams?.PlaudeCommand ?? ProcessRunner.DefaultCommandRunner("plaude");
            _runner = seams?.Runner ?? SystemDetector.DefaultRunner;
            _downloadFile = seams?.DownloadFile ?? Provisioner.DefaultDownloadFile;
            // default: the model store reports its downloads through the same
            // milestone lines and progress displays the run uses
            _ensureModel = seams?.EnsureModel ?? ((model, cancellationToken) => new ModelStore(
                BaseDir, _downloadFile, Milestone, Progress, ModelsDir, modelDownloadProgress)
                .EnsureAsync(model, cancellationToken));
            _findTool = seams?.FindTool ?? (spec => DefaultFindTool(BaseDir, spec));
            _findPlaudCloud = seams?.FindPlaudCloud ?? (() => PlaudCloudToolchain.FindInstalled(BaseDir));
            _cloudCommand = seams?.CloudCommand ?? ProcessRunner.DefaultCommandRunner("the plaud cloud CLI");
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

    /// <summary>The plaude binary (self-provisioned first, then PATH), or <see langword="null"/>.</summary>
    public string? FindPlaud() => _findPlaud();

    /// <summary>Lists the recordings on the device. Over BLE only unsynced ones are reported.</summary>
    public IReadOnlyList<Recording> ListDevice(string backend, string? mount)
    {
        var plaude = RequirePlaud();
        return Plaud.ListRecordings(plaude, _plaude, backend, mount);
    }

    /// <summary>Lists the recordings already in the recordings directory.</summary>
    public IReadOnlyList<Plaud.LocalRecording> ListLocal() => Plaud.ListLocal(RecordingsDir);

    /// <summary>Downloads one recording from the device into <c>&lt;recordingsDir&gt;/&lt;id&gt;/</c>.</summary>
    public async Task<string> DownloadAsync(string id, string backend, string? mount, CancellationToken cancellationToken = default)
    {
        var plaude = RequirePlaud();
        var dest = Plaud.RecordingDir(RecordingsDir, id);
        Progress?.Invoke(null); // the pull can take a long time over BLE
        Milestone($"downloading {id} ({backend}) ... this can take a while over BLE");
        try
        {
            var wav = await Task.Run(
                () => Plaud.PullOne(plaude, _plaude, id, dest, backend, mount, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            Milestone($"{id}: audio saved");
            return wav;
        }
        catch (OperationCanceledException)
        {
            // an interrupted pull must not leave a half file that idempotency would treat as done
            Provisioner.TryDelete(Plaud.AudioPath(RecordingsDir, id));
            Provisioner.TryDelete(Plaud.AsrPath(RecordingsDir, id));
            throw;
        }
    }

    /// <summary>
    /// Transcribes one downloaded recording with whisper; returns the
    /// transcript path. With <paramref name="preferEnhanced"/>, the enhanced
    /// copy (the preprocessing output) is transcribed when it exists.
    /// </summary>
    public async Task<string> TranscribeAsync(
        string id, ModelInfo model, string? initialPrompt = null, string language = "auto",
        VadSettings? vad = null, bool preferEnhanced = false, CancellationToken cancellationToken = default)
    {
        var audio = AudioFor(id, preferEnhanced);
        if (audio is null)
        {
            throw new ProcessingException($"no audio for {id}", "download the recording first");
        }

        var transcript = Plaud.TranscriptPath(RecordingsDir, id);
        if (File.Exists(transcript) && new FileInfo(transcript).Length > 0)
        {
            Milestone($"{id}: transcript already exists");
            return transcript;
        }

        Progress?.Invoke(null); // indeterminate while the model loads, then whisper reports its percentage
        var whisper = _findTool(Tools.Whisper);
        var modelPath = await _ensureModel(model, cancellationToken).ConfigureAwait(false);
        string? vadModel = null;
        if (vad is not null)
        {
            // the small Silero model (~864 KB), downloaded once like the other models
            vadModel = await _ensureModel(Models.VadModel, cancellationToken).ConfigureAwait(false);
        }

        var baseName = Path.ChangeExtension(transcript, null);
        Action<int>? onProgress = Progress is { } progress
            ? percent => progress((double)percent)
            : null;
        try
        {
            return await Task.Run(
                () => Transcriber.Transcribe(whisper, modelPath, audio, baseName, _runner, Milestone, Threads,
                    initialPrompt: initialPrompt, onProgress: onProgress,
                    onLogLine: LogLine is not null ? line => LogTool("whisper", line) : null,
                    streaming: _streaming, language: language, vad: vad, vadModel: vadModel,
                    cancellationToken: cancellationToken),
                cancellationToken).ConfigureAwait(false);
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
    /// The optional audio preprocessing: improves the recording's audio with
    /// ffmpeg (high-pass + loudness normalization, see
    /// <see cref="AudioEnhanceSettings"/>) into <c>&lt;id&gt;.enhanced.flac</c>,
    /// which the transcription and the speaker attribution then use.
    /// Idempotent: an existing, non-empty enhanced file is kept as is.
    /// Returns the enhanced audio path.
    /// </summary>
    public async Task<string> EnhanceAudioAsync(string id, AudioEnhanceSettings? settings = null, CancellationToken cancellationToken = default)
    {
        var source = Plaud.FindAudio(RecordingsDir, id);
        if (source is null)
        {
            throw new ProcessingException($"no audio for {id}", "download the recording first");
        }

        var dest = Plaud.EnhancedAudioPath(RecordingsDir, id);
        if (File.Exists(dest) && new FileInfo(dest).Length > 0)
        {
            Milestone($"{id}: enhanced audio already exists");
            return dest;
        }

        Progress?.Invoke(null); // the enhancement re-encodes the whole file
        var ffmpeg = await EnsureFfmpegAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(
                () => Ffmpeg.Enhance(
                    ffmpeg, source, dest, _runner, Milestone, settings ?? new AudioEnhanceSettings(),
                    onLogLine: LogLine is not null ? line => LogTool("ffmpeg", line) : null,
                    streaming: _lineStreaming, cancellationToken: cancellationToken),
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
            var enhanced = Plaud.EnhancedAudioPath(RecordingsDir, id);
            if (File.Exists(enhanced) && new FileInfo(enhanced).Length > 0)
            {
                return enhanced;
            }
        }

        return Plaud.FindAudio(RecordingsDir, id);
    }

    /// <summary>
    /// Summarizes one transcribed recording with the Llama model and the
    /// optional custom instructions; returns the summary path.
    /// </summary>
    public async Task<string> SummarizeAsync(
        string id, ModelInfo model, string? summaryPrompt = null, CancellationToken cancellationToken = default)
    {
        var transcript = Plaud.TranscriptPath(RecordingsDir, id);
        if (!File.Exists(transcript))
        {
            throw new ProcessingException($"no transcript for {id}", "transcribe the recording first");
        }

        var outPath = Plaud.SummaryPath(RecordingsDir, id);
        if (File.Exists(outPath) && new FileInfo(outPath).Length > 0)
        {
            Milestone($"{id}: summary already exists");
            return outPath;
        }

        Progress?.Invoke(null); // llama-cli has no usable progress; indeterminate
        var llama = _findTool(Tools.Llama);
        var modelPath = await _ensureModel(model, cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                () => Summarizer.Summarize(llama, modelPath, transcript, outPath, _runner, Milestone, Threads,
                    onLogLine: LogLine is not null ? line => LogTool("llama", line) : null,
                    streaming: _lineStreaming, cancellationToken: cancellationToken, instructions: summaryPrompt),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Provisioner.TryDelete(outPath);
            throw;
        }
    }

    /// <summary>
    /// Corrects the spelling of one transcribed recording with the Llama
    /// model (the optional step between the attribution and the
    /// summarization): the LLM re-emits the transcript with its spelling
    /// mistakes fixed, the dictionary's terms keep their spelling, and the
    /// speaker labels stay untouched. Idempotent via the uncorrected copy
    /// (<c>transcript.raw.txt</c>): the raw copy is captured the first time
    /// and on every run where the transcript changed since (a
    /// re-transcription, or a speaker re-label from the uncorrected TSV),
    /// and is kept no older than the corrected transcript after a
    /// successful correction - a transcript no newer than its raw copy is
    /// already corrected and the run is a cheap no-op. Returns the
    /// transcript path.
    /// </summary>
    public async Task<string> CorrectTranscriptAsync(
        string id, ModelInfo model, string? dictionary = null, CancellationToken cancellationToken = default)
    {
        var transcript = Plaud.TranscriptPath(RecordingsDir, id);
        if (!File.Exists(transcript))
        {
            throw new ProcessingException($"no transcript for {id}", "transcribe the recording first");
        }

        if (string.IsNullOrWhiteSpace(File.ReadAllText(transcript)))
        {
            Milestone($"{id}: the transcript is empty - nothing to correct");
            return transcript;
        }

        var raw = Plaud.RawTranscriptPath(RecordingsDir, id);
        if (File.Exists(raw)
            && new FileInfo(transcript).LastWriteTimeUtc <= new FileInfo(raw).LastWriteTimeUtc)
        {
            Milestone($"{id}: transcript already corrected");
            return transcript;
        }

        // first correction, or the transcript changed since the raw copy
        // (re-transcription, or a speaker re-label - see RelabelSpeakers)
        File.Copy(transcript, raw, overwrite: true);
        Progress?.Invoke(null); // llama-cli has no usable progress; indeterminate
        var llama = _findTool(Tools.Llama);
        var modelPath = await _ensureModel(model, cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(
                () => TranscriptCorrector.Correct(
                    llama, modelPath, raw, dictionary, transcript, _runner, Milestone, Threads,
                    onLogLine: LogLine is not null ? line => LogTool("llama", line) : null,
                    streaming: _lineStreaming, cancellationToken: cancellationToken),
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
        string pyannoteDevice = "cpu", CancellationToken cancellationToken = default)
    {
        var transcript = Plaud.TranscriptPath(RecordingsDir, id);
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
            throw new ProcessingException($"no audio for {id}", "download the recording first");
        }

        var baseName = Path.ChangeExtension(transcript, null);
        string? vadModel = null;
        if (vad is not null)
        {
            vadModel = await _ensureModel(Models.VadModel, cancellationToken).ConfigureAwait(false);
        }

        var tsv = baseName + ".tsv";
        if (!File.Exists(tsv) || Diarization.ParseTsv(File.ReadAllText(tsv)).Count == 0)
        {
            // transcripts from before the per-line timing lack the times:
            // re-run whisper (regenerates the txt and the derived tsv)
            Milestone($"{id}: the transcript predates the timing output - re-transcribing ...");
            var whisperBin = _findTool(Tools.Whisper);
            var modelPath = await _ensureModel(whisper, cancellationToken).ConfigureAwait(false);
            Action<string>? onLogLine = LogLine is not null ? line => LogTool("whisper", line) : null;
            await Task.Run(
                () => Transcriber.Transcribe(
                    whisperBin, modelPath, audio, baseName, _runner, Milestone, Threads,
                    initialPrompt: initialPrompt, onLogLine: onLogLine, streaming: _streaming,
                    language: language, vad: vad, vadModel: vadModel, cancellationToken: cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        var rttm = Diarization.RtFileFor(RecordingsDir, id);
        if (File.Exists(rttm) && new FileInfo(rttm).Length > 0)
        {
            Milestone($"{id}: diarization already present - relabeling the transcript ...");
        }
        else
        {
            Progress?.Invoke(null); // pyannote has no usable progress; indeterminate
            var (python, script) = await RequirePyannoteAsync(pyannoteDevice).ConfigureAwait(false);
            Milestone($"{id}: attributing speakers ... using {pyannoteDevice} (CPU fallback is automatic)");
            try
            {
                (int rc, string output) = await Task.Run(
                    () => Diarization.Run(
                        python, script, audio, rttm, BaseDir, hfToken, _runner,
                        device: pyannoteDevice, streaming: _lineStreaming, cancellationToken: cancellationToken),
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
        File.WriteAllText(transcript, Diarization.AttributeTranscript(lines, segments, SpeakerNames(id)));
        Milestone($"{id}: speakers attributed");
        return transcript;
    }

    /// <summary>
    /// The user-chosen speaker names for one recording (from
    /// <c>transcribe.json</c>), <see langword="null"/> when none are saved.
    /// </summary>
    public IReadOnlyDictionary<string, string>? SpeakerNames(string id) =>
        PlaudState.LoadFileSettings(id, BaseDir)?.Speakers;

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
    /// lines come from the (uncorrected) TSV, so for a transcript that was
    /// spelling-corrected this rewrites the uncorrected text - the next
    /// processing run notices the transcript is newer than its raw copy and
    /// corrects it again (see <see cref="CorrectTranscriptAsync"/>).
    /// </summary>
    public string RelabelSpeakers(string id)
    {
        var transcript = Plaud.TranscriptPath(RecordingsDir, id);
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
        File.WriteAllText(transcript, Diarization.AttributeTranscript(lines, segments, SpeakerNames(id)));
        return transcript;
    }

    /// <summary>The per-line timing TSV next to a transcript (whisper's derived output).</summary>
    private string TranscriptTsvFor(string id) =>
        Path.ChangeExtension(Plaud.TranscriptPath(RecordingsDir, id), null) + ".tsv";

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
    /// One unit of a processing run: a recording plus where its audio comes
    /// from. <c>"ble"</c>/<c>"usb"</c> pull from the Plaud Note device (the
    /// source is the connection), <c>"cloud"</c> downloads from the Plaud
    /// cloud, <c>"local"</c> audio already sits in the recordings directory -
    /// or, when <c>SourceFile</c> is set, is still on the machine and gets
    /// imported (converted to FLAC) first. <paramref name="Language"/> is the
    /// recording's language (whisper's <c>-l</c>, <c>auto</c> = detect);
    /// <paramref name="Vad"/> is its Voice Activity Detection settings
    /// (<see langword="null"/> = VAD off). The model/prompt/attribution
    /// parameters are optional per-item overrides supplied by the caller:
    /// <see langword="null"/> keeps the run-wide value, except
    /// <see cref="InitialPrompt"/> where the empty
    /// string is an explicit "no hint". <paramref name="AudioEnhance"/>
    /// turns on the audio preprocessing for this recording (its audio is
    /// enhanced and the enhanced copy is what gets transcribed), and
    /// <paramref name="Spelling"/> the optional spelling correction of the
    /// transcript (between the attribution and the summarization), and
    /// <paramref name="SummaryPrompt"/> the optional summarization instructions
    /// (<see langword="null"/> = <see cref="Summarizer.DefaultPrompt"/>).
    /// </summary>
    public sealed record WorkItem(
        string Id, string Source, string? Mount = null, string? SourceFile = null,
        string Language = "auto", VadSettings? Vad = null,
        ModelInfo? WhisperModel = null, ModelInfo? LlamaModel = null,
        string? InitialPrompt = null, bool? AttributeSpeakers = null,
        bool AudioEnhance = false, SpellingSettings? Spelling = null,
        string? SummaryPrompt = null)
    {
        /// <summary>Whether the audio still has to be fetched (device or cloud).</summary>
        public bool NeedsDownload => Source is "ble" or "usb" or "cloud";
    }

    /// <summary>
    /// The optional spelling correction of one recording's transcript: the
    /// llama model that corrects it and the dictionary whose terms must keep
    /// their spelling (whisper was told to prefer them; see
    /// <see cref="TranscriptCorrector.BuildPrompt"/>). <see langword="null"/>
    /// on the <see cref="WorkItem"/> = no correction.
    /// </summary>
    public sealed record SpellingSettings(ModelInfo Model, string? Dictionary);

    /// <summary>
    /// Processes the given work items sequentially: fetch the audio (from the
    /// device or the cloud, when needed), enhance it (when the item asks for
    /// the audio preprocessing), transcribe, attribute the speakers (when
    /// enabled), gives the caller a chance to assign speaker names, corrects
    /// the spelling (when the item carries one), then summarizes. Each item
    /// carries its own language and VAD settings, and optional per-item
    /// overrides (whisper/llama model, whisper prompt, speaker attribution,
    /// audio enhancement, spelling correction); the run-wide values are the
    /// fallback. The workbench supplies the environment's models and does
    /// not set model overrides from profiles. For an item in a concrete
    /// non-English language without an item llama model, the summary model
    /// follows the language (the
    /// multilingual Qwen3 recommendation for <paramref name="system"/>)
    /// instead of the run-wide <paramref name="llama"/>. Sequential, one
    /// recording at a time (BLE is the bottleneck); steps are idempotent, a
    /// failure stops the run and the remaining items can be selected again.
    /// <paramref name="nameSpeakers"/> is awaited after attribution and before
    /// correction/summarization, so the UI can save names and relabel the
    /// transcript before the next model reads it. It is not called when
    /// attribution is disabled. Returns the number of recordings processed.
    /// </summary>
    public async Task<int> ProcessItemsAsync(
        IReadOnlyList<WorkItem> items, ModelInfo whisper, ModelInfo llama,
        string? initialPrompt = null, bool attributeSpeakers = false, string? hfToken = null,
        SystemInfo? system = null, string backend = "cpu",
        Func<string, CancellationToken, Task>? nameSpeakers = null, CancellationToken cancellationToken = default)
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
            Milestone($"processing {id} ({DescribeSource(item.Source)}) ...");
            if (item.Source is "ble" or "usb")
            {
                await DownloadAsync(id, item.Source, item.Mount, cancellationToken).ConfigureAwait(false);
            }
            else if (item.Source == "cloud")
            {
                await DownloadCloudAsync(id, cancellationToken).ConfigureAwait(false);
            }
            else if (item.SourceFile is not null)
            {
                // the import owns the id (SanitizeId of the file name); for an
                // empty stem it differs from the precomputed one
                var audio = await ImportAsync(item.SourceFile, cancellationToken).ConfigureAwait(false);
                id = Path.GetFileNameWithoutExtension(audio);
            }

            // optional caller-supplied item overrides; null = run-wide
            var itemWhisper = item.WhisperModel ?? whisper;
            var itemPrompt = item.InitialPrompt ?? initialPrompt;
            if (item.AudioEnhance)
            {
                await EnhanceAudioAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            await TranscribeAsync(
                id, itemWhisper, itemPrompt, item.Language, item.Vad, preferEnhanced: item.AudioEnhance,
                cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (item.AttributeSpeakers ?? attributeSpeakers)
            {
                await AttributeSpeakersAsync(
                    id, itemWhisper, itemPrompt, hfToken, item.Language, item.Vad,
                    preferEnhanced: item.AudioEnhance, pyannoteDevice: Diarization.PickDevice(system),
                    cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (nameSpeakers is not null)
                {
                    Milestone($"{id}: assign speaker names");
                    await nameSpeakers(id, cancellationToken).ConfigureAwait(false);
                }
            }

            if (item.Spelling is { } spelling)
            {
                await CorrectTranscriptAsync(id, spelling.Model, spelling.Dictionary, cancellationToken)
                    .ConfigureAwait(false);
            }

            await SummarizeAsync(
                id, item.LlamaModel ?? LlamaForItem(item, llama, system, backend),
                item.SummaryPrompt, cancellationToken).ConfigureAwait(false);
            Milestone($"{id}: done");
            done++;
        }

        return done;
    }

    private static string DescribeSource(string source) => source switch
    {
        "ble" => "Plaud Note, BLE",
        "usb" => "Plaud Note, USB",
        "cloud" => "Plaud cloud",
        _ => "this machine",
    };

    /// <summary>
    /// The summarization model for one item: for a concrete non-English
    /// language the multilingual Qwen3 recommendation (the English-centric
    /// Llama 3.2 models are weak there), otherwise the run-wide choice.
    /// </summary>
    private static ModelInfo LlamaForItem(WorkItem item, ModelInfo fallback, SystemInfo? system, string backend) =>
        system is not null && Models.LlamaForLanguage(system, backend, item.Language) is { } forLanguage
            ? forLanguage
            : fallback;

    /// <summary>
    /// Downloads, transcribes and summarizes every recording on the device that
    /// is not in the recordings directory yet. Returns the number of
    /// recordings processed.
    /// </summary>
    public async Task<int> ProcessAllNewAsync(
        string backend, string? mount, ModelInfo whisper, ModelInfo llama,
        string? initialPrompt = null, bool attributeSpeakers = false, string? hfToken = null,
        string language = "auto", VadSettings? vad = null, SystemInfo? system = null,
        string computeBackend = "cpu", CancellationToken cancellationToken = default)
    {
        var plaude = RequirePlaud();
        Milestone("listing recordings on the device ...");
        var device = await Task.Run(
            () => Plaud.ListRecordings(plaude, _plaude, backend, mount, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var pending = device
            .Where(r => Plaud.IsDownloaded(RecordingsDir, r.Id) is false)
            .OrderBy(r => r.StartedAtUnixSeconds)
            .ToList();
        if (pending.Count == 0)
        {
            Milestone("no new recordings on the device");
            return 0;
        }

        return await ProcessItemsAsync(
            [.. pending.Select(r => new WorkItem(r.Id, backend, mount, Language: language, Vad: vad))],
            whisper, llama, initialPrompt, attributeSpeakers, hfToken,
            system, computeBackend, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    // -- Plaud cloud -------------------------------------------------------------

    /// <summary>Lists the recordings in the Plaud cloud account (most recent first).</summary>
    public async Task<IReadOnlyList<CloudFile>> ListCloud(CancellationToken cancellationToken = default)
    {
        var (node, cli) = RequirePlaudCloud();
        return await Task.Run(
            () => PlaudCloud.ListCloud(node, cli, _cloudCommand, PlaudCloudToolchain.Environment(BaseDir), cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs one already-built plaud-cloud-CLI command (e.g. the login) with the CLI environment.</summary>
    public Task<(int ReturnCode, string Stdout, string Stderr)> RunCloudAsync(string[] command, int timeoutMs, CancellationToken cancellationToken = default) =>
        Task.Run(() => _cloudCommand(command, timeoutMs, PlaudCloudToolchain.Environment(BaseDir), cancellationToken), cancellationToken);

    /// <summary>
    /// Downloads one cloud recording into <c>&lt;recordingsDir&gt;/&lt;id&gt;/</c>:
    /// the CLI hands out a 24-hour presigned URL, this app downloads the audio
    /// (the file's magic bytes decide its extension). Returns the audio path.
    /// </summary>
    public async Task<string> DownloadCloudAsync(string id, CancellationToken cancellationToken = default)
    {
        var existing = Plaud.FindAudio(RecordingsDir, id);
        if (existing is not null)
        {
            Milestone($"{id}: already downloaded");
            return existing;
        }

        Progress?.Invoke(null); // the URL fetch and the download can take a while
        Milestone($"fetching the download URL for {id} ...");
        var (node, cli) = RequirePlaudCloud();
        var url = await Task.Run(
            () => PlaudCloud.GetAudioUrl(node, cli, id, _cloudCommand, PlaudCloudToolchain.Environment(BaseDir), cancellationToken),
            cancellationToken).ConfigureAwait(false);
        Milestone("downloading audio ...");

        var dest = Plaud.RecordingDir(RecordingsDir, id);
        Directory.CreateDirectory(dest);
        var part = Path.Combine(dest, id + ExtensionFor(url) + ".part");
        Provisioner.TryDelete(part); // a leftover of an interrupted download
        Action<long, long?>? onProgress = null;
        if (Progress is { } progress)
        {
            int? lastPercent = null;
            onProgress = (done, total) =>
            {
                var percent = Provisioner.Percent(done, total);
                if (percent is not { } p)
                {
                    if (lastPercent is not null)
                    {
                        lastPercent = null;
                        progress(null);
                    }
                }
                else if (p != lastPercent)
                {
                    lastPercent = p;
                    progress(p);
                }
            };
        }

        try
        {
            await _downloadFile(new Uri(url), part, onProgress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Provisioner.TryDelete(part);
            throw;
        }
        catch (Exception exc)
        {
            Provisioner.TryDelete(part);
            throw new ProcessingException(
                $"the cloud download failed: {exc.Message}",
                "the URL is valid for 24 hours; run the download again");
        }

        // the URL's extension is a hint; the bytes decide
        var audio = Path.Combine(dest, id + (SniffExtension(part) ?? ExtensionFor(url)));
        Provisioner.TryDelete(audio); // a leftover of an interrupted run
        File.Move(part, audio);
        Milestone($"{id}: audio saved");
        return audio;
    }

    /// <summary>
    /// Downloads, transcribes, attributes the speakers (when enabled) and
    /// summarizes one cloud recording (the full pipeline, same
    /// sequential/idempotent semantics as the device steps).
    /// </summary>
    public async Task ProcessCloudAsync(
        string id, ModelInfo whisper, ModelInfo llama,
        string? initialPrompt = null, bool attributeSpeakers = false, string? hfToken = null,
        string language = "auto", VadSettings? vad = null, SystemInfo? system = null,
        string computeBackend = "cpu", bool audioEnhance = false, CancellationToken cancellationToken = default)
    {
        Milestone($"processing {id} (Plaud cloud) ...");
        await DownloadCloudAsync(id, cancellationToken).ConfigureAwait(false);
        if (audioEnhance)
        {
            await EnhanceAudioAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await TranscribeAsync(
            id, whisper, initialPrompt, language, vad, preferEnhanced: audioEnhance,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (attributeSpeakers)
        {
            await AttributeSpeakersAsync(
                id, whisper, initialPrompt, hfToken, language, vad, preferEnhanced: audioEnhance,
                pyannoteDevice: Diarization.PickDevice(system), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        await SummarizeAsync(
            id, LlamaForItem(new WorkItem(id, "cloud", Language: language), llama, system, computeBackend),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        Milestone($"{id}: done");
    }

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
        if (!File.Exists(sourceFile))
        {
            throw new ProcessingException($"no such file: {sourceFile}");
        }

        Progress?.Invoke(null); // the ffmpeg conversion can take a while
        var id = SanitizeId(Path.GetFileNameWithoutExtension(sourceFile));
        var existing = Plaud.FindAudio(RecordingsDir, id);
        if (existing is not null)
        {
            Milestone($"{id}: already imported");
            return existing;
        }

        var dest = Path.Combine(Plaud.RecordingDir(RecordingsDir, id), id + ".flac");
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
                        streaming: _lineStreaming, cancellationToken: cancellationToken),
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
    /// transcribe, summarize - like the device and cloud flows do. Re-importing
    /// the same file is a no-op for the conversion; the transcription and the
    /// summary are simply produced (or overwritten). Returns the recording id.
    /// </summary>
    public async Task<string> ImportAndProcessAsync(
        string sourceFile, ModelInfo whisper, ModelInfo llama,
        string? initialPrompt = null, bool attributeSpeakers = false, string? hfToken = null,
        string language = "auto", VadSettings? vad = null, SystemInfo? system = null,
        string computeBackend = "cpu", bool audioEnhance = false, CancellationToken cancellationToken = default)
    {
        var audio = await ImportAsync(sourceFile, cancellationToken).ConfigureAwait(false);
        var id = Path.GetFileNameWithoutExtension(audio);
        if (audioEnhance)
        {
            await EnhanceAudioAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await TranscribeAsync(
            id, whisper, initialPrompt, language, vad, preferEnhanced: audioEnhance,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (attributeSpeakers)
        {
            await AttributeSpeakersAsync(
                id, whisper, initialPrompt, hfToken, language, vad, preferEnhanced: audioEnhance,
                pyannoteDevice: Diarization.PickDevice(system), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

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

    /// <summary>The audio extension promised by a download URL (its path's extension when known, else <c>.flac</c>).</summary>
    public static string ExtensionFor(string url)
    {
        var extension = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
        return Plaud.AudioExtensions.Contains(extension) ? extension : ".flac";
    }

    /// <summary>
    /// The audio format in a file's magic bytes (FLAC, WAV, OGG, MP3, M4A),
    /// or <see langword="null"/> when unrecognized.
    /// </summary>
    public static string? SniffExtension(string path)
    {
        byte[] head;
        try
        {
            using var handle = File.OpenRead(path);
            head = new byte[12];
            if (handle.Read(head, 0, 12) < 4)
            {
                return null;
            }
        }
        catch (Exception)
        {
            return null;
        }

        if (head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F')
        {
            return ".wav";
        }

        if (head[0] == (byte)'f' && head[1] == (byte)'L' && head[2] == (byte)'a' && head[3] == (byte)'C')
        {
            return ".flac";
        }

        if (head[0] == (byte)'O' && head[1] == (byte)'g' && head[2] == (byte)'g' && head[3] == (byte)'S')
        {
            return ".ogg";
        }

        if (head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
        {
            return ".m4a";
        }

        if (head[0] == (byte)'I' && head[1] == (byte)'D' && head[2] == (byte)'3')
        {
            return ".mp3";
        }

        if (head[0] == 0xFF && (head[1] & 0xC0) == 0xC0)
        {
            return ".mp3"; // MPEG frame sync
        }

        return null;
    }

    private string RequirePlaud()
    {
        var plaude = _findPlaud();
        if (plaude is null)
        {
            throw new ProcessingException(
                "plaude is not available",
                "provision it in the setup wizard (Recordings step) or install it from "
                + $"{Plaud.Repo} and put it on PATH");
        }

        return plaude;
    }

    private (string Node, string Cli) RequirePlaudCloud()
    {
        var installed = _findPlaudCloud();
        if (installed is null)
        {
            throw new ProcessingException(
                "the Plaud cloud CLI is not set up",
                "set it up in the workbench (Plaud cloud - Set up) or in the setup wizard (Recordings step)");
        }

        return installed.Value;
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
