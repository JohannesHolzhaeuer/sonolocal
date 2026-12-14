using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Last wizard page: persists the setup (recordings dir + environment state) and summarizes it.</summary>
public sealed partial class DonePage : WizardPage
{
    private SetupContext? _context;

    public DonePage()
    {
        InitializeComponent();
    }

    public override string Title => "Done";

    public override Task LoadAsync(SetupContext context)
    {
        _context = context;
        if (context.System is not null)
        {
            // keep the saved pull settings (backend/mount), update dir + model choice
            var settings = AppState.Load(context.BaseDir)
                ?? new AppSettings(context.RecordingsDir, "ble", null, null, null);
            AppState.Save(settings with
            {
                RecordingsDir = context.RecordingsDir,
                ModelsDir = context.ModelsDir,
                WhisperModel = context.WhisperModel,
                LlamaModel = context.LlamaModel,
                WhisperApi = context.WhisperApi,
                LlamaApi = context.LlamaApi,
                SpeakerAttribution = context.SpeakerAttribution,
                HfToken = context.HfToken,
                Language = context.Language,
                SummaryLanguage = context.SummaryLanguage,
            }, context.BaseDir);
            var service = new SetupService(context.BaseDir);
            if (context.ToolStatuses.Count == Tools.All.Count && context.ToolStatuses.All(s => s.Ok))
            {
                service.RecordEnvironment(context.Backend, context.ToolStatuses, context.ToolBackends());
            }
        }

        Render(context);
        return Task.CompletedTask;
    }

    private void Render(SetupContext context)
    {
        var lines = new List<string>();
        if (context.System is { } system)
        {
            lines.Add($"backend:   whisper {context.WhisperBackend} / llama {context.LlamaBackend}");
            lines.Add($"whisper:   {ProviderName("whisper", context.WhisperModel, context.WhisperApi)}");
            lines.Add($"llama:     {ProviderName("llama", context.LlamaModel, context.LlamaApi)}");
            lines.Add($"speakers:  {(context.SpeakerAttribution ? "on (pyannote)" : "off")}");
            lines.Add($"language:  {LanguageName(context.Language)}");
            lines.Add($"summary:   {SummaryLanguageName(context.SummaryLanguage)}");
            lines.Add($"whisper + llama installed under: {Path.Combine(context.BaseDir, "tools")}");
        }

        lines.Add($"recordings: {context.RecordingsDir}");
        lines.Add($"models:     {context.ModelsDir}");
        SummaryText.Text = string.Join(Environment.NewLine, lines);

        WarningsText.Text = "";
    }

    public override bool CanGoForward(SetupContext context) => context.System is not null;

    private static string ModelName(string family, string? file) =>
        file is null ? "recommendation" : Models.Resolve(family, file).Name;

    private static string ProviderName(string family, string? file, ApiEndpointSettings api) =>
        api.Enabled ? $"API {api.Model} @ {api.BaseUrl}" : ModelName(family, file);

    private static string LanguageName(string code) =>
        Models.Languages.FirstOrDefault(l => l.Code == code)?.Name ?? code;

    /// <summary>The summary language line: the chosen language, or the operating system's one when none is set.</summary>
    private static string SummaryLanguageName(string? code) =>
        SummaryCardPrompt.LanguageName(code, System.Globalization.CultureInfo.CurrentUICulture) ?? "the transcript's language";
}
