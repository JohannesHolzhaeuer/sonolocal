using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>
/// Shows the model recommendation (preselected) and lets the user pick any model;
/// the choice is persisted with the setup and is the workbench default afterwards.
/// </summary>
public sealed partial class ModelsPage : WizardPage
{
    private sealed record ComboItem(string Name, string Value)
    {
        public override string ToString() => Name;
    }

    private SetupContext? _context;
    private Recommendation? _recommendation;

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

        _context = context;
        _recommendation = Models.Recommend(context.System, context.Backend);
        var settings = PlaudState.Load(context.BaseDir);
        WhisperBox.ItemsSource = Models.WhisperModels.Select(m => new ComboItem(m.Name, m.File)).ToList();
        LlamaBox.ItemsSource = Models.LlamaModels.Select(m => new ComboItem(m.Name, m.File)).ToList();

        Select(WhisperBox, settings?.WhisperModel ?? _recommendation.Whisper.File);
        Select(LlamaBox, settings?.LlamaModel ?? _recommendation.Llama.File);
        ApplyToContext();
        UpdateReasonText();
        CatalogText.Text = string.Join('\n', Models.Catalog());
        return Task.CompletedTask;
    }

    public override bool CanGoForward(SetupContext context) => context.System is not null;

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        // assigning ItemsSource fires the event with an (incomplete) selection: ignore it
        if (_context is null || WhisperBox.SelectedItem is not ComboItem || LlamaBox.SelectedItem is not ComboItem)
        {
            return;
        }

        ApplyToContext();
        UpdateReasonText();
    }

    private void ApplyToContext()
    {
        _context!.WhisperModel = (WhisperBox.SelectedItem as ComboItem)?.Value;
        _context!.LlamaModel = (LlamaBox.SelectedItem as ComboItem)?.Value;
    }

    private void UpdateReasonText()
    {
        if (WhisperBox.SelectedItem is not ComboItem whisperItem
            || LlamaBox.SelectedItem is not ComboItem llamaItem
            || _recommendation is null)
        {
            return;
        }

        if (whisperItem.Value == _recommendation.Whisper.File && llamaItem.Value == _recommendation.Llama.File)
        {
            ReasonText.Text = $"Why: {_recommendation.Reason}";
            return;
        }

        var whisper = Models.Resolve("whisper", whisperItem.Value);
        var llama = Models.Resolve("llama", llamaItem.Value);
        ReasonText.Text =
            $"{whisper.Name}: ~{whisper.RamGb:0.0} GiB, {whisper.Estimate(_context!.Backend)}   |   "
            + $"{llama.Name}: ~{llama.RamGb:0.0} GiB, {llama.Estimate(_context!.Backend)}";
    }

    private static void Select(ComboBox box, string value)
    {
        var item = box.Items.OfType<ComboItem>().FirstOrDefault(i => i.Value == value);
        if (item is not null)
        {
            box.SelectedItem = item;
        }
    }
}
