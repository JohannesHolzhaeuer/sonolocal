using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Workbench;

/// <summary>
/// Step 2 (cloud source): the files in the Plaud cloud account, ticked to
/// fetch and process, each with its profile (unprocessed files are ticked by
/// default).
/// </summary>
public sealed partial class CloudPage : WorkbenchPage
{
    private sealed record Row(string Id, string Label, string Detail, bool Imported, double? DurationSeconds)
    {
        public bool IsChecked { get; set; }

        public WorkbenchItem.ProfileChoice? Choice { get; set; }

        public IReadOnlyList<WorkbenchItem.ProfileChoice> ProfileChoices { get; set; } = [];

        /// <summary>The profile name the row applies; <see langword="null"/> = no profile.</summary>
        public string? Profile => Choice?.Name;
    }

    private readonly RecordingService _recordings;
    private WorkbenchContext? _context;
    private List<Row> _rows = [];
    private bool _busy;
    private bool _suppressRowEvents;

    public CloudPage(RecordingService recordings)
    {
        InitializeComponent();
        _recordings = recordings;
    }

    public override string Title => "Plaud cloud";

    public override async Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        await UpdateStatusAsync();
    }

    public override bool CanGoForward(WorkbenchContext context) => _rows.Any(r => r.IsChecked);

    public override void CommitSelection(WorkbenchContext context)
    {
        context.Items = _rows.Where(r => r.IsChecked)
            .Select(r => new WorkbenchItem(
                new RecordingService.WorkItem(r.Id, "cloud"),
                r.Label, r.Detail, r.Imported, r.DurationSeconds)
            {
                Settings = FileList.Settings(context, r.Id, r.Profile),
            })
            .ToList();
    }

    private (string Node, string Cli)? Installed() =>
        PlaudCloudToolchain.FindInstalled(_context?.BaseDir ?? AppPaths.BaseDir);

    private bool LoggedIn() =>
        Installed() is not null && File.Exists(PlaudCloudToolchain.TokenFile(_context!.BaseDir));

    private async Task UpdateStatusAsync()
    {
        if (Installed() is null)
        {
            StatusText.Text = "Not set up yet. \"Set up\" downloads a pinned Node.js distribution and the official "
                + "Plaud cloud CLI into the tools folder (about 90 MB, once).";
            SetupButton.Visibility = Visibility.Visible;
            LoginButton.IsEnabled = false;
            ListButton.IsEnabled = false;
            return;
        }

        SetupButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "Installed." + (LoggedIn()
            ? " Logged in."
            : " Not logged in yet - \"Log in\" opens the browser once (the token is stored with the app).");
        LoginButton.IsEnabled = !LoggedIn();
        ListButton.IsEnabled = LoggedIn();
        if (LoggedIn() && ItemList.Items.Count == 0)
        {
            await ListAsync();
        }
    }

    private async void OnSetup(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        SetupButton.IsEnabled = false;
        SelectionText.Text = "setting up the Plaud cloud CLI ...";
        try
        {
            var toolchain = new PlaudCloudToolchain(
                _context?.BaseDir ?? AppPaths.BaseDir,
                milestone: line => DispatcherQueue.TryEnqueue(() => SelectionText.Text = line));
            var status = await toolchain.EnsureAsync();
            SelectionText.Text = status.Ok ? "plaud cloud CLI ready" : $"setup failed: {status.Detail}";
        }
        finally
        {
            _busy = false;
            SetupButton.IsEnabled = true;
        }
        await UpdateStatusAsync();
    }

    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        if (_busy || Installed() is not { } installed)
        {
            return;
        }

        _busy = true;
        SetButtons(false);
        SelectionText.Text = "opening the browser for the Plaud login ... it waits up to 2 minutes for the browser";
        try
        {
            var (rc, stdout, stderr) = await _recordings.RunCloudAsync(
                PlaudCloud.LoginCommand(installed.Node, installed.Cli), PlaudCloud.LoginTimeoutMs);
            if (rc != PlaudCloud.ExitOk)
            {
                throw PlaudCloud.DescribeFailure(rc, stdout, stderr);
            }
        }
        catch (Exception exc)
        {
            SelectionText.Text = $"login failed: {exc.Message}";
            return;
        }
        finally
        {
            _busy = false;
            SetButtons(true);
        }
        await UpdateStatusAsync();
    }

    private void SetButtons(bool loggedIn)
    {
        LoginButton.IsEnabled = loggedIn && !LoggedIn();
        ListButton.IsEnabled = loggedIn && LoggedIn();
    }

    private async void OnList(object sender, RoutedEventArgs e) => await ListAsync();

    // -- row events -----------------------------------------------------------------------

    private void OnRowToggled(object sender, RoutedEventArgs e)
    {
        UpdateSummary();
        RaiseStateChanged();
    }

    private void OnRowProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRowEvents || _context is not { } context)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: Row row })
        {
            FileList.SaveProfile(context, row.Id, row.Profile);
        }
    }

    private async void OnNewProfile(object sender, RoutedEventArgs e)
    {
        if (_context is null)
        {
            return;
        }

        await FileList.ShowProfilesDialogAsync(this, _context, ApplyProfiles);
    }

    // -- the list -----------------------------------------------------------------------

    /// <summary>Applies the saved profile list to the rows (after the profile dialog).</summary>
    private void ApplyProfiles(IReadOnlyList<Profile> profiles)
    {
        var choices = FileList.Choices(profiles);
        foreach (var row in _rows)
        {
            row.ProfileChoices = choices;
            row.Choice = FileList.ChoiceFor(row.Profile, choices);
        }

        RefreshList();
    }

    private async Task ListAsync()
    {
        if (_busy || Installed() is null)
        {
            return;
        }

        _busy = true;
        SetButtons(false);
        SelectionText.Text = "listing files in the Plaud cloud ...";
        List<CloudFile> files = [];
        try
        {
            files = (await _recordings.ListCloud()).ToList();
        }
        catch (Exception exc)
        {
            SelectionText.Text = $"listing failed: {exc.Message}";
            return;
        }
        finally
        {
            _busy = false;
            SetButtons(true);
        }

        var dir = _context?.RecordingsDir ?? AppPaths.DefaultRecordingsDir;
        var committed = new HashSet<string>(_context?.Items.Select(i => i.Item.Id) ?? []);
        var previous = _rows.ToDictionary(r => r.Id, r => r);
        var choices = FileList.Choices(_context?.Profiles ?? []);
        var baseDir = _context?.BaseDir ?? AppPaths.BaseDir;
        _rows = files
            .Select(f =>
            {
                var imported = Plaud.IsImported(dir, f.Id);
                var prev = previous.GetValueOrDefault(f.Id);
                return new Row(
                    f.Id,
                    $"{f.Name}  {f.Id}",
                    $"{(f.Date is { } date ? date.ToString("yyyy-MM-dd") : "date unknown")}"
                        + $"  {RecordingService.DescribeDuration(f.DurationMs is null ? 0 : f.DurationMs.Value / 1000.0)}"
                        + (Plaud.IsDownloaded(dir, f.Id) ? "   (already downloaded)" : "")
                        + (imported ? "   ✓ imported" : ""),
                    imported,
                    f.DurationMs is null ? null : f.DurationMs.Value / 1000.0)
                {
                    // the tick/profile the user made in this session wins; a
                    // freshly listed file is ticked when unprocessed
                    IsChecked = prev?.IsChecked ?? (committed.Contains(f.Id) || !imported),
                    ProfileChoices = choices,
                    Choice = FileList.ChoiceFor(
                        prev?.Profile ?? PlaudState.LoadFileSettings(f.Id, baseDir)?.Profile, choices),
                };
            })
            .ToList();
        RefreshList();
        if (_rows.Count == 0)
        {
            SelectionText.Text = "no files in the Plaud cloud";
        }
    }

    private void RefreshList()
    {
        _suppressRowEvents = true;
        ItemList.ItemsSource = null;
        ItemList.ItemsSource = _rows;
        _suppressRowEvents = false;
        UpdateSummary();
        RaiseStateChanged();
    }

    private void UpdateSummary()
    {
        if (_rows.Count == 0)
        {
            return;
        }

        var ticked = _rows.Count(r => r.IsChecked);
        SelectionText.Text = $"{_rows.Count} file(s) in the Plaud cloud (most recent first) - {ticked} will be "
            + "processed (tick the ones to process)";
    }
}
