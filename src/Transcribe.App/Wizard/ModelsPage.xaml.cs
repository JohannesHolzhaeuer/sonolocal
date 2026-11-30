using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;
using WinRT.Interop;
using Windows.Storage.Pickers;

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

    private readonly Window _window;
    private SetupContext? _context;
    private Recommendation? _recommendation;
    private bool _loading;

    public ModelsPage(Window window)
    {
        InitializeComponent();
        _window = window;
    }

    public override string Title => "Models";

    public override Task LoadAsync(SetupContext context)
    {
        if (context.System is null)
        {
            return Task.CompletedTask;
        }

        _context = context;
        var settings = PlaudState.Load(context.BaseDir);
        context.Language = settings?.Language ?? "auto";
        context.ModelsDir = settings?.ModelsDir ?? ModelStore.ModelsRoot(context.BaseDir);
        ModelDirBox.Text = context.ModelsDir;

        // the language box goes first: its selection drives the recommendation
        _loading = true;
        LanguageBox.ItemsSource = Models.Languages.Select(l => new ComboItem(l.Name, l.Code)).ToList();
        Select(LanguageBox, context.Language);
        _loading = false;

        _recommendation = Models.Recommend(context.System, context.Backend, context.Language);
        WhisperBox.ItemsSource = Models.WhisperModels.Select(m => new ComboItem(m.Name, m.File)).ToList();
        LlamaBox.ItemsSource = Models.LlamaModels.Select(m => new ComboItem(m.Name, m.File)).ToList();

        Select(WhisperBox, settings?.WhisperModel ?? _recommendation.Whisper.File);
        Select(LlamaBox, settings?.LlamaModel ?? _recommendation.Llama.File);
        ApplyToContext();
        UpdateReasonText();
        CatalogText.Text = string.Join('\n', Models.Catalog());
        return Task.CompletedTask;
    }

    public override bool CanGoForward(SetupContext context) =>
        context.System is not null && !string.IsNullOrWhiteSpace(context.ModelsDir);

    private void OnModelDirChanged(object sender, TextChangedEventArgs e)
    {
        if (_context is not null)
        {
            _context.ModelsDir = ModelDirBox.Text.Trim();
        }

        RaiseStateChanged();
    }

    private async void OnChooseModelDir(object sender, RoutedEventArgs e)
    {
        if (_context is null)
        {
            return;
        }

        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Desktop };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            ModelDirBox.Text = folder.Path;
        }
    }

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        // assigning ItemsSource fires the event with an (incomplete) selection: ignore it
        if (_loading || _context is null
            || WhisperBox.SelectedItem is not ComboItem || LlamaBox.SelectedItem is not ComboItem)
        {
            return;
        }

        ApplyToContext();
        UpdateReasonText();
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _context is not { } context || context.System is null
            || LanguageBox.SelectedItem is not ComboItem language)
        {
            return;
        }

        // changing the language can change the llama recommendation
        // (non-English recordings skip the English-centric models); reapply
        // it - the user can override afterwards
        context.Language = language.Value;
        _recommendation = Models.Recommend(context.System, context.Backend, language.Value);
        Select(LlamaBox, _recommendation.Llama.File);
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
            $"{whisper.Name}: ~{whisper.RamGb:0.0} GiB, {whisper.Estimate(_context!.WhisperBackend)}   |   "
            + $"{llama.Name}: ~{llama.RamGb:0.0} GiB, {llama.Estimate(_context!.LlamaBackend)}";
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
