using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App.Settings;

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
        SetupButton.IsEnabled = !_busy;
        _loading = true;
        AttributionSwitch.IsOn = state.Settings?.SpeakerAttribution ?? context.SpeakerAttribution;
        _loading = false;
        return Task.CompletedTask;
    }

    private async void OnSetup(object sender, RoutedEventArgs e)
    {
        if (_busy || _context is null || _hub.State is not { } state)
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
            var toolchain = new PyannoteToolchain(
                state.BaseDir,
                milestone: line => DispatcherQueue.TryEnqueue(() => LogLine(line)),
                device: Diarization.PickDevice(state.System));
            var status = await toolchain.EnsureAsync();
            ResultText.Text = status.Ok
                ? $"pyannote {status.Version} is ready ({Diarization.PickDevice(state.System)})."
                : $"pyannote could not be set up: {status.Detail}";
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
