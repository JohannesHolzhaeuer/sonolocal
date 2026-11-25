namespace Transcribe.Core;

/// <summary>
/// Drives the recordings workbench: listing recordings on the Plaud device,
/// downloading each one into its own subdirectory of the recordings directory,
/// transcribing the audio with whisper and summarizing the transcript with a
/// Llama model - everything local, everything next to the audio. Steps are
/// sequential and idempotent (a step is skipped when its output file already
/// exists), so "process all new" can be re-run after an interruption. All
/// device/model I/O goes through injectable seams (no real device or network
/// in tests).
/// </summary>
public sealed class RecordingService
{
    private readonly Func<string?> _findPlaud;
    private readonly Plaud.PlaudCommand _plaude;
    private readonly SystemDetector.Runner _runner;
    private readonly Func<ModelInfo, Task<string>> _ensureModel;
    private readonly Func<ToolSpec, string> _findTool;

    /// <summary>Base directory for tools/models/state (e.g. <c>%APPDATA%\transcribe</c>).</summary>
    public string BaseDir { get; }

    /// <summary>Directory the per-recording subdirectories are created in.</summary>
    public string RecordingsDir { get; }

    /// <summary>How many threads whisper/llama get (processor count by default).</summary>
    public int Threads { get; }

    /// <summary>Milestone lines for the UI log.</summary>
    public Action<string> Milestone { get; }

    public RecordingService(
        string baseDir,
        string recordingsDir,
        Action<string>? milestone = null,
        Func<string?>? findPlaud = null,
        Plaud.PlaudCommand? plaudeCommand = null,
        SystemDetector.Runner? runner = null,
        Func<ModelInfo, Task<string>>? ensureModel = null,
        Func<ToolSpec, string>? findTool = null)
    {
        BaseDir = baseDir;
        RecordingsDir = recordingsDir;
        Threads = Environment.ProcessorCount;
        Milestone = milestone ?? (_ => { });
        _findPlaud = findPlaud ?? (() => PlaudToolchain.FindInstalled(BaseDir) ?? Plaud.FindPlaud());
        _plaude = plaudeCommand ?? Plaud.DefaultPlaudCommand;
        _runner = runner ?? SystemDetector.DefaultRunner;
        _ensureModel = ensureModel ?? (model => new ModelStore(BaseDir).EnsureAsync(model));
        _findTool = findTool ?? (spec => DefaultFindTool(BaseDir, spec));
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
    public async Task<string> DownloadAsync(string id, string backend, string? mount)
    {
        var plaude = RequirePlaud();
        var dest = Plaud.RecordingDir(RecordingsDir, id);
        Milestone($"downloading {id} ({backend}) ... this can take a while over BLE");
        var wav = await Task.Run(() => Plaud.PullOne(plaude, _plaude, id, dest, backend, mount)).ConfigureAwait(false);
        Milestone($"{id}: audio saved");
        return wav;
    }

    /// <summary>Transcribes one downloaded recording with whisper; returns the transcript path.</summary>
    public async Task<string> TranscribeAsync(string id, ModelInfo model)
    {
        var wav = Plaud.AudioPath(RecordingsDir, id);
        if (!File.Exists(wav))
        {
            throw new ProcessingException($"no audio for {id}", "download the recording first");
        }

        var whisper = _findTool(Tools.Whisper);
        var modelPath = await _ensureModel(model).ConfigureAwait(false);
        var baseName = Path.ChangeExtension(Plaud.TranscriptPath(RecordingsDir, id), null);
        return await Task.Run(
            () => Transcriber.Transcribe(whisper, modelPath, wav, baseName, _runner, Milestone, Threads))
            .ConfigureAwait(false);
    }

    /// <summary>Summarizes one transcribed recording with the Llama model; returns the summary path.</summary>
    public async Task<string> SummarizeAsync(string id, ModelInfo model)
    {
        var transcript = Plaud.TranscriptPath(RecordingsDir, id);
        if (!File.Exists(transcript))
        {
            throw new ProcessingException($"no transcript for {id}", "transcribe the recording first");
        }

        var llama = _findTool(Tools.Llama);
        var modelPath = await _ensureModel(model).ConfigureAwait(false);
        var outPath = Plaud.SummaryPath(RecordingsDir, id);
        return await Task.Run(
            () => Summarizer.Summarize(llama, modelPath, transcript, outPath, _runner, Milestone, Threads))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads, transcribes and summarizes every recording on the device that
    /// is not in the recordings directory yet. Sequential, one recording at a
    /// time (BLE is the bottleneck); a failure stops the run, re-running picks
    /// up where it left off. Returns the number of recordings processed.
    /// </summary>
    public async Task<int> ProcessAllNewAsync(string backend, string? mount, ModelInfo whisper, ModelInfo llama)
    {
        var plaude = RequirePlaud();
        Milestone("listing recordings on the device ...");
        var device = await Task.Run(
            () => Plaud.ListRecordings(plaude, _plaude, backend, mount)).ConfigureAwait(false);
        var pending = device
            .Where(r => Plaud.IsDownloaded(RecordingsDir, r.Id) is false)
            .OrderBy(r => r.StartedAtUnixSeconds)
            .ToList();
        if (pending.Count == 0)
        {
            Milestone("no new recordings on the device");
            return 0;
        }

        Milestone($"{pending.Count} new recording(s) to process");
        var done = 0;
        foreach (var recording in pending)
        {
            Milestone($"processing {recording.Id} ({recording.Kind}, {DescribeDuration(recording.DurationSeconds)}) ...");
            await DownloadAsync(recording.Id, backend, mount).ConfigureAwait(false);
            await TranscribeAsync(recording.Id, whisper).ConfigureAwait(false);
            await SummarizeAsync(recording.Id, llama).ConfigureAwait(false);
            Milestone($"{recording.Id}: done");
            done++;
        }

        return done;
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

    private static string DefaultFindTool(string baseDir, ToolSpec spec)
    {
        var status = new Provisioner(baseDir).Check(spec);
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
