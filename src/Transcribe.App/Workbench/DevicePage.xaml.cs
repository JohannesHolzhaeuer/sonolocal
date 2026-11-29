using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Workbench;

/// <summary>
/// Step 2 (device source): the recordings on the Plaud Note, ticked to pull
/// and process, each with its profile (unprocessed recordings are ticked by
/// default).
/// </summary>
public sealed partial class DevicePage : WorkbenchPage
{
    private sealed record ComboItem(string Name, string Value)
    {
        public override string ToString() => Name;
    }

    private sealed record Row(string Id, string Label, string Detail, bool Imported, double DurationSeconds)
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
    private bool _loaded;
    private bool _busy;
    private bool _suppressRowEvents;

    public DevicePage(RecordingService recordings)
    {
        InitializeComponent();
        _recordings = recordings;
    }

    public override string Title => "Plaud Note device";

    public override async Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        BackendBox.ItemsSource = new[]
        {
            new ComboItem("BLE (wireless)", "ble"),
            new ComboItem("USB (wired)", "usb"),
        };
        BackendBox.SelectedItem = BackendBox.Items
            .OfType<ComboItem>().FirstOrDefault(i => i.Value == context.DeviceBackend) ?? BackendBox.Items[0];
        MountBox.Text = context.Mount ?? "";
        MountBox.IsEnabled = Backend() == "usb";
        _loaded = true;
        await UpdateStatusAndListAsync();
    }

    public override bool CanGoForward(WorkbenchContext context) => _rows.Any(r => r.IsChecked);

    public override void CommitSelection(WorkbenchContext context)
    {
        context.Items = _rows.Where(r => r.IsChecked)
            .Select(r => new WorkbenchItem(
                new RecordingService.WorkItem(r.Id, Backend(), Mount()),
                r.Label, r.Detail, r.Imported, r.DurationSeconds)
            {
                Settings = FileList.Settings(context, r.Id, r.Profile),
            })
            .ToList();
    }

    private string Backend() => (BackendBox.SelectedItem as ComboItem)?.Value ?? "ble";

    private string? Mount()
    {
        var text = MountBox.Text.Trim();
        return text.Length == 0 ? null : text;
    }

    private async Task UpdateStatusAndListAsync()
    {
        var plaude = _recordings.FindPlaud();
        if (plaude is null)
        {
            StatusText.Text = "The plaude CLI (device access) is not set up yet. Use \"Check environment\" (top "
                + "right) to set it up, or re-run the setup wizard (Recordings step).";
            ListButton.IsEnabled = false;
            return;
        }

        StatusText.Text = $"Available: {plaude}";
        ListButton.IsEnabled = true;
        if (_rows.Count == 0)
        {
            await ListAsync();
        }
    }

    private async void OnBackendChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded)
        {
            return;
        }

        _context?.DeviceBackend = Backend();
        _context?.Mount = Mount();
        MountBox.IsEnabled = Backend() == "usb";
        if (ItemList.Items.Count > 0)
        {
            await ListAsync(); // the BLE/USB views of the device differ
        }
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
        if (_busy)
        {
            return;
        }

        _busy = true;
        ListButton.IsEnabled = false;
        ListHint.Text = "listing recordings on the device ...";
        IReadOnlyList<Recording> device = [];
        // read the controls on the UI thread before hopping to a worker
        var backend = Backend();
        var mount = Mount();
        try
        {
            device = await Task.Run(() => _recordings.ListDevice(backend, mount));
        }
        catch (Exception exc)
        {
            ListHint.Text = $"listing failed: {exc.Message}";
            return;
        }
        finally
        {
            _busy = false;
            ListButton.IsEnabled = true;
        }

        var dir = _context?.RecordingsDir ?? AppPaths.DefaultRecordingsDir;
        var committed = new HashSet<string>(_context?.Items.Select(i => i.Item.Id) ?? []);
        var previous = _rows.ToDictionary(r => r.Id, r => r);
        var choices = FileList.Choices(_context?.Profiles ?? []);
        var baseDir = _context?.BaseDir ?? AppPaths.BaseDir;
        _rows = device
            .OrderBy(r => r.StartedAtUnixSeconds)
            .Select(r =>
            {
                var imported = Plaud.IsImported(dir, r.Id);
                var prev = previous.GetValueOrDefault(r.Id);
                return new Row(
                    r.Id,
                    $"{r.Id}  {r.StartedAt:yyyy-MM-dd HH:mm}",
                    $"{RecordingService.DescribeDuration(r.DurationSeconds)}"
                        + (Plaud.IsDownloaded(dir, r.Id) ? "   (already downloaded)" : "")
                        + (imported ? "   ✓ imported" : ""),
                    imported,
                    r.DurationSeconds)
                {
                    // the tick/profile the user made in this session wins; a
                    // freshly listed row is ticked when unprocessed
                    IsChecked = prev?.IsChecked ?? (committed.Contains(r.Id) || !imported),
                    ProfileChoices = choices,
                    Choice = FileList.ChoiceFor(
                        prev?.Profile ?? PlaudState.LoadFileSettings(r.Id, baseDir)?.Profile, choices),
                };
            })
            .ToList();
        RefreshList();
        if (_rows.Count == 0)
        {
            ListHint.Text = "no recordings on the device";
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
        ListHint.Text = $"{_rows.Count} recording(s) on the device - {ticked} will be processed "
            + "(tick the ones to process)";
    }
}
