using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// The Hugging Face section: the access token the speaker attribution needs
/// to download pyannote's models, saved in <c>transcribe.json</c>
/// (<see cref="AppSettings.HfToken"/>). The saved token is shown masked.
/// </summary>
public sealed partial class HuggingFaceSection : SettingsSection
{
    private readonly SettingsPage _hub;
    private WorkbenchContext? _context;

    public HuggingFaceSection(SettingsPage hub)
    {
        InitializeComponent();
        _hub = hub;
    }

    public override string Title => "Huggingface";

    public override string Glyph => "\uE72E";

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        TokenBox.Password = "";
        ShowStatus(_hub.State?.Settings?.HfToken);
        return Task.CompletedTask;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var token = TokenBox.Password.Trim();
        if (token.Length == 0)
        {
            ShowMessage(InfoBarSeverity.Error, "Enter the token first (it starts with hf_).");
            return;
        }

        Save(token);
        ShowMessage(InfoBarSeverity.Success, "The token is saved.");
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        Save(null);
        ShowMessage(InfoBarSeverity.Informational, "The token is removed.");
    }

    private void Save(string? token)
    {
        var state = _hub.State;
        var settings = state?.Settings
            ?? new AppSettings(_context?.RecordingsDir ?? AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        AppState.Save(settings with { HfToken = token }, state?.BaseDir ?? _context?.BaseDir);
        if (_context is not null)
        {
            _context.HfToken = token; // the run passes the token to pyannote
        }

        TokenBox.Password = "";
        _ = _hub.RefreshAsync();
    }

    private void ShowStatus(string? token)
    {
        StatusText.Text = token is { Length: > 0 }
            ? $"Saved: {Masked(token)}"
            : "No token is saved.";
    }

    /// <summary>The token's first three and last four characters (a short token shows its last four only).</summary>
    internal static string Masked(string token) =>
        token.Length > 8 ? token[..3] + new string('•', 8) + token[^4..] : new string('•', token.Length);

    private void ShowMessage(InfoBarSeverity severity, string message)
    {
        Message.Severity = severity;
        Message.Message = message;
        Message.IsOpen = true;
    }
}
