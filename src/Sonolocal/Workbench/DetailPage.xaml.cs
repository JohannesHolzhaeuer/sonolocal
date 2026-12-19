using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sonolocal.Core;

namespace Sonolocal.App.Workbench;

/// <summary>
/// A recording's details: the rendered summary card and the readable summary,
/// with the export to OneNote, the PDF view, the folder in Explorer, the
/// profile of the recording, and the reset/deletion of the recording.
/// </summary>
public sealed partial class DetailPage : WorkbenchPage
{
    private WorkbenchContext? _context;
    private LibraryEntry? _entry;

    // the date picker is being set to the shown recording's date (its change is no user pick)
    private bool _showingDate;

    /// <summary>Raised when the user returns to the recordings library.</summary>
    public event EventHandler? BackRequested;

    /// <summary>Raised with the recording's id when the user resumes its processing.</summary>
    public event EventHandler<string>? ResumeRequested;

    public DetailPage()
    {
        InitializeComponent();
    }

    public override string Title => "Details";

    /// <summary>The details have no navigation buttons; the page carries its own back button.</summary>
    public override bool CanGoForward(WorkbenchContext context) => false;

    /// <summary>Remembers the recording to show; displayed when the page is entered.</summary>
    public void Show(LibraryEntry entry) => _entry = entry;

    public override async Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        if (_entry is { } entry)
        {
            await DisplayAsync(entry);
        }
    }

    private async Task DisplayAsync(LibraryEntry entry)
    {
        HeadingText.Text = entry.Title;
        _showingDate = true;
        DatePick.Date = new DateTimeOffset(entry.StartedAt.Date);
        _showingDate = false;
        SummaryText.Text = entry.HasSummary
            ? await File.ReadAllTextAsync(entry.SummaryPath)
            : $"No summary yet - {entry.Status}.";
        ProfileText.Text = entry.ProfileName is { } name ? $"Profile: {name}" : "No profile";
        OneNoteHint.Visibility = entry.HasSummary ? Visibility.Visible : Visibility.Collapsed;
        CardImage.Source = null;
        StatusText.Text = "";
        if (!File.Exists(entry.CardPath))
        {
            return;
        }

        try
        {
            // the picture and the PDF are rendered again when they are
            // missing or older than the card
            var status = await RecordingActions.EnsureCardOutputsAsync(entry);
            CardImage.Source = await RecordingActions.LoadImageAsync(entry.ImagePath, 404);
            StatusText.Text = status;
        }
        catch (Exception exc)
        {
            StatusText.Text = "Could not render the summary card: " + exc.Message;
        }
    }

    /// <summary>
    /// Re-reads the shown recording from the recordings directory after its
    /// files changed (a reset); <see langword="false"/> when it is gone.
    /// </summary>
    private async Task<bool> ReloadAsync()
    {
        if (_context is not { } context || _entry is not { } shown)
        {
            return false;
        }

        var entry = await Task.Run(() => RecordingLibrary.Find(
            context.RecordingsDir, shown.Id, context.BaseDir, context.Profiles,
            context.AudioEnhance, context.SpeakerAttribution));
        if (entry is null)
        {
            return false;
        }

        await DisplayAsync(entry);
        return true;
    }

    // -- actions -----------------------------------------------------------------------

    private void OnBack(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Saves the date the user picked for the recording: the picked day with
    /// the recording's time of day (recordings of one day keep their order in
    /// the library); the start page's tile shows it.
    /// </summary>
    private void OnDateChanged(object sender, DatePickerValueChangedEventArgs e)
    {
        if (_showingDate || _context is not { } context || _entry is not { } entry)
        {
            return;
        }

        var date = e.NewDate.Date + entry.StartedAt.TimeOfDay;
        FileList.SaveDate(context, entry.Id, date);
        _entry = entry with { StartedAt = date };
        StatusText.Text = "The date is saved for this recording.";
    }

    private void OnResume(object sender, RoutedEventArgs e)
    {
        if (_entry is { } entry)
        {
            ResumeRequested?.Invoke(this, entry.Id);
        }
    }

    /// <summary>
    /// Changes the profile of the recording (the profile dialog); a saved
    /// profile re-reads the recording: the profile decides the optional
    /// steps, so the status may change.
    /// </summary>
    private async void OnChangeProfile(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context || _entry is not { } entry)
        {
            return;
        }

        var saved = await ProfileDialog.ShowAsync(
            global::Sonolocal.App.App.CurrentXamlRoot ?? XamlRoot, context, entry.Id, entry.Title, RequestNewProfile);
        if (saved && !await ReloadAsync())
        {
            BackRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private async void OnShareOneNote(object sender, RoutedEventArgs e)
    {
        if (_entry is not { } entry)
        {
            return;
        }

        if (!entry.HasSummary)
        {
            StatusText.Text = "There is no summary to share yet.";
            return;
        }

        StatusText.Text = "Sharing ...";
        // a successful copy shows nothing (the hint under the buttons says
        // how to paste it); only a failure is reported
        StatusText.Text = await RecordingActions.ShareOneNoteAsync(entry) ?? "";
    }

    private async void OnOpenPdf(object sender, RoutedEventArgs e)
    {
        if (_entry is not { } entry)
        {
            return;
        }

        try
        {
            var status = await RecordingActions.EnsureCardOutputsAsync(entry);
            StatusText.Text = status;
            if (File.Exists(entry.PdfPath))
            {
                RecordingActions.OpenFile(entry.PdfPath);
            }
        }
        catch (Exception exc)
        {
            StatusText.Text = "Could not open the PDF: " + exc.Message;
        }
    }

    private void OnOpenDirectory(object sender, RoutedEventArgs e)
    {
        if (_entry is not { } entry)
        {
            return;
        }

        try
        {
            RecordingActions.OpenFolder(entry);
        }
        catch (Exception exc)
        {
            StatusText.Text = "Could not open the folder: " + exc.Message;
        }
    }

    /// <summary>
    /// Resets the recording to its imported state after a confirmation: the
    /// generated files go to the Recycle Bin and the saved speaker names are
    /// forgotten, so "Resume processing" starts at the first step.
    /// </summary>
    private async void OnReset(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context || _entry is not { } entry)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = global::Sonolocal.App.App.CurrentXamlRoot ?? XamlRoot,
            Title = "Reset this recording?",
            Content = $"{entry.Title}: the generated files (transcript, speaker attribution, summary and card) "
                + "are moved to the Recycle Bin and the saved speaker names are forgotten, so the next run "
                + "starts at the first step. The audio stays.",
            PrimaryButtonText = "Reset",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        StatusText.Text = "Moving the generated files to the Recycle Bin ...";
        var resetter = new RecordingResetter(NativeTrash.MoveToTrashAsync);
        try
        {
            var result = await resetter.ResetAsync(context.RecordingsDir, entry.Id, context.BaseDir);
            if (!await ReloadAsync())
            {
                BackRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            StatusText.Text = result.Error is not null
                ? $"Could not reset {entry.Title}: {result.Error.Message} "
                    + $"({result.MovedFiles.Count} file(s) moved already; Reset again retries the rest)"
                : result.MovedFiles.Count == 0
                    ? $"Reset {entry.Title}: nothing to move; the saved speaker names are forgotten."
                    : $"Reset {entry.Title}: moved {result.MovedFiles.Count} generated file(s) to the Recycle Bin; "
                        + "the next run starts at the first step.";
        }
        catch (Exception exc)
        {
            StatusText.Text = "Could not reset the recording: " + exc.Message;
        }
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context || _entry is not { } entry)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = global::Sonolocal.App.App.CurrentXamlRoot ?? XamlRoot,
            Title = "Delete this recording?",
            Content = $"{entry.Title}: the recording's folder (audio, transcript and summary) is moved to the Recycle Bin "
                + "and its saved settings are forgotten.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        StatusText.Text = "Moving to the Recycle Bin ...";
        var deleter = new RecordingDeleter(NativeTrash.MoveToTrashAsync);
        try
        {
            var error = await deleter.DeleteAsync(context.RecordingsDir, entry.Id, context.BaseDir);
            if (error is not null)
            {
                StatusText.Text = "Could not delete the recording: " + error.Message;
                return;
            }
        }
        catch (Exception exc)
        {
            StatusText.Text = "Could not delete the recording: " + exc.Message;
            return;
        }

        BackRequested?.Invoke(this, EventArgs.Empty);
    }
}
