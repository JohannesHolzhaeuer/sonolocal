using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Transcribe.Core;

namespace Transcribe.App.Workbench;

/// <summary>
/// The start page: every recording of the library as a tile with its
/// rendered summary card, its title (the card's title once there is a card),
/// its audio file's name, its status (the next step, or "Imported"), and
/// icon-only buttons for the details view, the folder, the profile and
/// resuming the processing. Finished recordings are light green, the others
/// grey. A click anywhere on a tile opens its details.
/// </summary>
public sealed partial class SourcePage : WorkbenchPage
{
    /// <summary>
    /// One tile: the library entry plus the decoded card thumbnail (loaded
    /// on the UI thread before the rows are shown) and the green layer's
    /// visibility for a finished recording.
    /// </summary>
    public sealed class LibraryRow(LibraryEntry entry, ImageSource? thumbnail)
    {
        public LibraryEntry Entry { get; } = entry;

        /// <summary>The card image decoded at thumbnail size; <see langword="null"/> until there is one.</summary>
        public ImageSource? Thumbnail { get; } = thumbnail;

        /// <summary>The light green layer of a finished recording; collapsed for a pending one.</summary>
        public Visibility CompleteVisibility => Entry.IsComplete ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>The glyph next to the status: a check mark when finished, a clock otherwise.</summary>
        public Symbol StatusSymbol => Entry.IsComplete ? Symbol.Accept : Symbol.Clock;

        public string DateText => Entry.StartedAt.ToString("d", CultureInfo.CurrentCulture);

        /// <summary>The profile saved for the recording ("No profile" without one).</summary>
        public string ProfileText => Entry.ProfileName is { } name ? $"Profile: {name}" : "No profile";
    }

    private WorkbenchContext? _context;

    public event EventHandler<string>? ImportRequested;
    public event EventHandler<RecordingService.WorkItem>? ResumeRequested;

    /// <summary>Raised when the user opens a recording's details.</summary>
    public event EventHandler<LibraryEntry>? DetailsRequested;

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

    /// <summary>The library has no navigation buttons; the import button navigates directly.</summary>
    public override bool CanGoForward(WorkbenchContext context) => false;

    private async Task RefreshLibraryAsync()
    {
        if (_context is not { } context)
        {
            return;
        }

        LibraryStatusText.Text = "";
        try
        {
            // the list reads the recording directories and the cards: off the UI thread
            var entries = await Task.Run(() => RecordingLibrary.List(
                context.RecordingsDir, context.BaseDir, context.Profiles, context.AudioEnhance, context.SpeakerAttribution));
            var rows = new List<LibraryRow>(entries.Count);
            foreach (var entry in entries)
            {
                // decoded from memory (so the file stays writable for the next
                // run) at thumbnail size
                var thumbnail = await RecordingActions.LoadImageAsync(entry.ImagePath, 150);
                rows.Add(new LibraryRow(entry, thumbnail));
            }

            LibraryList.ItemsSource = rows;
            LibraryStatusText.Text = rows.Count == 0
                ? "No recordings yet - add audio files to create the first one."
                : "";
        }
        catch (Exception exc)
        {
            // the library is the start page: a failure to read it must be
            // visible instead of leaving an empty page behind
            LibraryList.ItemsSource = null;
            LibraryStatusText.Text = "Could not list the recordings: " + exc.Message;
        }
    }

    private static LibraryRow RowOf(object sender) => (LibraryRow)((FrameworkElement)sender).Tag;

    /// <summary>
    /// A click anywhere on a tile opens its details. A click on one of the
    /// buttons inside the tile is theirs alone: its Click event may bubble up
    /// to the tile, so only a click whose original source is the tile itself
    /// (and not one of its buttons) opens the details.
    /// </summary>
    private void OnTileClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Button inner && !ReferenceEquals(inner, sender))
        {
            return;
        }

        OnDetails(sender, e);
    }

    private void OnResume(object sender, RoutedEventArgs e)
    {
        var row = RowOf(sender);
        ResumeRequested?.Invoke(this, new RecordingService.WorkItem(row.Entry.Id, "local"));
    }

    private void OnDetails(object sender, RoutedEventArgs e) => DetailsRequested?.Invoke(this, RowOf(sender).Entry);

    private void OnOpenDirectory(object sender, RoutedEventArgs e)
    {
        try
        {
            RecordingActions.OpenFolder(RowOf(sender).Entry);
        }
        catch (Exception exc)
        {
            LibraryStatusText.Text = "Could not open the folder: " + exc.Message;
        }
    }

    /// <summary>
    /// Changes the profile of the tile's recording (the profile dialog); a
    /// saved profile re-reads the library: the profile decides the optional
    /// steps, so the tile's status may change.
    /// </summary>
    private async void OnChangeProfile(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context)
        {
            return;
        }

        var entry = RowOf(sender).Entry;
        var saved = await ProfileDialog.ShowAsync(
            global::Transcribe.App.App.CurrentXamlRoot ?? XamlRoot, context, entry.Id, entry.Title, RequestNewProfile);
        if (saved)
        {
            await RefreshLibraryAsync();
        }
    }

    private void OnPick(object sender, RoutedEventArgs e) => ImportRequested?.Invoke(this, "local");
}
