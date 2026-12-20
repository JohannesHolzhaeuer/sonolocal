using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sonolocal.Core;

namespace Sonolocal.App.Workbench;

/// <summary>
/// The start page: every recording of the library as a tile with its
/// rendered summary card, its title (the card's title once there is a card),
/// its audio file's name, its status (the next step, or "Imported"), and
/// icon-only buttons for the details view, the folder, the profile and
/// resuming the processing. Finished recordings are light green, the others
/// grey. A click anywhere on a tile opens its details. The search box, the
/// tag buttons, the status box and the calendar (a popup with the monthly
/// view; a chosen day) narrow the tiles shown to the matching recordings
/// (see <see cref="LibrarySearch"/>); every tile names its tags.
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

        /// <summary>The card's tags on one line; empty without tags.</summary>
        public string TagsText => Entry.Tags.Count == 0 ? "" : "Tags: " + string.Join(" · ", Entry.Tags);
    }

    /// <summary>
    /// One tag of the library as the tag list shows it: the tag, the number of
    /// recordings carrying it and whether the button is pressed (the library
    /// is filtered by the tag).
    /// </summary>
    public sealed class TagOption(string tag, int count)
    {
        public string Tag { get; } = tag;

        /// <summary>The button's text: the tag and its number of recordings.</summary>
        public string Label { get; } = $"{tag}  {count}";

        public bool IsChecked { get; set; }
    }

    private WorkbenchContext? _context;

    /// <summary>Every recording of the library as a row (the tiles shown are those matching the search).</summary>
    private List<LibraryRow> _allRows = [];

    /// <summary>Each recording's full text (its summary and transcript) for the search, by recording id.</summary>
    private Dictionary<string, string> _fullTexts = [];

    /// <summary>The tags of the library with the pressed state of their buttons.</summary>
    private List<TagOption> _tagOptions = [];

    /// <summary>The recordings per day (see <see cref="LibraryCalendar.DayCounts"/>): the calendar's dots.</summary>
    private IReadOnlyDictionary<DateOnly, int> _dayCounts = new Dictionary<DateOnly, int>();

    /// <summary>The day the tiles are filtered to (<see langword="null"/>: every day); chosen in the calendar widget.</summary>
    private DateOnly? _selectedDay;

    public event EventHandler<string>? ImportRequested;
    public event EventHandler<RecordingService.WorkItem>? ResumeRequested;

    /// <summary>Raised when the user opens a recording's details.</summary>
    public event EventHandler<LibraryEntry>? DetailsRequested;

    public SourcePage()
    {
        InitializeComponent();

        // selected here, not in XAML: the selection change would otherwise
        // run while the page's elements are still being created
        StatusFilter.SelectedIndex = 0;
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
            // the list reads the recording directories, the cards and (for
            // the search) the summaries and transcripts: off the UI thread
            var (entries, texts) = await Task.Run(() =>
            {
                var list = RecordingLibrary.List(
                    context.RecordingsDir, context.BaseDir, context.Profiles, context.AudioEnhance, context.SpeakerAttribution);
                var fullTexts = list.ToDictionary(entry => entry.Id, RecordingLibrary.FullText);
                return (list, fullTexts);
            });
            var rows = new List<LibraryRow>(entries.Count);
            foreach (var entry in entries)
            {
                // decoded from memory (so the file stays writable for the next
                // run) at thumbnail size
                var thumbnail = await RecordingActions.LoadImageAsync(entry.ImagePath, 150);
                rows.Add(new LibraryRow(entry, thumbnail));
            }

            // the tag buttons are rebuilt from the recordings' tags; a pressed
            // tag stays pressed while recordings still carry it
            var pressed = _tagOptions.Where(option => option.IsChecked).Select(option => option.Tag)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _tagOptions = LibrarySearch.TagCounts(entries)
                .Select(pair => new TagOption(pair.Tag, pair.Count) { IsChecked = pressed.Contains(pair.Tag) })
                .ToList();
            _allRows = rows;
            _fullTexts = texts;
            // a day with recordings gets its dot in the calendar (the chosen
            // day stays chosen)
            _dayCounts = LibraryCalendar.DayCounts(entries);
            Calendar.SetDays(_dayCounts);
            TagList.ItemsSource = _tagOptions;
            ApplyFilter();
        }
        catch (Exception exc)
        {
            // the library is the start page: a failure to read it must be
            // visible instead of leaving an empty page behind
            _allRows = [];
            _fullTexts = [];
            _tagOptions = [];
            _dayCounts = new Dictionary<DateOnly, int>();
            Calendar.SetDays(_dayCounts);
            TagList.ItemsSource = null;
            LibraryList.ItemsSource = null;
            ResultsText.Text = "";
            LibraryStatusText.Text = "Could not list the recordings: " + exc.Message;
        }
    }

    /// <summary>
    /// Shows the recordings matching the search (see <see cref="LibrarySearch.Apply"/>):
    /// the words of the search box, the pressed tag buttons, the status box
    /// and the calendar's chosen day, and names the number of recordings
    /// shown.
    /// </summary>
    private void ApplyFilter()
    {
        if (_allRows.Count == 0)
        {
            LibraryList.ItemsSource = null;
            ResultsText.Text = "No recordings yet - add audio files to create the first one.";
            return;
        }

        var pressed = _tagOptions.Where(option => option.IsChecked).Select(option => option.Tag).ToList();
        var shown = LibrarySearch.Apply(
            _allRows.Select(row => row.Entry).ToList(),
            SearchBox.Text,
            pressed,
            entry => _fullTexts[entry.Id],
            StatusFilter.SelectedIndex switch { 1 => true, 2 => false, _ => null },
            _selectedDay);
        var shownIds = shown.Select(entry => entry.Id).ToHashSet();
        LibraryList.ItemsSource = _allRows.Where(row => shownIds.Contains(row.Entry.Id)).ToList();

        var filtering = SearchBox.Text.Trim().Length > 0 || pressed.Count > 0 || StatusFilter.SelectedIndex > 0 || _selectedDay is not null;
        var dayText = _selectedDay is { } day
            ? $" of {DayText(day)} - Show all days in the calendar shows every recording again"
            : "";
        ResultsText.Text = shown.Count == 0
            ? "No recording matches the search."
            : filtering ? $"{shown.Count} of {_allRows.Count} recordings{dayText}" : "";
    }

    private static string DayText(DateOnly day) => day.ToString("d", CultureInfo.CurrentCulture);

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnStatusChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();

    private void OnTagToggled(object sender, RoutedEventArgs e) => ApplyFilter();

    /// <summary>Opens the monthly view as a popup (the calendar button is pressed while it is open) or closes it.</summary>
    private void OnCalendarToggled(object sender, RoutedEventArgs e)
    {
        if (CalendarToggle.IsChecked == true)
        {
            CalendarFlyout.ShowAt(CalendarToggle);
        }
        else if (_calendarFlyoutOpen)
        {
            CalendarFlyout.Hide();
        }
    }

    /// <summary>Whether the monthly view's popup is open (between its Opened and Closed events).</summary>
    private bool _calendarFlyoutOpen;

    private void OnCalendarFlyoutOpened(object? sender, object e) => _calendarFlyoutOpen = true;

    /// <summary>
    /// The popup closed (a click outside it, Escape, or the calendar button):
    /// the calendar button is no longer pressed.
    /// </summary>
    private void OnCalendarFlyoutClosed(object? sender, object e)
    {
        _calendarFlyoutOpen = false;
        CalendarToggle.IsChecked = false;
    }

    /// <summary>Clears the chosen day (the clear button): every recording is shown again.</summary>
    private void OnCalendarClear(object sender, RoutedEventArgs e)
    {
        Calendar.SelectedDay = null;
        ApplyDay(Calendar.SelectedDay);
    }

    /// <summary>
    /// The user chose or cleared a day in the monthly view: the tiles follow,
    /// and the calendar button names the day (its text and its UI Automation
    /// name); the clear button is shown while a day is chosen.
    /// </summary>
    private void OnCalendarDaySelected(object? sender, EventArgs e) => ApplyDay(Calendar.SelectedDay);

    /// <summary>Applies the chosen day as the tiles' day filter and shows it on the calendar button and the clear button.</summary>
    private void ApplyDay(DateOnly? day)
    {
        _selectedDay = day;
        var text = day is { } chosen ? DayText(chosen) : "Calendar";
        CalendarToggleText.Text = text;
        AutomationProperties.SetName(CalendarToggle, day is null ? "Calendar" : $"Calendar: {text}");
        CalendarClear.Visibility = day is null ? Visibility.Collapsed : Visibility.Visible;
        ApplyFilter();
    }

    /// <summary>The smallest width of a tile (the tiles fill the width in as many columns of at least this width as fit).</summary>
    private const double MinTileWidth = 600;

    /// <summary>The gap between the tiles: the tile's margin (its right and bottom side).</summary>
    private const double TileGap = 16;

    /// <summary>
    /// The tiles fill the width of the list: as many columns as fit with at
    /// least <see cref="MinTileWidth"/> each, every column as wide as the
    /// width allows (the leftover smaller than a column is split among the
    /// columns). A column is the tile's visible width plus its gap.
    /// </summary>
    private void OnLibrarySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (LibraryList.ItemsPanelRoot is ItemsWrapGrid panel)
        {
            var columns = Math.Max(1, Math.Floor(e.NewSize.Width / (MinTileWidth + TileGap)));
            panel.ItemWidth = Math.Floor(e.NewSize.Width / columns);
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
            global::Sonolocal.App.App.CurrentXamlRoot ?? XamlRoot, context, entry.Id, entry.Title, RequestNewProfile);
        if (saved)
        {
            await RefreshLibraryAsync();
        }
    }

    private void OnPick(object sender, RoutedEventArgs e) => ImportRequested?.Invoke(this, "local");
}
