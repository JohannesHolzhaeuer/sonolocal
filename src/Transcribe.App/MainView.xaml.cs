using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Wizard;
using Transcribe.Core;

namespace Transcribe.App;

/// <summary>The screen shown after the first-run wizard: what was set up, and a way to redo it.</summary>
public sealed partial class MainView : UserControl
{
    private readonly SetupService _service;
    private readonly SetupContext _context;
    private readonly Action _rerun;

    public MainView(SetupService service, SetupContext context, Action rerun)
    {
        InitializeComponent();
        _service = service;
        _context = context;
        _rerun = rerun;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var system = await Task.Run(() => _service.DetectSystem());
        var statuses = await Task.Run(() => new Provisioner(_context.BaseDir).CheckAll(Tools.All));
        var backend = Backends.Pick(system);
        var recommendation = Models.Recommend(system, backend);
        var recordingsDir = PlaudState.LoadRecordingsDir(_context.BaseDir);

        SystemText.Text = system.Describe();
        ToolsText.Text = string.Join(Environment.NewLine, statuses.Select(s => s.Describe()));
        ModelsText.Text = $"recommended models: whisper {recommendation.Whisper.Name}, "
            + $"llama {recommendation.Llama.Name}";
        RecordingsText.Text = $"recordings: {recordingsDir ?? "(not set - re-run the wizard)"}";

        var missing = statuses.Where(s => !s.Ok).ToList();
        StatusText.Text = missing.Count == 0
            ? "All tools are in place. Transcription and summarization run entirely on this machine."
            : $"Attention: {string.Join(", ", missing.Select(s => s.Spec.Name))} could not be checked "
              + "(see above). Re-run the setup wizard to fix this.";
    }

    private void OnRerun(object sender, RoutedEventArgs e) => _rerun();
}
