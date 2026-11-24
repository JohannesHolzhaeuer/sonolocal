using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Shows the recommended whisper + llama models and the full catalog.</summary>
public sealed partial class ModelsPage : WizardPage
{
    public ModelsPage()
    {
        InitializeComponent();
    }

    public override string Title => "Models";

    public override Task LoadAsync(SetupContext context)
    {
        if (context.System is null)
        {
            return Task.CompletedTask;
        }

        var recommendation = Models.Recommend(context.System, context.Backend);
        WhisperText.Text =
            $"whisper: {recommendation.Whisper.Name}  (~{recommendation.Whisper.RamGb:0.0} GiB, {recommendation.Whisper.Estimate(context.Backend)})";
        LlamaText.Text =
            $"llama:   {recommendation.Llama.Name}  (~{recommendation.Llama.RamGb:0.0} GiB, {recommendation.Llama.Estimate(context.Backend)})";
        ReasonText.Text = $"Why: {recommendation.Reason}";
        CatalogText.Text = string.Join('\n', Models.Catalog());
        return Task.CompletedTask;
    }

    public override bool CanGoForward(SetupContext context) => context.System is not null;
}
