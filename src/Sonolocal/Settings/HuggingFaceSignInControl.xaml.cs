using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sonolocal.Core;

namespace Sonolocal.App.Settings;

/// <summary>
/// The Hugging Face sign-in of the app (see <see cref="HuggingFaceAccount"/>):
/// "Sign in with Hugging Face" runs the OAuth device-code flow - the code to
/// enter at huggingface.co/devices is shown, the device page opens in the
/// browser and the app polls until Hugging Face issues the token - and
/// "Sign out" forgets it. The sign-in is saved in <c>sonolocal.json</c>
/// (<see cref="AppSettings.HfToken"/> and its refresh token, expiry and user);
/// the host is told through <see cref="SettingsChanged"/> whenever the
/// settings changed, so its context follows the new token.
/// </summary>
public sealed partial class HuggingFaceSignInControl : UserControl
{
    private readonly HuggingFaceAccount _account = new();
    private CancellationTokenSource? _cts;
    private DeviceAuthorization? _authorization;
    private string _baseDir = AppPaths.BaseDir;

    /// <summary>Raised after the control saved the settings (signed in, signed out or renewed).</summary>
    public event EventHandler<AppSettings>? SettingsChanged;

    /// <summary>
    /// The note shown while not signed in; <see langword="null"/> = the default note about
    /// the model search. The wizard's speaker page explains the gated pyannote models instead.
    /// </summary>
    public string? SignedOutNote { get; set; }

    public HuggingFaceSignInControl()
    {
        InitializeComponent();
    }

    /// <summary>Shows the saved sign-in of the settings folder.</summary>
    public void Load(string baseDir, AppSettings? settings)
    {
        _baseDir = baseDir;
        Show(settings);
    }

    /// <summary>Renews the saved token when it is about to expire and saves the renewed settings.</summary>
    public async Task<AppSettings> FreshAsync(CancellationToken cancellationToken)
    {
        var settings = AppState.Load(_baseDir) ?? new AppSettings(AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        var fresh = await _account.EnsureFreshAsync(settings, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(fresh, settings))
        {
            // the settings are saved and shown on the UI thread; a closed
            // window (the queue is gone) still keeps the renewed token on disk
            var shown = new TaskCompletionSource();
            if (DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        Save(fresh);
                        shown.SetResult();
                    }
                    catch (Exception exc)
                    {
                        shown.SetException(exc);
                    }
                }))
            {
                await shown.Task;
            }
            else
            {
                AppState.Save(fresh, _baseDir);
            }
        }

        return fresh;
    }

    private void Show(AppSettings? settings)
    {
        var token = settings?.HfToken;
        var signedIn = token is { Length: > 0 };
        StatusText.Text = signedIn
            ? $"Signed in{(settings!.HfUser is { } user ? $" as {user}" : "")}: token {HuggingFaceSection.Masked(token!)}. "
                + "Signed-in searches also see your private and gated repositories, and gated models download once you accepted their terms on Hugging Face."
                + (settings.HfExpiresAt is { } expiry ? $" The sign-in renews itself around {expiry.ToLocalTime():g}." : "")
            : SignedOutNote ?? "Not signed in to Hugging Face: the model search finds public models only, at a lower rate limit.";
        SignInButton.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        SignOutButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnSignIn(object sender, RoutedEventArgs e)
    {
        if (_cts is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        Message.IsOpen = false;
        SignInButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        CodePanel.Visibility = Visibility.Collapsed;
        try
        {
            _authorization = await _account.StartSignInAsync(cts.Token);
            CodeText.Text = _authorization.UserCode;
            CodeNote.Text = $"The code is valid for {_authorization.ExpiresIn / 60} minutes; the app waits for the sign-in meanwhile.";
            CodePanel.Visibility = Visibility.Visible;
            OpenDevicePage(_authorization);
            var credential = await _account.WaitForSignInAsync(_authorization, cts.Token);
            var settings = AppState.Load(_baseDir) ?? new AppSettings(AppPaths.DefaultRecordingsDir, "ble", null, null, null);
            Save(settings with
            {
                HfToken = credential.AccessToken,
                HfRefreshToken = credential.RefreshToken,
                HfExpiresAt = credential.ExpiresAt,
                HfUser = credential.Username,
            });
            ShowMessage(InfoBarSeverity.Success,
                $"Signed in to Hugging Face{(credential.Username is { } name ? $" as {name}" : "")}.");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            ShowMessage(InfoBarSeverity.Informational, "The sign-in was cancelled.");
        }
        catch (Exception exc)
        {
            ShowMessage(InfoBarSeverity.Error, $"The Hugging Face sign-in failed: {exc.Message}");
        }
        finally
        {
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
                _authorization = null;
            }

            CodePanel.Visibility = Visibility.Collapsed;
            CancelButton.Visibility = Visibility.Collapsed;
            SignInButton.IsEnabled = true;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void OnSignOut(object sender, RoutedEventArgs e)
    {
        var settings = AppState.Load(_baseDir) ?? new AppSettings(AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        Save(HuggingFaceAccount.SignOut(settings));
        ShowMessage(InfoBarSeverity.Informational,
            "Signed out of Hugging Face. The token stays valid until you revoke it at huggingface.co/settings/tokens.");
    }

    private void OnOpenDevicePage(object sender, RoutedEventArgs e)
    {
        if (_authorization is { } authorization)
        {
            OpenDevicePage(authorization);
        }
    }

    /// <summary>Opens Hugging Face's device page in the default browser (the complete URI carries the code along).</summary>
    private static void OpenDevicePage(DeviceAuthorization authorization)
    {
        var uri = authorization.VerificationUriComplete ?? authorization.VerificationUri;
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception exc)
        {
            Debug.WriteLine($"could not open {uri}: {exc.Message}");
        }
    }

    private void Save(AppSettings settings)
    {
        AppState.Save(settings, _baseDir);
        Show(settings);
        SettingsChanged?.Invoke(this, settings);
    }

    private void ShowMessage(InfoBarSeverity severity, string message)
    {
        Message.Severity = severity;
        Message.Message = message;
        Message.IsOpen = true;
    }
}
