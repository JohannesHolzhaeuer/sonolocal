using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>
/// The optional speaker-attribution step: the toggle and the Hugging Face
/// token, plus the on-demand setup of the pyannote pipeline (like the plaude
/// and Plaud cloud cards on the Recordings page).
/// </summary>
public sealed partial class SpeakersPage : WizardPage
{
    private SetupContext? _context;
    private bool _busy;
    // set only after LoadAsync filled the fields: the switch and the token
    // box raise their events while being populated, and those must not
    // persist (saving while the token box is still empty would wipe the
    // saved token)
    private bool _loaded;

    public SpeakersPage()
    {
        InitializeComponent();
    }

    public override string Title => "Speakers";

    public override async Task LoadAsync(SetupContext context)
    {
        _context = context;
        _loaded = false;
        var saved = PlaudState.Load(context.BaseDir);
        if (saved is not null)
        {
            context.SpeakerAttribution = saved.SpeakerAttribution;
            context.HfToken = saved.HfToken;
        }

        EnableSwitch.IsOn = context.SpeakerAttribution;
        TokenBox.Text = context.HfToken ?? "";
        UpdateTokenVisibility();
        _loaded = true;
        await UpdateStatusAsync();
    }

    public override bool CanGoForward(SetupContext context) => true;

    private void OnToggled(object sender, RoutedEventArgs e)
    {
        UpdateTokenVisibility();
        SaveIfLoaded();
    }

    private void OnTokenChanged(object sender, TextChangedEventArgs e) => SaveIfLoaded();

    private void UpdateTokenVisibility()
    {
        TokenPanel.Visibility = EnableSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveIfLoaded()
    {
        if (!_loaded || _context is not { } context)
        {
            return;
        }

        context.SpeakerAttribution = EnableSwitch.IsOn;
        var token = TokenBox.Text.Trim();
        context.HfToken = token.Length == 0 ? null : token;
        var settings = PlaudState.Load(context.BaseDir)
            ?? new PlaudSettings(context.RecordingsDir, "ble", null, null, null);
        PlaudState.Save(settings with
        {
            SpeakerAttribution = context.SpeakerAttribution,
            HfToken = context.HfToken,
        }, context.BaseDir);
        RaiseStateChanged();
    }

    private async Task UpdateStatusAsync()
    {
        var device = Diarization.PickDevice(_context?.System);
        var status = await Task.Run(() => new PyannoteToolchain(_context!.BaseDir, device: device).Check());
        if (status.Ok)
        {
            StatusText.Text = $"Installed: pyannote {status.Version} ({device}, under {Path.Combine(_context!.BaseDir, "tools", "pyannote")}).";
            SetupButton.Visibility = Visibility.Collapsed;
            LogScroll.Visibility = Visibility.Collapsed;
            return;
        }

        StatusText.Text = $"No matching {device} runtime is installed yet. It is downloaded on first use, "
            + "or you can set it up here: pinned Python plus the torch-free ONNX pipeline and runtime. "
            + "CPU fallback is automatic. Everything else works without it.";
        SetupButton.Visibility = Visibility.Visible;
    }

    private async void OnSetup(object sender, RoutedEventArgs e)
    {
        if (_context is null || _busy)
        {
            return;
        }

        _busy = true;
        SetupButton.IsEnabled = false;
        SetupButton.Content = "Setting up pyannote ...";
        LogText.Text = "";
        LogScroll.Visibility = Visibility.Visible;
        var context = _context;

        try
        {
            await Task.Run(() =>
            {
                var toolchain = new PyannoteToolchain(
                    context.BaseDir,
                    milestone: line => DispatcherQueue.TryEnqueue(() =>
                    {
                        LogText.Text += line + Environment.NewLine;
                        LogScroll.ScrollToVerticalOffset(double.PositiveInfinity);
                    }),
                    device: Diarization.PickDevice(context.System));
                return toolchain.EnsureAsync();
            });
            await UpdateStatusAsync();
        }
        finally
        {
            _busy = false;
            SetupButton.IsEnabled = true;
            SetupButton.Content = $"Set up now (Python + pyannote, {Diarization.PickDevice(context.System)})";
        }
    }
}
