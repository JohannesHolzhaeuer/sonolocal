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
            var settings = PlaudState.Load(context.BaseDir)
                ?? new PlaudSettings(context.RecordingsDir, "ble", null, null, null);
            PlaudState.Save(settings with
            {
                RecordingsDir = context.RecordingsDir,
                ModelsDir = context.ModelsDir,
                WhisperModel = context.WhisperModel,
                LlamaModel = context.LlamaModel,
                SpeakerAttribution = context.SpeakerAttribution,
                HfToken = context.HfToken,
                Language = context.Language,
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
            lines.Add($"whisper:   {ModelName("whisper", context.WhisperModel)}");
            lines.Add($"llama:     {ModelName("llama", context.LlamaModel)}");
            lines.Add($"speakers:  {(context.SpeakerAttribution ? "on (pyannote)" : "off")}");
            lines.Add($"language:  {LanguageName(context.Language)}");
            lines.Add($"whisper + llama installed under: {Path.Combine(context.BaseDir, "tools")}");
        }

        lines.Add($"recordings: {context.RecordingsDir}");
        lines.Add($"models:     {context.ModelsDir}");
        SummaryText.Text = string.Join(Environment.NewLine, lines);

        var plaude = PlaudToolchain.FindInstalled(context.BaseDir) ?? Plaud.FindPlaud();
        WarningsText.Text = plaude is null
            ? "Heads up: the plaude CLI is not set up yet, so Plaud Note recordings cannot be listed or "
              + "downloaded yet. You can provision it in the Recordings step of this wizard "
              + $"(or install it yourself from {Plaud.Repo})."
            : "";
    }

    public override bool CanGoForward(SetupContext context) => context.System is not null;

    private static string ModelName(string family, string? file) =>
        file is null ? "recommendation" : Models.Resolve(family, file).Name;

    private static string LanguageName(string code) =>
        Models.Languages.FirstOrDefault(l => l.Code == code)?.Name ?? code;
}
