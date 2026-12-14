using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;
using WinRT.Interop;
using Windows.Storage.Pickers;

namespace Transcribe.App.Wizard;

/// <summary>
/// Selects local models/quantizations or an OpenAI-compatible API separately
/// for whisper and the LLM. Local recommendations are RAM-based; settings persist.
/// </summary>
public sealed partial class ModelsPage : WizardPage
{
    private sealed record ComboItem(string Name, string Value)
    {
        public override string ToString() => Name;
    }

    private static readonly ComboItem[] Providers =
    [
        new("Local model (nothing leaves this machine)", "local"),
        new("OpenAI-compatible API (data is sent to the endpoint)", "api"),
    ];

    private readonly Window _window;
    private readonly OpenAiApi _openAi = new();
    private SetupContext? _context;
    private Recommendation? _recommendation;
    private bool _loading;
    private bool _loadingRemoteModels;

    public ModelsPage(Window window)
    {
        InitializeComponent();
        _window = window;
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
        context.Language = settings?.Language ?? "auto";
        context.SummaryLanguage = settings?.SummaryLanguage;
        context.ModelsDir = settings?.ModelsDir ?? ModelStore.ModelsRoot(context.BaseDir);
        context.WhisperApi = settings?.WhisperApi ?? ApiEndpointSettings.WhisperDefault;
        context.LlamaApi = settings?.LlamaApi ?? ApiEndpointSettings.LlamaDefault;
        ModelDirBox.Text = context.ModelsDir;
        _recommendation = Models.Recommend(context.System, context.Backend, context.Language);

        _loading = true;
        LanguageBox.ItemsSource = Models.Languages.Select(l => new ComboItem(l.Name, l.Code)).ToList();
        // the summary language: the operating system's language first, then the catalog (without auto)
        var osLanguage = SummaryCardPrompt.LanguageName(null, CultureInfo.CurrentUICulture) ?? "the transcript's language";
        SummaryLanguageBox.ItemsSource = new List<ComboItem> { new($"Operating system language ({osLanguage})", "") }
            .Concat(Models.Languages.Where(l => l.Code != "auto").Select(l => new ComboItem(l.Name, l.Code)))
            .ToList();
        WhisperProviderBox.ItemsSource = Providers;
        LlamaProviderBox.ItemsSource = Providers;
        WhisperBox.ItemsSource = Models.WhisperModels.Select(m => new ComboItem(m.Name, m.File)).ToList();
        LlamaBox.ItemsSource = Models.LlamaModels.Select(m => new ComboItem(m.Name, m.File)).ToList();
        Select(LanguageBox, context.Language);
        Select(SummaryLanguageBox, context.SummaryLanguage ?? "");
        Select(WhisperBox, settings?.WhisperModel ?? _recommendation.Whisper.File);
        Select(LlamaBox, settings?.LlamaModel ?? _recommendation.Llama.File);
        Select(WhisperProviderBox, context.WhisperApi.Enabled ? "api" : "local");
        Select(LlamaProviderBox, context.LlamaApi.Enabled ? "api" : "local");
        WhisperApiBaseBox.Text = context.WhisperApi.BaseUrl;
        WhisperApiModelBox.Text = context.WhisperApi.Model;
        WhisperApiKeyBox.Password = context.WhisperApi.ApiKey ?? "";
        LlamaApiBaseBox.Text = context.LlamaApi.BaseUrl;
        LlamaApiModelBox.Text = context.LlamaApi.Model;
        LlamaApiKeyBox.Password = context.LlamaApi.ApiKey ?? "";
        _loading = false;

        ApplyToContext();
        CatalogText.Text = string.Join('\n', Models.Catalog());
        return Task.CompletedTask;
    }

    public override bool CanGoForward(SetupContext context) =>
        context.System is not null
        && !string.IsNullOrWhiteSpace(context.ModelsDir)
        && context.WhisperApi.ConfigurationError is null
        && context.LlamaApi.ConfigurationError is null;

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

    private async void OnLoadWhisperModels(object sender, RoutedEventArgs e) => await LoadModelsAsync(whisper: true);

    private async void OnLoadLlamaModels(object sender, RoutedEventArgs e) => await LoadModelsAsync(whisper: false);

    private async Task LoadModelsAsync(bool whisper)
    {
        if (_loadingRemoteModels || _context is null)
        {
            return;
        }

        ApplyToContext();
        var settings = whisper ? _context.WhisperApi : _context.LlamaApi;
        _loadingRemoteModels = true;
        LoadWhisperModelsButton.IsEnabled = false;
        LoadLlamaModelsButton.IsEnabled = false;
        ApiStatusText.Text = $"loading model IDs from {settings.UriEndpoint(OpenAiApi.ModelsRoute)} ...";
        try
        {
            var models = await _openAi.ListModelsAsync(settings);
            var items = models.Select(id => new ComboItem(id, id)).ToList();
            if (whisper)
            {
                WhisperApiModelChoices.ItemsSource = items;
            }
            else
            {
                LlamaApiModelChoices.ItemsSource = items;
            }

            ApiStatusText.Text = $"{models.Count} model ID(s) loaded; choose one or enter a name manually.";
        }
        catch (Exception exc)
        {
            ApiStatusText.Text = $"could not load model IDs: {exc.Message} You can still enter the model name manually.";
        }
        finally
        {
            _loadingRemoteModels = false;
            LoadWhisperModelsButton.IsEnabled = true;
            LoadLlamaModelsButton.IsEnabled = true;
        }
    }

    private void OnWhisperApiModelChoice(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && WhisperApiModelChoices.SelectedItem is ComboItem item)
        {
            WhisperApiModelBox.Text = item.Value;
        }
    }

    private void OnLlamaApiModelChoice(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && LlamaApiModelChoices.SelectedItem is ComboItem item)
        {
            LlamaApiModelBox.Text = item.Value;
        }
    }

    private void OnModelChanged(object sender, SelectionChangedEventArgs e) => ApplyAndValidate();

    private void OnModelChanged(object sender, TextChangedEventArgs e) => ApplyAndValidate();

    private void OnModelChanged(object sender, RoutedEventArgs e) => ApplyAndValidate();

    private void ApplyAndValidate()
    {
        if (!_loading && _context is not null)
        {
            ApplyToContext();
            RaiseStateChanged();
        }
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _context is not { } context || context.System is null
            || LanguageBox.SelectedItem is not ComboItem language)
        {
            return;
        }

        context.Language = language.Value;
        _recommendation = Models.Recommend(context.System, context.Backend, language.Value);
        var selectedFile = (LlamaBox.SelectedItem as ComboItem)?.Value
            ?? context.LlamaModel
            ?? _recommendation.Llama.File;
        var selected = Models.Resolve("llama", selectedFile);
        Select(
            LlamaBox,
            Models.LlamaForRecordingLanguage(selected, context.System, context.Backend, language.Value).File);
        ApplyToContext();
        RaiseStateChanged();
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
        context.WhisperApi = context.WhisperApi with
        {
            Enabled = (WhisperProviderBox.SelectedItem as ComboItem)?.Value == "api",
            BaseUrl = WhisperApiBaseBox.Text.Trim(),
            Model = WhisperApiModelBox.Text.Trim(),
            ApiKey = NullIfBlank(WhisperApiKeyBox.Password),
        };
        context.LlamaApi = context.LlamaApi with
        {
            Enabled = (LlamaProviderBox.SelectedItem as ComboItem)?.Value == "api",
            BaseUrl = LlamaApiBaseBox.Text.Trim(),
            Model = LlamaApiModelBox.Text.Trim(),
            ApiKey = NullIfBlank(LlamaApiKeyBox.Password),
        };
        WhisperLocalPanel.Visibility = context.WhisperApi.Enabled ? Visibility.Collapsed : Visibility.Visible;
        WhisperApiPanel.Visibility = context.WhisperApi.Enabled ? Visibility.Visible : Visibility.Collapsed;
        LlamaLocalPanel.Visibility = context.LlamaApi.Enabled ? Visibility.Collapsed : Visibility.Visible;
        LlamaApiPanel.Visibility = context.LlamaApi.Enabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateReasonText();
    }

    private void UpdateReasonText()
    {
        if (_recommendation is null || _context is null)
        {
            return;
        }

        if (!_context.WhisperApi.Enabled && !_context.LlamaApi.Enabled
            && _context.WhisperModel == _recommendation.Whisper.File
            && _context.LlamaModel == _recommendation.Llama.File)
        {
            ReasonText.Text = $"Why: {_recommendation.Reason}";
            return;
        }

        ReasonText.Text = Describe("whisper", _context.WhisperModel, _context.WhisperApi, _context.WhisperBackend)
            + Environment.NewLine
            + Describe("LLM", _context.LlamaModel, _context.LlamaApi, _context.LlamaBackend);
    }

    private static string Describe(string label, string? file, ApiEndpointSettings api, string backend)
    {
        if (api.Enabled)
        {
            return api.ConfigurationError is { } error
                ? $"{label}: {error}"
                : $"{label}: API {api.Model} @ {api.BaseUrl}";
        }

        var model = Models.Resolve(label == "whisper" ? "whisper" : "llama", file ?? "");
        return $"{label}: {model.Name} — ~{model.RamGb:0.0} GiB working set, {model.Estimate(backend)}";
    }

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void Select(ComboBox box, string value)
    {
        var item = box.Items.OfType<ComboItem>().FirstOrDefault(i => i.Value == value);
        if (item is not null)
        {
            box.SelectedItem = item;
        }
    }
}
