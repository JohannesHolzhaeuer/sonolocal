using System.Globalization;
using System.Text;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Transcribe.Core;
using Windows.Storage.Streams;

namespace Transcribe.App.Workbench;

/// <summary>
/// Step 4: the run itself. Shows the per-model estimates, live progress,
/// selectable live copies of the growing transcript/summary files and the
/// diagnostic log; when everything is done, "Start again" goes back to the
/// source selection.
/// </summary>
public sealed partial class ProcessingPage : WorkbenchPage, IDisposable
{
    private readonly RecordingService _recordings;
    private readonly object _logLock = new();
    private readonly StringBuilder _logPending = new();
    private int _logFlushScheduled;
    private readonly object _liveLock = new();
    private readonly Dictionary<LiveOutputKind, LiveOutputUpdate> _livePending = new();
    private int _liveFlushScheduled;
    private string? _liveRecordingId;
    private string? _pendingLiveRecordingId;

    private WorkbenchContext? _context;
    private bool _started;
    private bool _running;
    private bool _retryAvailable;
    private CancellationTokenSource? _cts;
    private Task? _runTask;

    /// <summary>Raised when the user clicks "Start again".</summary>
    public event EventHandler? RestartRequested;

    /// <summary>Raised when the user asks to return to the recordings library.</summary>
    public event EventHandler? HomeRequested;

    public ProcessingPage(RecordingService recordings)
    {
        InitializeComponent();
        _recordings = recordings;
        // A fixed element that changes its height (the status line wrapping,
        // the estimate lines) re-sizes the flexible rows: the page's own size
        // does not change when the rows compensate, so it cannot be the trigger.
        StatusBox.SizeChanged += OnFixedElementSizeChanged;
        ProgressCard.SizeChanged += OnFixedElementSizeChanged;
        Loaded += OnPageLoaded;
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
            _runTask = RunAsync();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Sizes the live panes (two shares) and the run log (one share) from the
    /// height the fixed elements leave inside the page viewport, so a page that
    /// fills the viewport shows everything without an inner element growing
    /// beyond it. The row minimums keep both usable on a small window; the page
    /// then grows beyond the viewport and the window scrolls instead of clipping.
    /// </summary>
    private void SizeFlexibleRows()
    {
        const double panesMinimum = 150;
        const double logMinimum = 60;
        var fixedHeight = HeadingPanel.ActualHeight + StatusBox.ActualHeight + ProgressCard.ActualHeight
            + LogHeader.ActualHeight + ActionButtons.ActualHeight + (6 * LayoutRoot.RowSpacing);
        // MinHeight follows the page viewport (MainWindow binds it); the page's
        // own size is not used because it grows when the rows leave the viewport.
        var available = MinHeight - fixedHeight;
        var panes = Math.Max(panesMinimum, available * 2 / 3);
        var log = Math.Max(logMinimum, available - panes);
        if (PanesRow.Height.Value != panes)
        {
            PanesRow.Height = new GridLength(panes);
        }

        if (LogRow.Height.Value != log)
        {
            LogRow.Height = new GridLength(log);
        }
    }

    private void OnLayoutSizeChanged(object sender, SizeChangedEventArgs e) => SizeFlexibleRows();

    private void OnFixedElementSizeChanged(object sender, SizeChangedEventArgs e) => SizeFlexibleRows();

    private void OnPageLoaded(object sender, RoutedEventArgs e) => SizeFlexibleRows();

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
        _retryAvailable = false;
        _runTask = null;
        StatusText.Text = "";
        ModelDownloadText.Text = "";
        LogText.Text = "";
        TranscriptTitle.Text = "Transcript";
        SummaryTitle.Text = "Summary";
        TranscriptText.Text = "";
        SummaryText.Text = "";
        SummaryImage.Source = null;
        SummaryImage.Visibility = Visibility.Collapsed;
        _liveRecordingId = null;
        lock (_logLock)
        {
            _logPending.Clear();
        }

        lock (_liveLock)
        {
            _livePending.Clear();
            _pendingLiveRecordingId = null;
        }

        Interlocked.Exchange(ref _logFlushScheduled, 0);
        Interlocked.Exchange(ref _liveFlushScheduled, 0);
        StartAgainText.Text = "Start again";
        StartAgainButton.IsEnabled = false;
        ProfileButton.IsEnabled = false;
        NameSpeakersButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        // the home button must never carry a dead state into the next run
        HomeButton.IsEnabled = true;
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

        _retryAvailable = false;
        _running = true;
        var cts = new CancellationTokenSource();
        _cts = cts;
        SetButtons();
        LogText.Text = "";
        ModelDownloadText.Text = "";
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
                        SummaryLanguage = context.SummaryLanguage,
                        SpeakerCount = resolved.Profile?.SpeakerCount,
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
                cancellationToken: cts.Token, nameSpeakers: NameSpeakersDuringRunAsync);
            if (!ReferenceEquals(_cts, cts))
            {
                return; // Home already cancelled/reset this run
            }

            StatusText.Text = $"All done — {done} recording(s) processed. "
                + $"Transcript and summary are next to the audio in {context.RecordingsDir}.";
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = 100;
            ProgressText.Text = "100%";
            await ShowSummaryImageAsync(context);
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
                Log("hint: " + hint);
            }
        }
        finally
        {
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
    /// Shows the rendered summary card (<c>summary.png</c>) under the summary
    /// text once the run is done: the card of the recording whose live output
    /// was shown last (or the last item when nothing was streamed), when it
    /// has one. The image is decoded from memory so the file stays writable
    /// for the next run.
    /// </summary>
    private async Task ShowSummaryImageAsync(WorkbenchContext context)
    {
        try
        {
            SummaryImage.Source = null;
            SummaryImage.Visibility = Visibility.Collapsed;
            var id = _liveRecordingId ?? (context.Items.Count > 0 ? context.Items[^1].Item.Id : null);
            var imagePath = id is null ? null : Recordings.SummaryImagePath(context.RecordingsDir, id);
            if (imagePath is null || !File.Exists(imagePath))
            {
                return;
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
            SummaryScroll.ScrollToVerticalOffset(double.PositiveInfinity);
        }
        catch (Exception)
        {
            // the picture is a bonus: a run that is done stays done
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
        StartAgainText.Text = _retryAvailable ? "Retry" : "Start again";
        StartAgainButton.IsEnabled = !_running;
        // the profile can be changed between runs (Retry applies the new
        // settings to the steps that still run)
        ProfileButton.IsEnabled = !_running && _context is { Items.Count: > 0 };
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

    /// <summary>
    /// Queues only the newest snapshot per output file. Tool chunks arrive on
    /// worker threads; the DispatcherQueue drains them as one UI update.
    /// </summary>
    public override void ShowLiveOutput(LiveOutputUpdate update)
    {
        lock (_liveLock)
        {
            var pendingId = _pendingLiveRecordingId ?? _liveRecordingId;
            if (pendingId is not null && pendingId != update.RecordingId)
            {
                _livePending.Clear(); // do not mix two recordings in one batch
            }

            _pendingLiveRecordingId = update.RecordingId;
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
            _pendingLiveRecordingId = null;
        }

        if (batch.Count > 0)
        {
            var id = batch[0].RecordingId;
            if (_liveRecordingId != id)
            {
                _liveRecordingId = id;
                TranscriptTitle.Text = $"Transcript — {id}";
                SummaryTitle.Text = $"Summary — {id}";
                TranscriptText.Text = "";
                SummaryText.Text = "";
                // the card of the previous recording must not show under this one's summary
                SummaryImage.Source = null;
                SummaryImage.Visibility = Visibility.Collapsed;
            }

            foreach (var update in batch)
            {
                if (update.Kind == LiveOutputKind.Transcript)
                {
                    TranscriptText.Text = update.Text;
                    TranscriptScroll.ScrollToVerticalOffset(double.PositiveInfinity);
                }
                else
                {
                    SummaryText.Text = update.Text;
                    SummaryScroll.ScrollToVerticalOffset(double.PositiveInfinity);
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

    private async void OnHome(object sender, RoutedEventArgs e)
    {
        HomeButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        StatusText.Text = "cancelling and returning to recordings ...";
        _cts?.Cancel();
        try
        {
            // Home is also the serialization boundary: a new run can only be
            // selected after the old pipeline/subprocess has finished cleanup.
            if (_runTask is not null)
            {
                await _runTask;
            }
        }
        finally
        {
            // the button must never stay dead: re-arm it even when the
            // navigation below does not consume this page (a cancelled run
            // keeps the page alive until "Start again" resets it)
            HomeButton.IsEnabled = true;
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
            XamlRoot = global::Transcribe.App.App.CurrentXamlRoot ?? XamlRoot,
            Title = "Profile of the recordings",
            Content = rows,
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Manage profiles ...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            foreach (var (item, box) in boxes)
            {
                var profile = (box.SelectedItem as WorkbenchItem.ProfileChoice)?.Name;
                FileList.SaveProfile(context, item.Item.Id, profile);
                item.Settings.Profile = profile;
            }

            Log("profile saved - Retry runs the leftover steps with the new settings");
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
