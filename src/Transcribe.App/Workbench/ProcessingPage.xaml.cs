using System.Globalization;
using System.Text;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Workbench;

/// <summary>
/// Step 4: the run itself. Shows the per-model estimates, the live progress
/// and the milestone log (selectable, so the tool output can be copied); when
/// everything is done, "Start again" goes back to the source selection.
/// </summary>
public sealed partial class ProcessingPage : WorkbenchPage, IDisposable
{
    private readonly RecordingService _recordings;
    private readonly object _logLock = new();
    private readonly StringBuilder _logPending = new();
    private int _logFlushScheduled;

    private WorkbenchContext? _context;
    private bool _started;
    private bool _running;
    private CancellationTokenSource? _cts;

    /// <summary>Raised when the user clicks "Start again".</summary>
    public event EventHandler? RestartRequested;

    public ProcessingPage(RecordingService recordings)
    {
        InitializeComponent();
        _recordings = recordings;
    }

    public override string Title => "Processing";

    /// <summary>Whether inference is running and its local tool files must remain untouched.</summary>
    internal bool IsRunning => _running;

    public override bool CanGoForward(WorkbenchContext context) => false;

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        if (!_started && context.Items.Count > 0)
        {
            _started = true;
            _ = RunAsync();
        }

        return Task.CompletedTask;
    }

    /// <summary>Releases the cancellation source owned by this page.</summary>
    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    /// <summary>Prepares the page for the next run (after "Start again").</summary>
    public void Reset()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _started = false;
        _running = false;
        StatusText.Text = "";
        ModelDownloadText.Text = "";
        LogText.Text = "";
        lock (_logLock)
        {
            _logPending.Clear();
        }

        Interlocked.Exchange(ref _logFlushScheduled, 0);
        StartAgainButton.IsEnabled = false;
        NameSpeakersButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
    }

    // -- the run -----------------------------------------------------------------

    private async Task RunAsync()
    {
        if (_context is not { } context)
        {
            return;
        }

        var whisper = Models.Resolve("whisper", context.WhisperModel ?? "ggml-base.bin");
        var llama = Models.Resolve("llama", context.LlamaModel ?? "Llama-3.2-1B-Instruct-Q4_K_M.gguf");
        WhisperEta.Text = context.WhisperApi.Enabled
            ? $"whisper API {context.WhisperApi.Model} — {context.WhisperApi.BaseUrl}"
            : "whisper " + whisper.Name + " — " + Estimate(whisper, context.WhisperBackend, context);
        LlamaEta.Text = context.LlamaApi.Enabled
            ? $"LLM API {context.LlamaApi.Model} — {context.LlamaApi.BaseUrl}"
            : "llama " + llama.Name + " — " + Estimate(llama, context.LlamaBackend, context);

        _running = true;
        _cts = new CancellationTokenSource();
        SetButtons();
        LogText.Text = "";
        StatusText.Text = PrivacyStatus(context);
        // the service logs the run's milestones (first line: "processing N recording(s) ...")

        try
        {
            // the recording's profile (language, VAD, whisper hint, speaker
            // attribution) overrides the run-wide values; models always come
            // from environment setup. Without a profile the run-wide language
            // and VAD-on defaults apply (see Profile.Resolve)
            var runPrompt = WhisperPrompt.Build(context.RecordingType, context.Dictionary);
            var done = await _recordings.ProcessItemsAsync(
                context.Items.Select(i =>
                {
                    var resolved = Profile.Resolve(
                        i.Settings, context.Profiles, runPrompt, context.Language,
                        context.SpeakerAttribution, context.AudioEnhance);
                    return i.Item with
                    {
                        Language = resolved.Language,
                        Vad = resolved.Vad,
                        InitialPrompt = resolved.InitialPrompt,
                        SummaryPrompt = resolved.Profile?.SummaryPrompt,
                        AttributeSpeakers = resolved.AttributeSpeakers,
                        AudioEnhance = resolved.AudioEnhance,
                        // spelling correction uses the environment's llama
                        // selection, just like the run's summarization default
                        Spelling = resolved.SpellingCorrection
                            ? new RecordingService.SpellingSettings(
                                llama, resolved.Profile?.Dictionary ?? context.Dictionary)
                            : null,
                    };
                }).ToList(),
                whisper, llama,
                runPrompt,
                context.SpeakerAttribution, context.HfToken,
                system: context.System, backend: context.LlamaBackend,
                cancellationToken: _cts.Token, nameSpeakers: NameSpeakersDuringRunAsync);
            StatusText.Text = $"All done — {done} recording(s) processed. "
                + $"Transcript and summary are next to the audio in {context.RecordingsDir}.";
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = 100;
            ProgressText.Text = "100%";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "cancelled - finished recordings are kept; run again to continue the rest.";
        }
        catch (Exception exc)
        {
            StatusText.Text = "Stopped: " + exc.Message;
            var hint = exc switch
            {
                                ProcessingException p => p.Hint,
                _ => "",
            };
            if (hint.Length > 0)
            {
                Log("hint: " + hint);
            }
        }
        finally
        {
            _running = false;
            _cts.Dispose();
            _cts = null;
            SetButtons();
        }
    }

    private static string PrivacyStatus(WorkbenchContext context)
    {
        if (!context.WhisperApi.Enabled && !context.LlamaApi.Enabled)
        {
            return "working ... this runs locally; nothing leaves the machine.";
        }

        if (context.WhisperApi.Enabled && context.LlamaApi.Enabled)
        {
            return $"working ... audio and transcripts are sent to the configured APIs ({context.WhisperApi.BaseUrl} / {context.LlamaApi.BaseUrl}).";
        }

        return context.WhisperApi.Enabled
            ? $"working ... audio is sent to {context.WhisperApi.BaseUrl}; summaries stay local."
            : $"working ... audio stays local; transcripts are sent to {context.LlamaApi.BaseUrl}.";
    }

    private static string Estimate(ModelInfo model, string backend, WorkbenchContext context)
    {
        var totalSeconds = context.Items.Count > 0
            && context.Items.All(i => i.DurationSeconds is { } d && d > 0)
            ? context.Items.Sum(i => i.DurationSeconds!.Value)
            : 0;
        double? minutes = totalSeconds > 0 ? totalSeconds / 60.0 : null;
        var estimate = Models.EstimateRun(model, minutes, backend) ?? model.Estimate(backend);
        return minutes is null ? estimate : $"{estimate} for {Models.FormatMinutes(minutes.Value)} of audio";
    }

    private void SetButtons()
    {
        StartAgainButton.IsEnabled = !_running;
        // naming is only possible once a run has produced speaker attributions
        NameSpeakersButton.IsEnabled = !_running && HasAttributedRecordings();
        CancelButton.IsEnabled = _running;
    }

    /// <summary>True when at least one item of the current run has a speaker attribution.</summary>
    private bool HasAttributedRecordings() =>
        _context is { } context && context.Items.Any(i => _recordings.SpeakerProfiles(i.Item.Id).Count > 0);

    // -- feedback from the service -------------------------------------------------

    public override void ShowMilestone(string line)
    {
        ModelDownloadText.Text = "";
        Log(line);
    }

    public override void ShowLogLine(string line) => Log(line);

    public override void ShowModelDownloadProgress(ModelDownloadProgress progress)
    {
        var total = progress.TotalBytes is { } totalBytes
            ? $" / {Provisioner.HumanSize(totalBytes)}"
            : "";
        var percent = Provisioner.Percent(progress.BytesDownloaded, progress.TotalBytes) is { } p
            ? $" ({p}%)"
            : "";
        ModelDownloadText.Text = $"Downloading {progress.Model.Name}: "
            + $"{Provisioner.HumanSize(progress.BytesDownloaded)}{total}{percent}";
    }

    public override void ShowProgress(double? percent)
    {
        if (percent is null)
        {
            ProgressBar.IsIndeterminate = true;
            ProgressBar.Value = 0;
            ProgressText.Text = "";
        }
        else
        {
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = Math.Clamp(percent.Value, 0.0, 100.0);
            ProgressText.Text = $"{(int)percent:0}%";
        }
    }

    // Milestones are few, but the verbose tool lines (ffmpeg, whisper, llama)
    // arrive from background threads at token rate; buffer them and flush as
    // one batch on the UI thread instead of re-laying-out per line.
    private void Log(string line)
    {
        lock (_logLock)
        {
            _logPending
                .Append('[')
                .Append(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture))
                .Append("] ")
                .Append(line)
                .Append(Environment.NewLine);
        }

        if (Interlocked.CompareExchange(ref _logFlushScheduled, 1, 0) != 0)
        {
            return; // a flush is already scheduled; it drains the whole buffer
        }

        DispatcherQueue.TryEnqueue(FlushLog);
    }

    private void FlushLog()
    {
        string batch;
        lock (_logLock)
        {
            batch = _logPending.ToString();
            _logPending.Clear();
        }

        if (batch.Length > 0)
        {
            LogText.Text += batch;
            LogScroll.ScrollToVerticalOffset(double.PositiveInfinity);
        }

        Interlocked.Exchange(ref _logFlushScheduled, 0);
        bool more;
        lock (_logLock)
        {
            more = _logPending.Length > 0;
        }

        if (more)
        {
            DispatcherQueue.TryEnqueue(FlushLog); // lines arrived during the flush
        }
    }

    // -- actions --------------------------------------------------------------------

    private void OnStartAgain(object sender, RoutedEventArgs e) => RestartRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Cancels the running job; finished recordings are kept.</summary>
    private void OnCancel(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        StatusText.Text = "cancelling ...";
        _cts?.Cancel();
    }

    /// <summary>
    /// Opens the speaker naming dialog for the attributed recordings of this
    /// run; saving stores the names (transcribe.json) and relabels the transcripts.
    /// </summary>
    private async void OnNameSpeakers(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context)
        {
            return;
        }

        var sections = context.Items
            .Select(i => SpeakerSection(context, i.Item.Id, i.Settings))
            .Where(s => s.Profiles.Count > 0)
            .ToList();
        await ShowSpeakerNamesAsync(sections, context, CancellationToken.None);
    }

    /// <summary>
    /// Marshals the service's post-attribution callback to the UI thread and
    /// keeps the pipeline paused until the naming dialog is dismissed.
    /// </summary>
    private Task NameSpeakersDuringRunAsync(string id, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (_context is { } context)
                {
                    var section = SpeakerSection(context, id);
                    if (section.Profiles.Count > 0)
                    {
                        await ShowSpeakerNamesAsync([section], context, cancellationToken);
                    }
                }

                completion.TrySetResult(true);
            }
            catch (Exception exc)
            {
                completion.TrySetException(exc);
            }
        }))
        {
            completion.TrySetException(new InvalidOperationException("the processing window is no longer available"));
        }

        return completion.Task;
    }

    private SpeakerNamesSection SpeakerSection(
        WorkbenchContext context, string id, FileSettings? settings = null)
    {
        var file = settings ?? AppState.LoadFileSettings(id, context.BaseDir);
        var saved = file?.Speakers
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        // the suggestions: the recording's profile pool (when it has one)
        // plus the names the recording already has
        var profile = file?.Profile is { } name
            ? context.Profiles.FirstOrDefault(p => p.Name == name)
            : null;
        var enhanced = Recordings.EnhancedAudioPath(context.RecordingsDir, id);
        var audioPath = File.Exists(enhanced) ? enhanced : Recordings.FindAudio(context.RecordingsDir, id);
        return new SpeakerNamesSection(
            id,
            _recordings.SpeakerProfiles(id),
            saved,
            SpeakerNaming.Options(profile?.Speakers, saved),
            audioPath);
    }

    private async Task ShowSpeakerNamesAsync(
        List<SpeakerNamesSection> sections,
        WorkbenchContext context,
        CancellationToken cancellationToken)
    {
        if (sections.Count == 0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var dialog = new SpeakerNamesDialog(sections)
        {
            XamlRoot = global::Transcribe.App.App.CurrentXamlRoot ?? XamlRoot,
        };
        dialog.NamesSaved += (_, names) => SaveSpeakerNames(names, context);
        using var registration = cancellationToken.Register(
            () => DispatcherQueue.TryEnqueue(dialog.Hide));
        await dialog.ShowAsync();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void SaveSpeakerNames(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> names,
        WorkbenchContext context)
    {
        foreach (var (id, speakerNames) in names)
        {
            var settings = AppState.LoadFileSettings(id, context.BaseDir) ?? new FileSettings();
            AppState.SaveFileSettings(
                id,
                settings with
                {
                    Speakers = speakerNames.ToDictionary(n => n.Key, n => n.Value, StringComparer.Ordinal),
                },
                context.BaseDir);

            try
            {
                _recordings.RelabelSpeakers(id);
                Log($"{id}: transcript relabeled with the speaker names");
            }
            catch (ProcessingException exc)
            {
                Log($"{id}: relabeling the transcript failed: {exc.Message}");
            }
        }
    }
}
