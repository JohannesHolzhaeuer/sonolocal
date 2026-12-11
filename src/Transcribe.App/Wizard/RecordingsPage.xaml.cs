using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Chooses the directory for locally imported audio and its processing outputs.</summary>
public sealed partial class RecordingsPage : WizardPage
{
    private SetupContext? _context;

    public RecordingsPage()
    {
        InitializeComponent();
    }

    public override string Title => "Recordings";

    public override Task LoadAsync(SetupContext context)
    {
        _context = context;
        var saved = AppState.Load(context.BaseDir);
        if (saved is not null)
        {
            context.RecordingsDir = saved.RecordingsDir;
        }

        DirBox.Text = context.RecordingsDir;
        return Task.CompletedTask;
    }

    public override bool CanGoForward(SetupContext context) => !string.IsNullOrWhiteSpace(context.RecordingsDir);

    private void OnDirChanged(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
    {
        if (_context is not null)
        {
            _context.RecordingsDir = DirBox.Text.Trim();
        }

        RaiseStateChanged();
    }
}
