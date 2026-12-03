using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Transcribe.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;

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
        // the remembered input source is pre-selected for the next import;
        // this library is nevertheless the first view on each start.
        RememberCheckBox.IsChecked = context.RememberSource;
        ShowSelected();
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
            return Plaud.ListLocal(context.RecordingsDir)
                .OrderByDescending(r => r.StartedAt)
                .Select(recording =>
                {
                    var id = recording.Id;
                    var saved = PlaudState.LoadFileSettings(id, context.BaseDir);
                    var profile = saved?.Profile is { } name
                        ? context.Profiles.FirstOrDefault(p => p.Name == name)
                        : null;
                    var enhanced = Plaud.EnhancedAudioPath(context.RecordingsDir, id);
                    var tsv = Path.ChangeExtension(Plaud.TranscriptPath(context.RecordingsDir, id), null) + ".tsv";
                    var raw = Plaud.RawTranscriptPath(context.RecordingsDir, id);
                    var corrected = File.Exists(raw)
                        && File.GetLastWriteTimeUtc(Plaud.TranscriptPath(context.RecordingsDir, id)) <= File.GetLastWriteTimeUtc(raw);
                    var summary = Plaud.SummaryPath(context.RecordingsDir, id);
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
                        Plaud.RecordingDir(context.RecordingsDir, id),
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

    public override void CommitSelection(WorkbenchContext context)
    {
        // remember only the input choice for the next import; the library
        // remains the initial page instead of being skipped
        PlaudState.SaveSource(context.RememberSource ? context.Source : null, context.BaseDir);
    }

    private void OnPick(object sender, RoutedEventArgs e)
    {
        var source = (sender as Button) == CloudButton ? "cloud"
            : (sender as Button) == LocalButton ? "local" : "device";
        if (_context is { } context)
        {
            context.Source = source;
        }

        ShowSelected();
        ImportRequested?.Invoke(this, source);
    }

    private void OnRememberToggled(object sender, RoutedEventArgs e)
    {
        if (_context is { } context)
        {
            context.RememberSource = RememberCheckBox.IsChecked == true;
        }
    }

    private void ShowSelected()
    {
        // The WinUI resource indexer throws (unlike WPF) when a key is missing,
        // and system themes can define different resources, so resolve the
        // highlight brush defensively instead of hard-coding a lookup.
        var selected = Application.Current.Resources
            .TryGetValue("SubtleFillColorSecondaryBrush", out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(new Color { R = 0x80, G = 0x80, B = 0x80 });
        var unselected = new SolidColorBrush(new Color()); // fully transparent
        Highlight(DeviceButton, _context?.Source == "device");
        Highlight(CloudButton, _context?.Source == "cloud");
        Highlight(LocalButton, _context?.Source == "local");

        void Highlight(Button button, bool isSelected) =>
            button.Background = isSelected ? selected : unselected;
    }
}
