using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Workbench;

/// <summary>Step 2 (cloud source): pick the files in the Plaud cloud account to fetch.</summary>
public sealed partial class CloudPage : WorkbenchPage
{
    private sealed record Row(string Id, string Label, string Detail, bool Imported, double? DurationSeconds);

    private readonly RecordingService _recordings;
    private WorkbenchContext? _context;
    private bool _loaded;
    private bool _busy;

    public CloudPage(RecordingService recordings)
    {
        InitializeComponent();
        _recordings = recordings;
    }

    public override string Title => "Plaud cloud";

    public override async Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        _loaded = true;
        await UpdateStatusAsync();
    }

    public override bool CanGoForward(WorkbenchContext context) => ItemList.SelectedItems.Count > 0;

    public override void CommitSelection(WorkbenchContext context)
    {
        context.Items = ItemList.SelectedItems.OfType<Row>()
            .Select(r => new WorkbenchItem(
                new RecordingService.WorkItem(r.Id, "cloud"),
                r.Label, r.Detail, r.Imported, r.DurationSeconds)
            {
                Settings = FileSettingsSeed.Seed(context, r.Id),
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
        var selected = new HashSet<string>(_context?.Items.Select(i => i.Item.Id) ?? []);
        var rows = files
            .Select(f => new Row(
                f.Id,
                $"{f.Name}  {f.Id}",
                $"{(f.Date is { } date ? date.ToString("yyyy-MM-dd") : "date unknown")}"
                    + $"  {RecordingService.DescribeDuration(f.DurationMs is null ? 0 : f.DurationMs.Value / 1000.0)}"
                    + (Plaud.IsDownloaded(dir, f.Id) ? "   (already downloaded)" : "")
                    + (Plaud.IsImported(dir, f.Id) ? "   ✓ imported" : ""),
                Plaud.IsImported(dir, f.Id),
                f.DurationMs is null ? null : f.DurationMs.Value / 1000.0))
            .ToList();
        ItemList.ItemsSource = rows;
        ItemList.SelectedItems.Clear();
        // re-select the items the user picked in a previous pass
        foreach (var row in rows.Where(r => selected.Contains(r.Id)))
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

        SelectionText.Text = rows.Count == 0
            ? "no files in the Plaud cloud"
            : $"{rows.Count} file(s) in the Plaud cloud (most recent first) - select the ones to process";
        RaiseStateChanged();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => RaiseStateChanged();
}
