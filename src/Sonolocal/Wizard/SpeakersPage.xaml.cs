using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sonolocal.Core;

namespace Sonolocal.App.Wizard;

/// <summary>
/// The optional speaker-attribution step: the toggle, the Hugging Face sign-in
/// (or a pasted token) for the gated models, and the on-demand setup of the
/// pyannote pipeline.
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
        // a sign-in, a sign-out or a renewal saves sonolocal.json itself; the
        // context and the token box follow it
        SignIn.SettingsChanged += OnSettingsChanged;
        SignIn.SignedOutNote = "Not signed in to Hugging Face. The speaker attribution needs a token "
            + "(this sign-in, or a pasted one below) to download its gated models.";
    }

    public override string Title => "Speakers";

    public override async Task LoadAsync(SetupContext context)
    {
        _context = context;
        _loaded = false;
        var saved = AppState.Load(context.BaseDir);
        if (saved is not null)
        {
            context.SpeakerAttribution = saved.SpeakerAttribution;
            context.HfToken = saved.HfToken;
        }

        EnableSwitch.IsOn = context.SpeakerAttribution;
        TokenBox.Text = context.HfToken ?? "";
        SignIn.Load(context.BaseDir, saved);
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
        var settings = AppState.Load(context.BaseDir)
            ?? new AppSettings(context.RecordingsDir, "ble", null, null, null);
        // a token typed or pasted here replaces a sign-in: like in the
        // settings, it has no refresh token, so it is never renewed
        var replacesSignIn = context.HfToken != settings.HfToken;
        AppState.Save(settings with
        {
            SpeakerAttribution = context.SpeakerAttribution,
            HfToken = context.HfToken,
            HfRefreshToken = replacesSignIn ? null : settings.HfRefreshToken,
            HfExpiresAt = replacesSignIn ? null : settings.HfExpiresAt,
            HfUser = replacesSignIn ? null : settings.HfUser,
        }, context.BaseDir);
        RaiseStateChanged();
    }

    /// <summary>
    /// The sign-in control saved the settings (signed in, signed out or
    /// renewed): the context and the token box follow the saved token. The
    /// box's change saves nothing new (the text equals the saved token).
    /// </summary>
    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        if (_context is not { } context)
        {
            return;
        }

        context.HfToken = settings.HfToken;
        TokenBox.Text = settings.HfToken ?? "";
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
