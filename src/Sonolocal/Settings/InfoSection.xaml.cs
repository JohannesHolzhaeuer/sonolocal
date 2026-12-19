using System.Reflection;
using Microsoft.UI.Xaml;
using Sonolocal.App.Workbench;
using Sonolocal.Core;

namespace Sonolocal.App.Settings;

/// <summary>
/// The info section: the app's version and folders, the detected hardware
/// with the compute backends picked for it, and every installed component
/// (the tools, the speaker attribution and the selected models).
/// </summary>
public sealed partial class InfoSection : SettingsSection
{
    private readonly SettingsPage _hub;

    public InfoSection(SettingsPage hub)
    {
        InitializeComponent();
        _hub = hub;
    }

    public override string Title => "Info";

    public override string Glyph => "\uE946";

    public override Task LoadAsync(WorkbenchContext context)
    {
        if (_hub.State is not { } state)
        {
            return Task.CompletedTask;
        }

        var version = typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);
        AppText.Text = string.Join(Environment.NewLine, new[]
        {
            $"Version:          {version.Major}.{version.Minor}.{version.Build}",
            $"Program folder:   {AppContext.BaseDirectory}",
            $"Data folder:      {context.BaseDir} (tools and settings)",
            $"Build scratch:    {Provisioner.DefaultBuildArea()} (downloads and builds; safe to delete)",
        });
        LicenseText.Text = "MIT License (LICENSE, in the program folder)"
            + Environment.NewLine
            + "Third-party notices: THIRD-PARTY-NOTICES.md, in the program folder";
        SourceLink.NavigateUri = new Uri("https://github.com/JohannesHolzhaeuer/sonolocal");
        HardwareText.Text = state.System.Describe()
            + Environment.NewLine
            + $"Backends:     whisper {state.WhisperBackend} / llama {state.LlamaBackend} / pyannote {Diarization.PickDevice(state.System)}";

        var settings = state.Settings;
        var recommendationLanguage = Profile.RecommendationLanguage(settings?.Profiles ?? []);
        var lines = new List<string>();
        foreach (var status in state.Tools)
        {
            var backend = status.Spec.Name == "whisper" ? state.WhisperBackend : state.LlamaBackend;
            lines.Add(status.Ok
                ? $"{status.Spec.Name + ".cpp",-16} {status.Version} ({backend}) - {state.ToolPath(status)}"
                : $"{status.Spec.Name + ".cpp",-16} not installed: {status.Detail}");
        }

        lines.Add(state.Ffmpeg.Ok
            ? $"{"ffmpeg",-16} {state.Ffmpeg.Version ?? "?"} - {state.ToolPath(state.Ffmpeg)}"
            : $"{"ffmpeg",-16} not installed (set up on first use)");
        lines.Add(state.Pyannote.Ok
            ? $"{"pyannote",-16} {state.Pyannote.Version} ({Diarization.PickDevice(state.System)})"
            : $"{"pyannote",-16} not set up ({state.Pyannote.Detail})");
        var whisperModel = Models.Resolve("whisper", settings?.WhisperModel
            ?? Models.Recommend(state.System, state.WhisperBackend, recommendationLanguage).Whisper.File, settings?.HubModels);
        var llamaModel = Models.Resolve("llama", settings?.LlamaModel
            ?? Models.Recommend(state.System, state.LlamaBackend, recommendationLanguage).Llama.File, settings?.HubModels);
        lines.Add($"{"whisper model",-16} {whisperModel.Name} ({whisperModel.File}) - {state.ModelFiles(whisperModel)}");
        lines.Add($"{"llama model",-16} {llamaModel.Name} ({llamaModel.File}) - {state.ModelFiles(llamaModel)}");
        lines.Add($"{"models folder",-16} {state.ModelsDir}");
        ComponentsText.Text = string.Join(Environment.NewLine, lines);
        return Task.CompletedTask;
    }

    private void OnWizard(object sender, RoutedEventArgs e) => _hub.OnWizardRequested();
}
