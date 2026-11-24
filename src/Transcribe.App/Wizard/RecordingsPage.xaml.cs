using Microsoft.UI.Xaml;
using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Chooses the recordings directory (first run) and reports plaude CLI status.</summary>
public sealed partial class RecordingsPage : WizardPage
{
    private SetupContext? _context;

    public RecordingsPage()
    {
        InitializeComponent();
    }

    public override string Title => "Recordings";

    public override async Task LoadAsync(SetupContext context)
    {
        _context = context;
        var saved = PlaudState.LoadRecordingsDir(context.BaseDir);
        context.RecordingsDir = saved ?? context.RecordingsDir;
        DirBox.Text = context.RecordingsDir;

        var plaude = await Task.Run(Plaud.FindPlaud);
        PlaudText.Text = plaude is null
            ? $"Not found on PATH. The Plaud Note integration needs the plaude CLI: {Plaud.Repo} "
              + "(Rust toolchain; clone the repo and run `make install`). The rest of the setup works without it."
            : $"Found: {plaude}";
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
