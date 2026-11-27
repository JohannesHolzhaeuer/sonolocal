using System.Diagnostics;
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
public sealed partial class ProcessingPage : WorkbenchPage
{
    private readonly RecordingService _recordings;
    private readonly object _logLock = new();
    private readonly StringBuilder _logPending = new();
    private int _logFlushScheduled;

    private WorkbenchContext? _context;
    private bool _started;
    private bool _running;

    /// <summary>Raised when the user clicks "Start again".</summary>
    public event EventHandler? RestartRequested;

    public ProcessingPage(RecordingService recordings)
    {
        InitializeComponent();
        _recordings = recordings;
    }

    public override string Title => "Processing";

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

    /// <summary>Prepares the page for the next run (after "Start again").</summary>
    public void Reset()
    {
        _started = false;
        _running = false;
        StatusText.Text = "";
        LogText.Text = "";
        lock (_logLock)
        {
            _logPending.Clear();
        }

        Interlocked.Exchange(ref _logFlushScheduled, 0);
        StartAgainButton.IsEnabled = false;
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
        WhisperEta.Text = "whisper " + whisper.Name + " — " + Estimate(whisper, context);
        LlamaEta.Text = "llama " + llama.Name + " — " + Estimate(llama, context);

        _running = true;
        SetButtons();
        LogText.Text = "";
        StatusText.Text = "working ... this runs locally; nothing leaves the machine.";
        // the service logs the run's milestones (first line: "processing N recording(s) ...")

        try
        {
            var done = await _recordings.ProcessItemsAsync(
                context.Items.Select(i => i.Item with
                {
                    Language = i.Settings.Language,
                    Vad = i.Settings.VadEnabled
                        ? new VadSettings(
                            i.Settings.VadThreshold, i.Settings.VadMinSpeechMs, i.Settings.VadMinSilenceMs,
                            i.Settings.VadSpeechPadMs, i.Settings.VadOverlap)
                        : null,
                }).ToList(),
                whisper, llama,
                WhisperPrompt.Build(context.RecordingType, context.Dictionary),
                context.SpeakerAttribution, context.HfToken,
                system: context.System, backend: context.Backend);
            StatusText.Text = $"All done — {done} recording(s) processed. "
                + $"Transcript and summary are next to the audio in {context.RecordingsDir}.";
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = 100;
            ProgressText.Text = "100%";
        }
        catch (Exception exc)
        {
            StatusText.Text = "Stopped: " + exc.Message;
            var hint = exc switch
            {
                PlaudException p => p.Hint,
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
            SetButtons();
        }
    }

    private static string Estimate(ModelInfo model, WorkbenchContext context)
    {
        var totalSeconds = context.Items.Count > 0
            && context.Items.All(i => i.DurationSeconds is { } d && d > 0)
            ? context.Items.Sum(i => i.DurationSeconds!.Value)
            : 0;
        double? minutes = totalSeconds > 0 ? totalSeconds / 60.0 : null;
        var estimate = Models.EstimateRun(model, minutes, context.Backend) ?? model.Estimate(context.Backend);
        return minutes is null ? estimate : $"{estimate} for {Models.FormatMinutes(minutes.Value)} of audio";
    }

    private void SetButtons()
    {
        OpenFolderButton.IsEnabled = !_running;
        StartAgainButton.IsEnabled = !_running;
    }

    // -- feedback from the service -------------------------------------------------

    public override void ShowMilestone(string line) => Log(line);

    public override void ShowLogLine(string line) => Log(line);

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

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var dir = _context?.RecordingsDir ?? AppPaths.DefaultRecordingsDir;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void OnStartAgain(object sender, RoutedEventArgs e) => RestartRequested?.Invoke(this, EventArgs.Empty);
}
