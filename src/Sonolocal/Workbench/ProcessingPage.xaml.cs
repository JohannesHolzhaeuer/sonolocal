using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sonolocal.Core;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace Sonolocal.App.Workbench;

/// <summary>
/// The run itself. Shows the current step and its output only: the step's
/// live text (the transcript while it is transcribed, attributed or
/// corrected; the summary while it is written) or, for a step without a
/// text output (the import, the audio improvement), the tool's lines. The
/// status line carries the newest milestone, the progress card the step's
/// progress and the model downloads. The run's buttons (details, speakers,
/// profile, start again, cancel) sit in the heading row at the top; returning
/// to the recordings is the title bar's microphone button (the main window
/// calls <see cref="ShowRecordingsAsync"/>, which cancels a running run first).
/// When everything is done, the card image is shown.
/// </summary>
public sealed partial class ProcessingPage : WorkbenchPage, IDisposable
{
    private readonly RecordingService _recordings;

    /// <summary>Raised when the user asks for the details of the recording whose step ran last.</summary>
    public event EventHandler<LibraryEntry>? DetailsRequested;

    // the thermal throttle: above the temperature limit (LimitBox, saved in
    // sonolocal.json) it first reduces the APU's power (the Windows power
    // step-down, PowerStepDown; the user's settings are kept in a recovery
    // file until the run's end) and pauses the tool process of the current
    // step (see ProcessControl) only as the safety net further above the
    // limit, until the hottest sensor cooled down; it takes its own
    // temperature samples for the duration of a run (RunAsync starts them
    // before the first tool and stops them when the run ends - which also
    // restores the user's power settings), so the limit holds whichever page
    // is shown
    private readonly ThermalThrottle _throttle = new(power: PowerStepDown.Create(AppPaths.BaseDir));

    // the current model download's estimate (speed, time left) for the bar and
    // the line under it (ShowModelDownloadProgress); the bar shows the
    // download's exact progress while the file comes in and the step's own
    // progress takes over afterwards (EndDownload)
    private readonly DownloadRate _downloadRate = new();
    private bool _downloading;

    // the throttle's hooks into the process runner (kept for the comparison at the end of a run)
    private readonly Action<Process> _onToolStarted;
    private readonly Action _onToolExited;

    // the machine's usage in the progress card (ResourceBars): read off the
    // UI thread every two seconds while the page is shown; every value's
    // history (two minutes) is drawn as a bar strip
    private readonly ResourceMonitor _resources = new();
    private readonly ResourceHistory _cpuHistory = new();
    private readonly ResourceHistory _ramHistory = new();
    private readonly ResourceHistory _gpuHistory = new();
    private readonly ResourceHistory _vramHistory = new();
    private readonly UsageBars _cpuBars;
    private readonly UsageBars _ramBars;
    private readonly UsageBars _gpuBars;
    private readonly UsageBars _vramBars;
    private readonly DispatcherTimer _resourceTimer;
    private int _resourceReadBusy;

    // the lines of the current step (its milestones and tool lines) arrive
    // from background threads at token rate; buffer them and flush as one
    // batch on the UI thread instead of re-laying-out per line
    private readonly object _logLock = new();
    private readonly StringBuilder _logPending = new();
    private int _logFlushScheduled;

    // the live text snapshots arrive from background threads too; only the
    // newest per output file is kept until the UI thread drains them
    private readonly object _liveLock = new();
    private readonly Dictionary<LiveOutputKind, LiveOutputUpdate> _livePending = new();
    private int _liveFlushScheduled;

    // the current step (see ShowStepStarted), the recording it runs for, and
    // the newest live snapshot per kind of that recording (UI thread only)
    private ProcessingStep? _step;
    private string? _stepRecordingId;
    private Dictionary<LiveOutputKind, LiveOutputUpdate> _liveLast = [];
    private Dictionary<ProcessingStep, string> _estimates = [];

    // the run's clock (elapsed time, the estimate of the whole run and of what
    // is left), created when a run starts (UI thread only)
    private RunTimer? _runTimer;
    private readonly DispatcherTimer _clockTimer;

    private WorkbenchContext? _context;
    private bool _started;
    private bool _running;
    private bool _retryAvailable;
    private CancellationTokenSource? _cts;
    private Task? _runTask;

    /// <summary>Raised when the user clicks "Start again".</summary>
    public event EventHandler? RestartRequested;

    /// <summary>Raised when the user returns to the recordings library (the title bar's microphone button).</summary>
    public event EventHandler? HomeRequested;

    public ProcessingPage(RecordingService recordings)
    {
        InitializeComponent();
        _recordings = recordings;
        _onToolStarted = _throttle.Attach;
        _onToolExited = _throttle.Detach;
        // a limit picked in the settings applies to this throttle (also in
        // the middle of a run); the box follows it - its own change only
        // re-selects its entry
        _throttle.LimitChanged += limit => DispatcherQueue.TryEnqueue(() => SelectLimit(limit));
        _cpuBars = new UsageBars(CpuBarsStrip, CpuBars);
        _ramBars = new UsageBars(RamBarsStrip, RamBars);
        _gpuBars = new UsageBars(GpuBarsStrip, GpuBars);
        _vramBars = new UsageBars(VramBarsStrip, VramBars);
        // A fixed element that changes its height (the status line wrapping)
        // re-sizes the flexible row: the page's own size does not change when
        // the row compensates, so it cannot be the trigger.
        HeadingPanel.SizeChanged += OnFixedElementSizeChanged;
        StatusBox.SizeChanged += OnFixedElementSizeChanged;
        ProgressCard.SizeChanged += OnFixedElementSizeChanged;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        _resourceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _resourceTimer.Tick += (_, _) => _ = RefreshResourcesAsync();
        // the clock ticks every second (the usage probes are the expensive part
        // and keep their two-second rhythm)
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => RefreshClock();
    }

    public override string Title => "Processing";

    /// <summary>Whether inference is running and its local tool files must remain untouched.</summary>
    internal bool IsRunning => _running;

    /// <summary>The run's temperature limit owner (shared with the settings' temperature section).</summary>
    internal ThermalThrottle Throttle => _throttle;

    public override bool CanGoForward(WorkbenchContext context) => false;

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        // the list (once) from the limit in effect - the saved one, applied
        // when the main window was created - and the box shows it; the box
        // applies a later selection to the throttle itself
        if (LimitBox.Items.Count == 0)
        {
            LimitBox.ItemsSource = ThermalThrottle.LimitOptions(_throttle.Limit);
            SelectLimit(_throttle.Limit);
        }

        if (!_started && context.Items.Count > 0)
        {
            _started = true;
            _runTask = RunAsync();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Sizes the output pane from the height the fixed elements leave inside
    /// the page viewport, so a page that fills the viewport shows everything
    /// without an inner element growing beyond it. The row's minimum keeps the
    /// pane usable on a small window; the page then grows beyond the viewport
    /// and the window scrolls instead of clipping.
    /// </summary>
    private void SizeFlexibleRows()
    {
        const double outputMinimum = 150;
        // the heading row carries the buttons, so it is the only row whose
        // height the buttons could change (the three row gaps come on top)
        var fixedHeight = HeadingPanel.ActualHeight + StatusBox.ActualHeight + ProgressCard.ActualHeight
            + (3 * LayoutRoot.RowSpacing);
        // MinHeight follows the page viewport (MainWindow binds it); the page's
        // own size is not used because it grows when the row leaves the viewport.
        var available = MinHeight - fixedHeight;
        var output = Math.Max(outputMinimum, available);
        if (OutputRow.Height.Value != output)
        {
            OutputRow.Height = new GridLength(output);
        }
    }

    private void OnLayoutSizeChanged(object sender, SizeChangedEventArgs e) => SizeFlexibleRows();

    private void OnFixedElementSizeChanged(object sender, SizeChangedEventArgs e) => SizeFlexibleRows();

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        SizeFlexibleRows();
        // the usage line follows the processing while the page is shown; the
        // first sample starts the utilization rates (they need two samples)
        _resourceTimer.Start();
        _clockTimer.Start();
        _ = RefreshResourcesAsync();
        RefreshClock();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _resourceTimer.Stop();
        _clockTimer.Stop();
    }

    /// <summary>
    /// Applies the temperature limit the user picked: the throttle compares
    /// the hottest sensor with it (a paused tool runs again without a
    /// limit), and it is saved in sonolocal.json.
    /// </summary>
    private void OnLimitChanged(object sender, SelectionChangedEventArgs e)
    {
        // the box shows the limit in effect when the section loads: that
        // selection is not a change (the event may arrive after the load)
        if (LimitBox.SelectedItem is not TemperatureLimitChoice item || item.Limit == _throttle.Limit)
        {
            return;
        }

        var limit = item.Limit;
        _throttle.Limit = limit;
        if (_context is not { } context)
        {
            return;
        }

        AppState.SaveMaxTemperature(limit, context.BaseDir);
    }

    /// <summary>Shows the throttle's limit in the box (it changed elsewhere), without saving it again.</summary>
    private void SelectLimit(int? limit) => LimitBox.SelectedItem = TemperatureLimitChoice.Of(limit);

    /// <summary>
    /// Shows the run's clock: the time elapsed since the run started and - as
    /// long as a step is still estimated - the estimated complete duration of
    /// the run and the time left. A finished run shows its elapsed time.
    /// </summary>
    private void RefreshClock()
    {
        if (_runTimer is not { } timer || !timer.IsStarted)
        {
            ClockText.Text = "";
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var elapsed = "Elapsed " + RunTimer.Format(timer.ElapsedSeconds(now));
        ClockText.Text = timer.HasEstimate
            ? $"{elapsed} — total ≈ {RunTimer.Format(timer.TotalSeconds(now))} — left ≈ {RunTimer.Format(timer.RemainingSeconds(now))}"
            : elapsed;
    }

    /// <summary>
    /// Refreshes the usage bars (CPU, RAM, GPU, GPU memory): the probes run
    /// off the UI thread; a tick while a read is still running is skipped.
    /// Every sample joins its value's history, which the bars show.
    /// </summary>
    private async Task RefreshResourcesAsync()
    {
        if (Interlocked.CompareExchange(ref _resourceReadBusy, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var usage = await Task.Run(() => _resources.Read());
            var fractions = usage.Fractions();
            _cpuHistory.Add(fractions.Cpu);
            _ramHistory.Add(fractions.Ram);
            _gpuHistory.Add(fractions.Gpu);
            _vramHistory.Add(fractions.Vram);
            _cpuBars.Show(_cpuHistory.Samples());
            _ramBars.Show(_ramHistory.Samples());
            _gpuBars.Show(_gpuHistory.Samples());
            _vramBars.Show(_vramHistory.Samples());
            CpuLabel.Text = "CPU " + usage.Cpu();
            RamLabel.Text = "RAM " + usage.Ram();
            GpuLabel.Text = "GPU " + usage.Gpu();
            VramLabel.Text = usage.Vram();
            ResourceBars.Visibility = Visibility.Visible;
            // while a run lasts the throttle's own sampling decides with the
            // temperatures (it keeps going when another page is shown) and
            // reports its last status; between runs this sample ticks it, so
            // the line follows the readings shown
            var thermal = _running ? _throttle.Status : _throttle.Tick(usage.Temperatures);
            ThermalText.Text = thermal?.Describe() ?? "";
            ThermalRow.Visibility = Visibility.Visible;
        }
        finally
        {
            Interlocked.Exchange(ref _resourceReadBusy, 0);
        }
    }

    /// <summary>Empties the usage bars (the next run starts with an empty chart).</summary>
    private void ClearResources()
    {
        _cpuHistory.Clear();
        _ramHistory.Clear();
        _gpuHistory.Clear();
        _vramHistory.Clear();
        _cpuBars.Show([]);
        _ramBars.Show([]);
        _gpuBars.Show([]);
        _vramBars.Show([]);
        ThermalText.Text = "";
        ResourceBars.Visibility = Visibility.Collapsed;
    }

    /// <summary>Releases the cancellation source owned by this page.</summary>
    public void Dispose()
    {
        _throttle.Dispose();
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
        _retryAvailable = false;
        _runTask = null;
        StatusText.Text = "";
        ModelDownloadText.Text = "";
        RecordingText.Text = "";
        StepTitle.Text = "Output";
        StepDetail.Text = "";
        OutputText.Text = "";
        FinishedText.Text = "";
        FinishedBox.Visibility = Visibility.Collapsed;
        ErrorsTitle.Text = "";
        ErrorsText.Text = "";
        ErrorsBox.Visibility = Visibility.Collapsed;
        SummaryImage.Source = null;
        SummaryImage.Visibility = Visibility.Collapsed;
        _step = null;
        _stepRecordingId = null;
        _runTimer = null;
        ClockText.Text = "";
        _liveLast = [];
        lock (_logLock)
        {
            _logPending.Clear();
        }

        lock (_liveLock)
        {
            _livePending.Clear();
        }

        Interlocked.Exchange(ref _logFlushScheduled, 0);
        Interlocked.Exchange(ref _liveFlushScheduled, 0);
        SetStartAgainText("Start again");
        StartAgainButton.IsEnabled = false;
        DetailsButton.IsEnabled = false;
        ProfileButton.IsEnabled = false;
        NameSpeakersButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        ClearResources();
    }

    // -- the run -----------------------------------------------------------------

    private async Task RunAsync()
    {
        if (_context is not { } context)
        {
            return;
        }

        _retryAvailable = false;
        _running = true;
        var cts = new CancellationTokenSource();
        _cts = cts;
        // the throttle follows the tools of this run from its very start (a
        // tool that started before it listened would never be paused) and
        // samples the temperatures itself while the run lasts (every two
        // seconds, like the usage line)
        ProcessControl.Started = _onToolStarted;
        ProcessControl.Exited = _onToolExited;
        var sampling = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        _ = Task.Run(() => _throttle.SampleAsync(_resources.ReadTemperatures, TimeSpan.FromSeconds(2), sampling.Token));
        SetButtons();
        ModelDownloadText.Text = "";

        try
        {
            // the saved selection wins (the settings page may have changed it
            // since the start) and the sign-in token is renewed before a search
            // model's download needs it; the fresh settings are shared
            var settings = await FreshHuggingFaceAsync(context, cts.Token);
            context.WhisperModel = settings?.WhisperModel ?? context.WhisperModel;
            context.LlamaModel = settings?.LlamaModel ?? context.LlamaModel;
            context.HubModels = settings?.HubModels ?? [];
            var whisper = Models.Resolve("whisper", context.WhisperModel ?? "ggml-base.bin", context.HubModels);
            var llama = Models.Resolve("llama", context.LlamaModel ?? "Llama-3.2-1B-Instruct-Q4_K_M.gguf", context.HubModels);
            // the optional Transcribe 2 engine: its model is an environment
            // setting like the others, the profile of a recording selects it
            var transcribe = Models.Resolve(
                Transcribe2.Family, settings?.TranscribeModel ?? Models.TranscribeModels[0].File, context.HubModels);

            // the service logs the run's milestones (first line: "processing N recording(s) ...")
            // the recording's profile (language, VAD, whisper hint, transcriber,
            // speaker attribution) overrides the run-wide values; models always
            // come from environment setup. Without a profile the language is
            // detected and the VAD-on defaults apply (see Profile.Resolve)
            var runPrompt = WhisperPrompt.Build(context.RecordingType, context.Dictionary);
            var items = context.Items.Select(i =>
            {
                var resolved = Profile.Resolve(
                    i.Settings, context.Profiles, runPrompt,
                    context.SpeakerAttribution, context.AudioEnhance);
                return i.Item with
                {
                    Language = resolved.Language,
                    Vad = resolved.Vad,
                    InitialPrompt = resolved.InitialPrompt,
                    SummaryPrompt = resolved.Profile?.SummaryPrompt,
                    SummaryLanguage = context.SummaryLanguage,
                    SpeakerCount = resolved.Profile?.SpeakerCount,
                    AttributeSpeakers = resolved.AttributeSpeakers,
                    AudioEnhance = resolved.AudioEnhance,
                    Transcriber = resolved.Transcriber,
                    // spelling correction uses the environment's llama
                    // selection, just like the run's summarization default
                    Spelling = resolved.SpellingCorrection
                        ? new RecordingService.SpellingSettings(
                            llama, resolved.Profile?.Dictionary ?? context.Dictionary)
                        : null,
                };
            }).ToList();
            _estimates = new Dictionary<ProcessingStep, string>
            {
                [ProcessingStep.Transcribe] = TranscribeEstimate(context.Items, items, whisper, transcribe, context),
                [ProcessingStep.Summarize] = "llama " + llama.Name + " — " + Estimate(llama, context.LlamaBackend, context),
            };
            RecordingText.Text = string.Join(", ", context.Items.Select(i => i.Label));

            // the run's clock: the steps still to do with their estimates (the
            // audio length comes from the recordings directory, or for a file the
            // run imports from that file)
            _runTimer = new RunTimer(ProcessingEstimate.ForRun(
                items.Select(i => (
                    i.Id, i.SourceFile, i.AudioEnhance,
                    i.AttributeSpeakers ?? context.SpeakerAttribution, i.Spelling is not null,
                    i.Transcriber == Transcribe2.Engine ? transcribe : null)),
                context.RecordingsDir, whisper, llama, context.WhisperBackend, context.LlamaBackend));
            _runTimer.Start(DateTimeOffset.UtcNow);
            RefreshClock();

            var done = await _recordings.ProcessItemsAsync(
                items,
                whisper, llama,
                runPrompt,
                context.SpeakerAttribution, context.HfToken,
                system: context.System, backend: context.LlamaBackend,
                cancellationToken: cts.Token, nameSpeakers: NameSpeakersDuringRunAsync, transcribe: transcribe);
            if (!ReferenceEquals(_cts, cts))
            {
                return; // the recordings button already cancelled/reset this run
            }

            var hasPicture = await ShowSummaryImageAsync(context);
            StatusText.Text = $"All done — {done} recording(s) processed. "
                + (hasPicture
                    ? "Transcript, summary, card picture (summary.png) and PDF (summary.pdf) are next to the audio in "
                    : "Transcript and summary are next to the audio in ")
                + $"{context.RecordingsDir}.";
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = 100;
            ProgressText.Text = "100%";
        }
        catch (OperationCanceledException)
        {
            if (!ReferenceEquals(_cts, cts))
            {
                return;
            }

            _retryAvailable = true;
            StatusText.Text = "cancelled - finished recordings are kept; Retry resumes the rest.";
        }
        catch (Exception exc)
        {
            if (!ReferenceEquals(_cts, cts))
            {
                return;
            }

            _retryAvailable = true;
            StatusText.Text = "Stopped: " + exc.Message;
            var hint = exc switch
            {
                ProcessingException p => p.Hint,
                _ => "",
            };
            if (hint.Length > 0)
            {
                OutputText.Text = (OutputText.Text.Length > 0 ? OutputText.Text + "\n" : "") + "hint: " + hint;
            }
        }
        finally
        {
            _running = false; // the page's own samples tick the throttle again from now on
            _throttle.Detach(); // resumes a tool the last sample paused
            if (ReferenceEquals(ProcessControl.Started, _onToolStarted))
            {
                ProcessControl.Started = null;
                ProcessControl.Exited = null;
            }

            sampling.Cancel();
            _runTimer?.Finish();
            RefreshClock();
            cts.Dispose();
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
                _running = false;
                SetButtons();
            }
        }
    }

    /// <summary>
    /// The recording whose step ran last (else the run's last item): the one
    /// whose card image is shown at the end and whose details "Show details"
    /// opens.
    /// </summary>
    private string? LastRecordingId => _stepRecordingId
        ?? (_context is { Items.Count: > 0 } context ? context.Items[^1].Item.Id : null);

    /// <summary>
    /// Shows the rendered summary card (<c>summary.png</c>) under the output
    /// once the run is done: the card of the recording whose step ran last
    /// (or the last item when nothing was announced), when it has one. The
    /// image is decoded from memory so the file stays writable for the next
    /// run. Returns whether a picture was shown.
    /// </summary>
    private async Task<bool> ShowSummaryImageAsync(WorkbenchContext context)
    {
        try
        {
            SummaryImage.Source = null;
            SummaryImage.Visibility = Visibility.Collapsed;
            var id = LastRecordingId;
            var imagePath = id is null ? null : Recordings.SummaryImagePath(context.RecordingsDir, id);
            if (imagePath is null || !File.Exists(imagePath))
            {
                return false;
            }

            using var memory = new InMemoryRandomAccessStream();
            using (var file = File.OpenRead(imagePath))
            {
                await file.CopyToAsync(memory.AsStreamForWrite());
            }

            memory.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(memory);
            SummaryImage.Source = bitmap;
            SummaryImage.Visibility = Visibility.Visible;
            OutputScroll.ScrollToVerticalOffset(double.PositiveInfinity);
            return true;
        }
        catch (Exception)
        {
            // the picture is a bonus: a run that is done stays done
            return false;
        }
    }

    /// <summary>
    /// The saved settings for this run, with a renewed Hugging Face sign-in:
    /// a token about to expire is renewed and the new one saved before the
    /// download of a searched model needs it (the token goes to the context,
    /// which the service reads when a download starts). A failed renewal is
    /// reported as a milestone and the run goes on with the saved token; a
    /// cancellation propagates.
    /// </summary>
    private async Task<AppSettings?> FreshHuggingFaceAsync(WorkbenchContext context, CancellationToken cancellationToken)
    {
        AppSettings? settings = null;
        try
        {
            settings = AppState.Load(context.BaseDir);
            var fresh = settings is not null && HuggingFaceAccount.NeedsRefresh(settings, DateTimeOffset.Now)
                ? await new HuggingFaceAccount().EnsureFreshAsync(settings, cancellationToken)
                : settings;
            if (fresh is not null && !ReferenceEquals(fresh, settings))
            {
                AppState.Save(fresh, context.BaseDir);
            }

            context.HfToken = fresh?.HfToken;
            return fresh;
        }
        catch (Exception exc) when (exc is not OperationCanceledException)
        {
            ShowMilestone($"The Hugging Face sign-in could not be renewed ({exc.Message}) - the run continues with the saved token.");
            context.HfToken = settings?.HfToken ?? context.HfToken;
            return settings;
        }
    }

    private static string Estimate(ModelInfo model, string backend, WorkbenchContext context) =>
        Estimate(model, backend, context, _ => true);

    /// <summary>
    /// The estimate line of a model over the audio of the items <paramref
    /// name="filter"/> selects (<see langword="null"/> minutes: unknown
    /// audio length, the estimate per 10 minutes is shown instead).
    /// </summary>
    private static string Estimate(ModelInfo model, string backend, WorkbenchContext context, Func<WorkbenchItem, bool> filter)
    {
        var selected = context.Items.Where(filter).ToList();
        var totalSeconds = selected.Count > 0
            && selected.All(i => i.DurationSeconds is { } d && d > 0)
            ? selected.Sum(i => i.DurationSeconds!.Value)
            : 0;
        double? minutes = totalSeconds > 0 ? totalSeconds / 60.0 : null;
        var estimate = Models.EstimateRun(model, minutes, backend) ?? model.Estimate(backend);
        return minutes is null ? estimate : $"{estimate} for {Models.FormatMinutes(minutes.Value)} of audio";
    }

    /// <summary>
    /// The estimate line of the transcription step: the engine (and model)
    /// the run's recordings transcribe with - whisper, Transcribe 2, or both
    /// when the profiles of the recordings differ (each over its own audio).
    /// </summary>
    private static string TranscribeEstimate(
        List<WorkbenchItem> source, List<RecordingService.WorkItem> items, ModelInfo whisper, ModelInfo transcribe, WorkbenchContext context)
    {
        var pairs = source.Zip(items, (i, item) => (Item: i, Transcriber: item.Transcriber)).ToList();
        var lines = new List<string>();
        var whisperItems = pairs.Where(p => p.Transcriber != Transcribe2.Engine).Select(p => p.Item).ToList();
        if (whisperItems.Count > 0)
        {
            lines.Add("whisper " + whisper.Name + " — " + Estimate(whisper, context.WhisperBackend, context, whisperItems.Contains));
        }

        var transcribeItems = pairs.Where(p => p.Transcriber == Transcribe2.Engine).Select(p => p.Item).ToList();
        if (transcribeItems.Count > 0)
        {
            lines.Add("Transcribe 2 " + transcribe.Name + " — " + Estimate(transcribe, context.LlamaBackend, context, transcribeItems.Contains));
        }

        return string.Join(" | ", lines);
    }

    private void SetButtons()
    {
        SetStartAgainText(_retryAvailable ? "Retry" : "Start again");
        StartAgainButton.IsEnabled = !_running;
        // the details of the processed recording can be opened once the run
        // ended (done, stopped or cancelled: the details show what exists)
        DetailsButton.IsEnabled = !_running && _context is { Items.Count: > 0 };
        // the profile can be changed between runs (Retry applies the new
        // settings to the steps that still run)
        ProfileButton.IsEnabled = !_running && _context is { Items.Count: > 0 };
        // naming is only possible once a run has produced speaker attributions
        NameSpeakersButton.IsEnabled = !_running && HasAttributedRecordings();
        CancelButton.IsEnabled = _running;
    }

    /// <summary>
    /// The text of the "Start again" button ("Retry" when a failed step can be
    /// retried); the button's UI Automation name follows the text, as its
    /// icon plus text block give it no name of their own.
    /// </summary>
    private void SetStartAgainText(string text)
    {
        StartAgainText.Text = text;
        AutomationProperties.SetName(StartAgainButton, text);
    }

    /// <summary>True when at least one item of the current run has a speaker attribution.</summary>
    private bool HasAttributedRecordings() =>
        _context is { } context && context.Items.Any(i => _recordings.SpeakerProfiles(i.Item.Id).Count > 0);

    // -- feedback from the service -------------------------------------------------

    /// <summary>The step's label and the kind of text it streams (null: its lines are shown instead).</summary>
    private static (string Label, LiveOutputKind? Kind) StepView(ProcessingStep step) => step switch
    {
        ProcessingStep.Import => ("Importing audio", null),
        ProcessingStep.Enhance => ("Improving audio", null),
        ProcessingStep.Transcribe => ("Transcript", LiveOutputKind.Transcript),
        ProcessingStep.Attribute => ("Speaker attribution", LiveOutputKind.Transcript),
        ProcessingStep.Correct => ("Spelling correction", LiveOutputKind.Transcript),
        _ => ("Summary", LiveOutputKind.Summary),
    };

    /// <summary>
    /// Switches the pane to the step that is about to run: the previous
    /// step's output makes room for this step's (the text it continues when
    /// it has one — a resumed transcript or an existing summary).
    /// </summary>
    public override void ShowStepStarted(ProcessingStepUpdate update)
    {
        EndDownload();
        var (label, kind) = StepView(update.Step);
        if (_stepRecordingId != update.RecordingId)
        {
            // another recording than the current step's: its text is history
            _liveLast.Clear();
        }

        _step = update.Step;
        _stepRecordingId = update.RecordingId;
        _runTimer?.StepStarted(update.Step, DateTimeOffset.UtcNow);
        RefreshClock();
        StepTitle.Text = $"{label} — {update.RecordingId}";
        StepDetail.Text = _estimates.TryGetValue(update.Step, out var estimate) ? estimate : "";
        SummaryImage.Source = null;
        SummaryImage.Visibility = Visibility.Collapsed;
        if (kind is { } k && _liveLast.TryGetValue(k, out var last))
        {
            ShowOutput(last);
        }
        else
        {
            ShowOutput(new LiveOutputUpdate(update.RecordingId, LiveOutputKind.Transcript, ""));
        }
    }

    /// <summary>
    /// Shows a text snapshot. Its finished prefix (the corrected part of a
    /// transcript while the spelling correction runs) is highlighted; the
    /// rest follows below it.
    /// </summary>
    private void ShowOutput(LiveOutputUpdate update)
    {
        ShowErrors(update);
        var finished = update.FinishedLength is { } length ? Math.Clamp(length, 0, update.Text.Length) : 0;
        if (finished > 0)
        {
            FinishedText.Text = update.Text[..finished];
            FinishedBox.Visibility = Visibility.Visible;
            OutputText.Text = update.Text[finished..];
            // Follow the writing position, not the end of the text: the
            // boundary between the corrected part and the rest stays in
            // view (the end of the corrected part at 60 % of the pane height,
            // the not yet corrected text below it). The heights are read
            // after a layout pass, so they reflect the text just shown.
            OutputScroll.UpdateLayout();
            OutputScroll.ScrollToVerticalOffset(Math.Max(0, FinishedBox.ActualHeight - (OutputScroll.ViewportHeight * 0.6)));
            return;
        }

        FinishedText.Text = "";
        FinishedBox.Visibility = Visibility.Collapsed;
        OutputText.Text = update.Text;
        OutputScroll.ScrollToVerticalOffset(double.PositiveInfinity);
    }

    /// <summary>
    /// Shows the spelling errors the update reports (the spelling correction
    /// step) above the transcript - one line per error, the transcript's text
    /// and its correction - or hides the list when the update reports none.
    /// The list grows while the correction writes; once the whole transcript
    /// is corrected the title says so.
    /// </summary>
    private void ShowErrors(LiveOutputUpdate update)
    {
        if (update.Corrections is not { } errors)
        {
            ErrorsBox.Visibility = Visibility.Collapsed;
            return;
        }

        var done = update.FinishedLength >= update.Text.Length;
        if (errors.Count == 0)
        {
            ErrorsTitle.Text = done ? "Spelling errors found: none" : "Spelling errors found so far: none";
            ErrorsText.Text = "";
        }
        else
        {
            ErrorsTitle.Text = done
                ? $"Spelling errors found: {errors.Count}"
                : $"Spelling errors found so far: {errors.Count}";
            // an empty side is a word the correction inserted or removed
            ErrorsText.Text = string.Join(Environment.NewLine, errors.Select(error =>
                $"{(error.Original is "" ? "(nothing)" : error.Original)} → {(error.Corrected is "" ? "(nothing)" : error.Corrected)}"));
        }

        ErrorsBox.Visibility = Visibility.Visible;
    }

    /// <summary>The newest milestone is the status line; a step without a text output shows it in the pane too.</summary>
    public override void ShowMilestone(string line)
    {
        ModelDownloadText.Text = "";
        // a new line of the run: the next download (another file, a retry)
        // starts with a fresh estimate
        EndDownload();
        StatusText.Text = line;
        Log(line);
    }

    /// <summary>A step without a text output shows the tool's lines in its pane.</summary>
    public override void ShowLogLine(string line)
    {
        EndDownload(); // the tool runs: its output replaces the download's progress
        Log(line);
    }

    /// <summary>
    /// A model download's progress: the bar shows the file's exact progress
    /// (it spins while the server does not tell the size) and the line under
    /// it the bytes, the percentage, the speed and the time left.
    /// </summary>
    public override void ShowModelDownloadProgress(ModelDownloadProgress progress)
    {
        _downloading = true;
        _downloadRate.Update(progress);
        var percent = Provisioner.Percent(progress.BytesDownloaded, progress.TotalBytes);
        ProgressBar.IsIndeterminate = percent is null;
        ProgressBar.Value = percent ?? 0;
        ProgressText.Text = percent is { } p ? $"{p}%" : "";
        ModelDownloadText.Text = $"Downloading {progress.Model.Name}: {_downloadRate.Describe()}";
    }

    /// <summary>
    /// Hands the bar back to the step once a download ended (the step's own
    /// progress follows); nothing is shown while no download runs.
    /// </summary>
    private void EndDownload()
    {
        if (!_downloading)
        {
            return;
        }

        _downloading = false;
        _downloadRate.Clear();
        ProgressBar.IsIndeterminate = true;
        ProgressBar.Value = 0;
        ProgressText.Text = "";
    }

    /// <summary>
    /// Queues only the newest snapshot per output file. Tool chunks arrive on
    /// worker threads; the DispatcherQueue drains them as one UI update.
    /// </summary>
    public override void ShowLiveOutput(LiveOutputUpdate update)
    {
        lock (_liveLock)
        {
            if (_livePending.Values.FirstOrDefault() is { } pending
                && pending.RecordingId != update.RecordingId)
            {
                _livePending.Clear(); // do not mix two recordings in one batch
            }

            _livePending[update.Kind] = update;
        }

        if (Interlocked.CompareExchange(ref _liveFlushScheduled, 1, 0) == 0)
        {
            DispatcherQueue.TryEnqueue(FlushLiveOutput);
        }
    }

    private void FlushLiveOutput()
    {
        List<LiveOutputUpdate> batch;
        lock (_liveLock)
        {
            batch = [.. _livePending.Values];
            _livePending.Clear();
        }

        if (batch.Count > 0)
        {
            EndDownload(); // the tool writes its output: the download is over
            var id = batch[0].RecordingId;
            var shownKind = _step is { } step ? StepView(step).Kind : null;
            foreach (var update in batch)
            {
                if (_stepRecordingId != id)
                {
                    // the recording's first output before its step was
                    // announced: the previous recording's text is history
                    _liveLast.Clear();
                    _stepRecordingId = id;
                }

                _liveLast[update.Kind] = update;
                if (update.Kind == shownKind)
                {
                    ShowOutput(update);
                }
            }
        }

        Interlocked.Exchange(ref _liveFlushScheduled, 0);
        bool more;
        lock (_liveLock)
        {
            more = _livePending.Count > 0;
        }

        if (more && Interlocked.CompareExchange(ref _liveFlushScheduled, 1, 0) == 0)
        {
            DispatcherQueue.TryEnqueue(FlushLiveOutput);
        }
    }

    public override void ShowProgress(double? percent)
    {
        EndDownload(); // the step's own progress replaces the download's
        _runTimer?.StepProgress(percent, DateTimeOffset.UtcNow); // the step's pace for the estimate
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

    /// <summary>Appends the buffered lines to the pane while the current step has no text output.</summary>
    private void FlushLog()
    {
        string batch;
        lock (_logLock)
        {
            batch = _logPending.ToString();
            _logPending.Clear();
        }

        if (batch.Length > 0 && _step is { } step && StepView(step).Kind is null)
        {
            OutputText.Text += batch;
            OutputScroll.ScrollToVerticalOffset(double.PositiveInfinity);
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

    /// <summary>
    /// Returns to the recordings library, as the title bar's microphone button
    /// asks for it: a running run is cancelled first and awaited - the page
    /// waits for the pipeline and the tool process to finish their cleanup -
    /// then <see cref="HomeRequested"/> is raised (the main window shows the
    /// library).
    /// </summary>
    public async Task ShowRecordingsAsync()
    {
        CancelButton.IsEnabled = false;
        StatusText.Text = "cancelling and returning to recordings ...";
        _cts?.Cancel();
        try
        {
            // this is also the serialization boundary: a new run can only be
            // selected after the old pipeline/subprocess has finished cleanup.
            if (_runTask is not null)
            {
                await _runTask;
            }
        }
        finally
        {
            HomeRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnStartAgain(object sender, RoutedEventArgs e)
    {
        if (_retryAvailable)
        {
            _runTask = RunAsync(); // keep the selections; idempotent steps resume where they stopped
            return;
        }

        RestartRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Opens the details of the recording whose step ran last. Its entry is
    /// read again (the run changed its files), off the UI thread; a recording
    /// that is gone meanwhile (deleted in Explorer) is reported.
    /// </summary>
    private async void OnDetails(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context || LastRecordingId is not { } id)
        {
            return;
        }

        var entry = await Task.Run(() => RecordingLibrary.Find(
            context.RecordingsDir, id, context.BaseDir, context.Profiles,
            context.AudioEnhance, context.SpeakerAttribution));
        if (entry is null)
        {
            StatusText.Text = $"{id}: the recording is no longer in {context.RecordingsDir}.";
            return;
        }

        DetailsRequested?.Invoke(this, entry);
    }

    /// <summary>Cancels the running job; finished recordings are kept.</summary>
    private void OnCancel(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        StatusText.Text = "cancelling ...";
        _cts?.Cancel();
    }

    /// <summary>
    /// Opens the speaker naming dialog for the attributed recordings of this
    /// run; saving stores the names (sonolocal.json) and relabels the transcripts.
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
    /// Lets the user change the profile of the run's recordings: its settings
    /// decide what the leftover steps run with (language, attribution,
    /// spelling correction, enhancement, summary prompt). Completed steps are
    /// kept; "Retry" applies the new choice. "Manage profiles ..." opens the
    /// profiles page over the processing page.
    /// </summary>
    private async void OnChangeProfile(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context || context.Items.Count == 0)
        {
            return;
        }

        var choices = FileList.Choices(context.Profiles);
        var rows = new StackPanel { Spacing = 12 };
        var boxes = new List<(WorkbenchItem Item, ComboBox Box)>();
        foreach (var item in context.Items)
        {
            var row = new StackPanel { Spacing = 4 };
            row.Children.Add(new TextBlock { Text = item.Item.Id, FontSize = 13 });
            var box = new ComboBox
            {
                Width = 320,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            foreach (var choice in choices)
            {
                box.Items.Add(choice);
            }

            // preselect what the next run would use
            box.SelectedItem = FileList.ChoiceFor(item.Settings.Profile, choices);
            row.Children.Add(box);
            rows.Children.Add(row);
            boxes.Add((item, box));
        }

        var dialog = new ContentDialog
        {
            XamlRoot = global::Sonolocal.App.App.CurrentXamlRoot ?? XamlRoot,
            Title = "Profile of the recordings",
            Content = rows,
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Manage profiles ...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await Dialogs.ShowAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            foreach (var (item, box) in boxes)
            {
                var profile = (box.SelectedItem as WorkbenchItem.ProfileChoice)?.Name;
                FileList.SaveProfile(context, item.Item.Id, profile);
                item.Settings.Profile = profile;
            }

            StatusText.Text = "profile saved - Retry runs the leftover steps with the new settings";
        }
        else if (result == ContentDialogResult.Secondary)
        {
            RequestNewProfile();
        }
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
            XamlRoot = global::Sonolocal.App.App.CurrentXamlRoot ?? XamlRoot,
        };
        dialog.NamesSaved += (_, names) => SaveSpeakerNames(names, context);

        // The token drops a dialog that is still waiting for an open dialog to
        // close and hides one that is open: the hide is registered when the
        // dialog opens, so a dialog that never opened is not hidden.
        CancellationTokenRegistration closeOnCancel = default;
        dialog.Opened += (_, _) => closeOnCancel = cancellationToken.Register(
            () => DispatcherQueue.TryEnqueue(dialog.Hide));
        try
        {
            await Dialogs.ShowAsync(dialog, cancellationToken);
        }
        finally
        {
            await closeOnCancel.DisposeAsync();
        }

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
                StatusText.Text = $"{id}: transcript relabeled with the speaker names";
            }
            catch (ProcessingException exc)
            {
                StatusText.Text = $"{id}: relabeling the transcript failed: {exc.Message}";
            }
        }
    }

    /// <summary>
    /// The bar strip of one usage value in the progress card: a bar per
    /// sample of the value's history (<see cref="ResourceHistory.Capacity"/>
    /// slots) drawn in the strip's pixels (a bar fills three quarters of its
    /// slot; its height is the fraction of the strip's height). The newest
    /// sample is the rightmost bar, so the strip fills up from the right
    /// edge; a gap (a sample that could not be read) leaves its slot empty.
    /// The bars are laid out again when the strip changes its size.
    /// </summary>
    private sealed class UsageBars
    {
        private readonly RectangleGeometry[] _bars = new RectangleGeometry[ResourceHistory.Capacity];
        private readonly Canvas _strip;
        private IReadOnlyList<double?> _samples = [];

        /// <param name="strip">The canvas that gives the bars their size.</param>
        /// <param name="path">The shape that carries the bars (one geometry).</param>
        public UsageBars(Canvas strip, Microsoft.UI.Xaml.Shapes.Path path)
        {
            _strip = strip;
            var group = new GeometryGroup();
            for (var i = 0; i < _bars.Length; i++)
            {
                _bars[i] = new RectangleGeometry();
                group.Children.Add(_bars[i]);
            }

            path.Data = group;
            strip.SizeChanged += (_, _) => Layout();
        }

        /// <summary>Shows the samples (oldest first; at most <see cref="ResourceHistory.Capacity"/>).</summary>
        public void Show(IReadOnlyList<double?> samples)
        {
            _samples = samples;
            Layout();
        }

        private void Layout()
        {
            var width = _strip.ActualWidth;
            var height = _strip.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return; // not laid out yet: the size change lays the bars out
            }

            var slot = width / ResourceHistory.Capacity;
            var first = ResourceHistory.Capacity - _samples.Count;
            for (var i = 0; i < _bars.Length; i++)
            {
                var index = i - first;
                var fraction = index >= 0 ? _samples[index] : null;
                _bars[i].Rect = fraction is { } f
                    ? new Rect((i + 0.125) * slot, height - (f * height), 0.75 * slot, f * height)
                    : new Rect();
            }
        }
    }
}
