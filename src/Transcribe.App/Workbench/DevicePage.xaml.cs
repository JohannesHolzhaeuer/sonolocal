using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Workbench;

/// <summary>Step 2 (device source): pick the recordings on the Plaud Note to pull.</summary>
public sealed partial class DevicePage : WorkbenchPage
{
    private sealed record ComboItem(string Name, string Value)
    {
        public override string ToString() => Name;
    }

    private sealed record Row(string Id, string Label, string Detail, bool Imported, double DurationSeconds);

    private readonly RecordingService _recordings;
    private WorkbenchContext? _context;
    private List<Row> _rows = [];
    private bool _loaded;
    private bool _busy;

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

    public override bool CanGoForward(WorkbenchContext context) => ItemList.SelectedItems.Count > 0;

    public override void CommitSelection(WorkbenchContext context)
    {
        context.Items = ItemList.SelectedItems.OfType<Row>()
            .Select(r => new WorkbenchItem(
                new RecordingService.WorkItem(r.Id, Backend(), Mount()),
                r.Label, r.Detail, r.Imported, r.DurationSeconds)
            {
                Settings = FileSettingsSeed.Seed(context, r.Id),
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

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => RaiseStateChanged();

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
        var selected = new HashSet<string>(_context?.Items.Select(i => i.Item.Id) ?? []);
        _rows = device
            .OrderBy(r => r.StartedAtUnixSeconds)
            .Select(r => new Row(
                r.Id,
                $"{r.Id}  {r.StartedAt:yyyy-MM-dd HH:mm}",
                $"{RecordingService.DescribeDuration(r.DurationSeconds)}"
                    + (Plaud.IsDownloaded(dir, r.Id) ? "   (already downloaded)" : "")
                    + (Plaud.IsImported(dir, r.Id) ? "   ✓ imported" : ""),
                Plaud.IsImported(dir, r.Id),
                r.DurationSeconds))
            .ToList();
        ItemList.ItemsSource = _rows;
        ItemList.SelectedItems.Clear();
        // re-select the items the user picked in a previous pass
        foreach (var row in _rows.Where(r => selected.Contains(r.Id)))
        {
            if (ItemList.ContainerFromItem(row) is ListBoxItem container)
            {
                container.IsSelected = true;
            }
            else
            {
                ItemList.SelectedItem = row;
            }
        }

        ListHint.Text = _rows.Count == 0
            ? "no recordings on the device"
            : $"{_rows.Count} recording(s) on the device - select the ones to process";
        RaiseStateChanged();
    }
}
