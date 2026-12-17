using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;
using WinRT.Interop;
using Windows.Storage.Pickers;

namespace Transcribe.App.Wizard;

/// <summary>
/// Selects the local whisper and Llama/Qwen models and quantizations.
/// Local recommendations are RAM-based; settings persist.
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
        Search.ModelAdded += OnModelAdded;
        Search.SettingsChanged += OnSettingsChanged;
    }

    public override string Title => "Models & inference";

    public override Task LoadAsync(SetupContext context)
    {
        if (context.System is null)
        {
            return Task.CompletedTask;
        }

        _context = context;
        var settings = AppState.Load(context.BaseDir);
        context.SummaryLanguage = settings?.SummaryLanguage;
        context.ModelsDir = settings?.ModelsDir ?? ModelStore.ModelsRoot(context.BaseDir);
        context.HubModels = settings?.HubModels ?? [];
        ModelDirBox.Text = context.ModelsDir;
        // the recommendation follows the profiles' languages (the recording
        // language is a profile setting now)
        _recommendation = Models.Recommend(context.System, context.Backend, Profile.RecommendationLanguage(settings?.Profiles ?? []));
        Search.Load(context.BaseDir, context.ModelsDir, context.System.RamGb, context.LlamaBackend);

        _loading = true;
        // the summary language: the operating system's language first, then the catalog (without auto)
        var osLanguage = SummaryCardPrompt.LanguageName(null, CultureInfo.CurrentUICulture) ?? "the transcript's language";
        SummaryLanguageBox.ItemsSource = new List<ComboItem> { new($"Operating system language ({osLanguage})", "") }
            .Concat(Models.Languages.Where(l => l.Code != "auto").Select(l => new ComboItem(l.Name, l.Code)))
            .ToList();
        WhisperBox.ItemsSource = Models.WhisperModels.Select(m => new ComboItem(m.Name, m.File)).ToList();
        LlamaBox.ItemsSource = Models.All("llama", context.HubModels).Select(m => new ComboItem(m.Name, m.File)).ToList();
        Select(SummaryLanguageBox, context.SummaryLanguage ?? "");
        Select(WhisperBox, settings?.WhisperModel ?? _recommendation.Whisper.File);
        Select(LlamaBox, settings?.LlamaModel ?? _recommendation.Llama.File);
        _loading = false;

        ApplyToContext();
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

    private void OnModelChanged(object sender, SelectionChangedEventArgs e) => ApplyAndValidate();

    private void ApplyAndValidate()
    {
        if (!_loading && _context is not null)
        {
            ApplyToContext();
            RaiseStateChanged();
        }
    }

    /// <summary>The summary language: the first entry (an empty value) is the default, the operating system's language.</summary>
    private void OnSummaryLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && _context is { } context && SummaryLanguageBox.SelectedItem is ComboItem language)
        {
            context.SummaryLanguage = language.Value.Length > 0 ? language.Value : null;
            RaiseStateChanged();
        }
    }

    private void ApplyToContext()
    {
        if (_context is not { } context)
        {
            return;
        }

        context.WhisperModel = (WhisperBox.SelectedItem as ComboItem)?.Value;
        context.LlamaModel = (LlamaBox.SelectedItem as ComboItem)?.Value;
        UpdateReasonText();
    }

    private void UpdateReasonText()
    {
        if (_recommendation is null || _context is null)
        {
            return;
        }

        if (_context.WhisperModel == _recommendation.Whisper.File
            && _context.LlamaModel == _recommendation.Llama.File)
        {
            ReasonText.Text = $"Why: {_recommendation.Reason}";
            return;
        }

        ReasonText.Text = Describe("whisper", _context.WhisperModel, _context.WhisperBackend)
            + Environment.NewLine
            + Describe("LLM", _context.LlamaModel, _context.LlamaBackend);
    }

    /// <summary>Describes a model: its needs and its speed on the backend (a searched model resolves through the context's searched models).</summary>
    private string Describe(string label, string? file, string backend)
    {
        var model = Models.Resolve(label == "whisper" ? "whisper" : "llama", file ?? "", _context?.HubModels);
        return $"{label}: {model.Name} — ~{model.RamGb:0.0} GiB working set, {model.Estimate(backend)}";
    }

    /// <summary>A model downloaded through the Hugging Face search: it is offered and selected.</summary>
    private void OnModelAdded(object? sender, ModelInfo model)
    {
        if (_context is not { } context)
        {
            return;
        }

        // the search saved the model in the settings; the context takes them over
        context.HubModels = AppState.Load(context.BaseDir)?.HubModels ?? [];
        LlamaBox.ItemsSource = Models.All("llama", context.HubModels).Select(m => new ComboItem(m.Name, m.File)).ToList();
        Select(LlamaBox, model.File);
        ApplyAndValidate();
    }

    /// <summary>Changed saved settings of the search (a renewed sign-in token, an added model) reach the context.</summary>
    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        if (_context is not { } context)
        {
            return;
        }

        context.HfToken = settings.HfToken;
        context.HubModels = settings.HubModels;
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
