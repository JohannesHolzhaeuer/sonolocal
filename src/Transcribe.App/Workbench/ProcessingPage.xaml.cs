using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Workbench;

/// <summary>
/// Step 4: the run itself. Shows the per-model estimates, the live progress
/// and the milestone log; when everything is done, "Start again" goes back to
/// the source selection.
/// </summary>
public sealed partial class ProcessingPage : WorkbenchPage
{
    private readonly RecordingService _recordings;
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
                context.Items.Select(i => i.Item).ToList(), whisper, llama,
                WhisperPrompt.Build(context.RecordingType, context.Dictionary));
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

    private void Log(string line)
    {
        LogText.Text += $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}";
        LogScroll.ScrollToVerticalOffset(double.PositiveInfinity);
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
