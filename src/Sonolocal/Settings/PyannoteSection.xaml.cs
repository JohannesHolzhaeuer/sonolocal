using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sonolocal.App.Workbench;
using Sonolocal.Core;

namespace Sonolocal.App.Settings;

/// <summary>
/// The pyannote section: the status of the speaker attribution (pyannote
/// for the device picked for this machine), whether the attribution is on
/// for recordings without a profile (<see cref="AppSettings.SpeakerAttribution"/>),
/// and the setup or update of the pipeline.
/// </summary>
public sealed partial class PyannoteSection : SettingsSection
{
    private readonly SettingsPage _hub;
    private WorkbenchContext? _context;
    private bool _busy;
    private bool _loading;
    private string _lastLine = "";

    public PyannoteSection(SettingsPage hub)
    {
        InitializeComponent();
        _hub = hub;
    }

    public override string Title => "Pyannote";

    public override string Glyph => "\uE716";

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        if (_hub.State is not { } state)
        {
            return Task.CompletedTask;
        }

        var device = Diarization.PickDevice(state.System);
        StatusText.Text = state.Pyannote.Ok
            ? $"pyannote {state.Pyannote.Version} is set up for {device}: {Path.Combine(state.BaseDir, "tools", "pyannote")}"
            : $"pyannote is not set up for {device}: {state.Pyannote.Detail}";
        var update = _hub.HasUpdate("pyannote");
        UpdateText.Text = update
            ? $"A newer Python ({_hub.LatestVersion("pyannote")}) is available for the pipeline."
            : "";
        SetupButton.IsEnabled = !_busy && (!state.Pyannote.Ok || update);
        _loading = true;
        AttributionSwitch.IsOn = state.Settings?.SpeakerAttribution ?? context.SpeakerAttribution;
        _loading = false;
        return Task.CompletedTask;
    }

    private async void OnSetup(object sender, RoutedEventArgs e) => await EnsureToolAsync();

    /// <summary>
    /// Sets up the pipeline, or replaces its Python with the newest one the
    /// feeds allow (<see cref="SettingsPage.HasUpdate"/>); the log of the
    /// run is shown while it runs.
    /// </summary>
    public Task EnsureToolAsync() => RunAsync(async log =>
    {
        if (_hub.State is not { } state)
        {
            return;
        }

        var toolchain = new PyannoteToolchain(
            state.BaseDir,
            milestone: log,
            device: Diarization.PickDevice(state.System));
        var status = await toolchain.EnsureAsync();
        ResultText.Text = status.Ok
            ? $"pyannote {status.Version} is ready ({Diarization.PickDevice(state.System)})."
            : $"pyannote could not be set up: {status.Detail}";
    });

    private async Task RunAsync(Func<Action<string>, Task> action)
    {
        if (_busy || _context is null)
        {
            return;
        }

        _busy = true;
        SetupButton.IsEnabled = false;
        BusyBar.Visibility = Visibility.Visible;
        LogScroll.Visibility = Visibility.Visible;
        LogText.Text = "";
        ResultText.Text = "";
        try
        {
            await action(line => DispatcherQueue.TryEnqueue(() => LogLine(line)));
        }
        catch (Exception exc)
        {
            ResultText.Text = "failed: " + exc.Message;
        }
        finally
        {
            _busy = false;
            BusyBar.Visibility = Visibility.Collapsed;
            await _hub.RefreshAsync();
        }
    }

    private void LogLine(string line)
    {
        _lastLine = line;
        LogText.Text += line + Environment.NewLine;
    }

    private void OnAttributionToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || _hub.State is not { } state)
        {
            return;
        }

        var settings = state.Settings
            ?? new AppSettings(_context?.RecordingsDir ?? AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        AppState.Save(settings with { SpeakerAttribution = AttributionSwitch.IsOn }, state.BaseDir);
        if (_context is not null)
        {
            _context.SpeakerAttribution = AttributionSwitch.IsOn; // the run's default for recordings without a profile
        }

        _ = _hub.RefreshAsync();
    }
}
