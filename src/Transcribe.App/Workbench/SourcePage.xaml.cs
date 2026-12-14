using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Transcribe.App.Workbench;

/// <summary>Step 1 of the workbench: pick where the recordings of this run come from.</summary>
public sealed partial class SourcePage : WorkbenchPage
{
    private sealed record LibraryRow(
        string Id,
        string DisplayName,
        string Status,
        string DirectoryPath,
        string SummaryPath,
        bool HasSummary);

    private WorkbenchContext? _context;

    public event EventHandler<string>? ImportRequested;
    public event EventHandler<RecordingService.WorkItem>? ResumeRequested;

    public SourcePage()
    {
        InitializeComponent();
    }

    public override string Title => "Recordings";

    public override async Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        await RefreshLibraryAsync();
    }

    /// <summary>The library has no navigation buttons; import buttons navigate directly.</summary>
    public override bool CanGoForward(WorkbenchContext context) => false;

    private async Task RefreshLibraryAsync()
    {
        if (_context is not { } context)
        {
            return;
        }

        LibraryStatusText.Text = "";
        var rows = await Task.Run(() =>
        {
            return Recordings.ListLocal(context.RecordingsDir)
                .OrderByDescending(r => r.StartedAt)
                .Select(recording =>
                {
                    var id = recording.Id;
                    var saved = AppState.LoadFileSettings(id, context.BaseDir);
                    var profile = saved?.Profile is { } name
                        ? context.Profiles.FirstOrDefault(p => p.Name == name)
                        : null;
                    var enhanced = Recordings.EnhancedAudioPath(context.RecordingsDir, id);
                    var tsv = Path.ChangeExtension(Recordings.TranscriptPath(context.RecordingsDir, id), null) + ".tsv";
                    var raw = Recordings.RawTranscriptPath(context.RecordingsDir, id);
                    var corrected = File.Exists(raw)
                        && File.GetLastWriteTimeUtc(Recordings.TranscriptPath(context.RecordingsDir, id)) <= File.GetLastWriteTimeUtc(raw);
                    var summary = Recordings.SummaryPath(context.RecordingsDir, id);
                    return new LibraryRow(
                        id,
                        $"{id} — {recording.StartedAt:g}",
                        TranscriptionProgress.DescribeNext(
                            recording with { HasSummary = NonEmpty(summary) },
                            profile?.AudioEnhance ?? context.AudioEnhance,
                            NonEmpty(enhanced),
                            profile?.SpeakerAttribution ?? context.SpeakerAttribution,
                            NonEmpty(tsv) && Diarization.ParseTsv(File.ReadAllText(tsv)).Count > 0,
                            NonEmpty(Diarization.RtFileFor(context.RecordingsDir, id)),
                            profile?.SpellingCorrection ?? false,
                            corrected),
                        Recordings.RecordingDir(context.RecordingsDir, id),
                        summary,
                        NonEmpty(summary));
                })
                .ToList();
        });
        LibraryList.ItemsSource = rows;
        LibraryStatusText.Text = rows.Count == 0 ? "No imported recordings yet." : "";
    }

    private static bool NonEmpty(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    private void OnResume(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context)
        {
            return;
        }

        var row = (LibraryRow)((Button)sender).Tag;
        var item = new RecordingService.WorkItem(row.Id, "local")
        {
            // WorkbenchItem.Id also controls per-file settings lookup and transcript naming.
        };
        ResumeRequested?.Invoke(this, item);
    }

    private void OnOpenDirectory(object sender, RoutedEventArgs e)
    {
        var row = (LibraryRow)((Button)sender).Tag;
        try
        {
            Directory.CreateDirectory(row.DirectoryPath);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{row.DirectoryPath}\"") { UseShellExecute = true });
        }
        catch (Exception exc)
        {
            LibraryStatusText.Text = "Could not open the folder: " + exc.Message;
        }
    }

    private void OnOpenSummary(object sender, RoutedEventArgs e)
    {
        var row = (LibraryRow)((Button)sender).Tag;
        try
        {
            Process.Start(new ProcessStartInfo(row.SummaryPath) { UseShellExecute = true });
        }
        catch (Exception exc)
        {
            LibraryStatusText.Text = "Could not open the summary: " + exc.Message;
        }
    }

    private async void OnShareOneNote(object sender, RoutedEventArgs e)
    {
        var row = (LibraryRow)((Button)sender).Tag;
        try
        {
            var summary = await File.ReadAllTextAsync(row.SummaryPath);
            var manager = DataTransferManager.GetForCurrentView();
            void Handler(object? _, DataRequestedEventArgs args)
            {
                args.Request.Data.Properties.Title = row.DisplayName;
                args.Request.Data.Properties.Description = "Transcript summary from transcribe (local only)";
                args.Request.Data.SetText(summary);
                manager.DataRequested -= Handler;
            }

            manager.DataRequested += Handler;
            DataTransferManager.ShowShareUI();
            LibraryStatusText.Text = "Choose OneNote in the Windows share pane.";
        }
        catch (Exception shareError)
        {
            // Some OneNote installations do not register a share target. Keep
            // the action useful without inventing a cloud integration.
            try
            {
                var summary = await File.ReadAllTextAsync(row.SummaryPath);
                var data = new DataPackage();
                data.SetText(summary);
                Clipboard.SetContent(data);
                await Launcher.LaunchUriAsync(new Uri("onenote:"));
                LibraryStatusText.Text = "Summary copied to the clipboard and OneNote opened. Paste to insert.";
            }
            catch (Exception fallbackError)
            {
                LibraryStatusText.Text = $"Could not share the summary: {shareError.Message}; {fallbackError.Message}";
            }
        }
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context)
        {
            return;
        }

        var row = (LibraryRow)((Button)sender).Tag;
        LibraryStatusText.Text = "Moving to the Recycle Bin ...";
        var deleter = new RecordingDeleter(NativeTrash.MoveToTrashAsync);
        try
        {
            var error = await deleter.DeleteAsync(context.RecordingsDir, row.Id, context.BaseDir);
            if (error is not null)
            {
                LibraryStatusText.Text = "Could not delete the recording: " + error.Message;
                return;
            }
        }
        catch (Exception exc)
        {
            LibraryStatusText.Text = "Could not delete the recording: " + exc.Message;
            return;
        }

        await RefreshLibraryAsync();
        LibraryStatusText.Text = $"Moved {row.DisplayName} to the Recycle Bin.";
    }

    private void OnPick(object sender, RoutedEventArgs e)
    {
        ImportRequested?.Invoke(this, "local");
    }
}
