using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// The llama section: the status of llama.cpp for the backend it is installed
/// for, the Llama/Qwen model that summarizes and corrects (saved in
/// <c>transcribe.json</c>; the machine's recommendation is preselected), and
/// the actions on them: set up or update llama.cpp, download the selected
/// model, and test the model (a short real generation). A Qwen4 model needs
/// a recent llama.cpp build: an older one is offered for update.
/// </summary>
public sealed partial class LlamaSection : SettingsSection
{
    /// <summary>One entry of the model list.</summary>
    private sealed record ModelChoice(ModelInfo Model)
    {
        public override string ToString() => Model.Name;
    }

    private readonly SettingsPage _hub;
    private readonly DownloadDisplay _downloads;
    private WorkbenchContext? _context;
    private bool _busy;
    private bool _loading;

    public LlamaSection(SettingsPage hub)
    {
        InitializeComponent();
        _hub = hub;
        _downloads = new DownloadDisplay(BusyBar, ResultText);
        Search.ModelAdded += OnModelAdded;
        Search.SettingsChanged += OnSettingsChanged;
    }

    public override string Title => "Llama";

    public override string Glyph => "\uE99A";

    /// <summary>
    /// Whether the selected model is a Qwen4 the installed llama.cpp cannot
    /// run (its build is older than <see cref="LlamaRuntime.MinimumQwen4Build"/>).
    /// </summary>
    public bool NeedsNewerBuild { get; private set; }

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        if (_hub.State is not { } state)
        {
            return Task.CompletedTask;
        }

        var llama = state.Llama;
        ToolText.Text = llama.Ok
            ? $"llama.cpp {llama.Version} is installed for {state.LlamaBackend}: {state.ToolPath(llama)}"
            : $"llama.cpp is not installed for {state.LlamaBackend}: {llama.Detail}";

        var settings = state.Settings;
        var recommended = Models.Recommend(
            state.System, state.LlamaBackend, Profile.RecommendationLanguage(settings?.Profiles ?? [])).Llama;
        var selected = Models.Resolve("llama", settings?.LlamaModel ?? recommended.File, settings?.HubModels);
        NeedsNewerBuild = LlamaRuntime.IsQwen4(selected) && !LlamaRuntime.SupportsQwen4(llama.Version);
        UpdateText.Text = _hub.HasUpdate("llama")
            ? "A newer llama.cpp release is available."
            : NeedsNewerBuild
                ? $"This Qwen4 model needs llama.cpp {LlamaRuntime.MinimumQwen4Build} or newer."
                : "";
        SetupButton.IsEnabled = !_busy && (!llama.Ok || _hub.HasUpdate("llama") || NeedsNewerBuild);

        // the catalog's models and the ones added through the Hugging Face search
        ModelBox.ItemsSource = Models.All("llama", settings?.HubModels).Select(m => new ModelChoice(m)).ToList();
        Search.Load(state.BaseDir, state.ModelsDir, state.System?.RamGb ?? 0, state.LlamaBackend);
        _loading = true;
        ModelBox.SelectedItem = ModelBox.Items.OfType<ModelChoice>().FirstOrDefault(c => c.Model.File == selected.File);
        _loading = false;
        ShowModel(selected, state);
        return Task.CompletedTask;
    }

    /// <summary>Describes the selected model: its needs, its speed on this backend and whether it is downloaded.</summary>
    private void ShowModel(ModelInfo model, SettingsState state)
    {
        ModelText.Text = $"{model.Name} ({model.File}): ~{model.RamGb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} GiB RAM, "
            + $"{model.Estimate(state.LlamaBackend)} - {state.ModelFiles(model)}"
            + (model.Note.Length > 0 ? $" - {model.Note}" : "");
        DownloadButton.IsEnabled = !_busy && state.ModelFiles(model) != SettingsState.Downloaded;
        TestButton.IsEnabled = !_busy && state.Llama.Ok;
    }

    /// <summary>
    /// Sets up llama.cpp for its backend, or replaces it with the newest
    /// release when one is available or the selected Qwen4 model needs a
    /// newer build.
    /// </summary>
    public Task EnsureToolAsync() => RunAsync(async log =>
    {
        var state = _hub.State!;
        var status = await _hub.Service.EnsureToolAsync(
            "llama", state.LlamaBackend, state.System,
            milestone: log,
            downloadProgress: (done, total) => DispatcherQueue.TryEnqueue(
                () => _downloads.Show("llama.cpp", done, total)),
            force: _hub.HasUpdate("llama") || NeedsNewerBuild);
        ResultText.Text = status.Ok
            ? $"llama.cpp {status.Version} is ready."
            : $"llama.cpp could not be set up: {status.Detail}";
    });

    /// <summary>Downloads the selected model when it is missing; returns its path.</summary>
    private Task<string> EnsureModelAsync(ModelInfo model, Action<string> log)
    {
        var state = _hub.State!;
        if (state.ModelFiles(model) == SettingsState.Downloaded)
        {
            return Task.FromResult(state.ModelPath(model));
        }

        var store = new ModelStore(
            state.BaseDir, milestone: log, modelsDir: state.ModelsDir,
            downloadProgress: p => DispatcherQueue.TryEnqueue(
                () => _downloads.Show(p.Model.Name, p.BytesDownloaded, p.TotalBytes)));
        return store.EnsureAsync(model);
    }

    // the actions (busy while one runs: the log shows what the tool prints)

    private async void OnSetup(object sender, RoutedEventArgs e) => await EnsureToolAsync();

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (ModelBox.SelectedItem is ModelChoice choice)
        {
            await RunAsync(async log =>
            {
                var path = await EnsureModelAsync(choice.Model, log);
                ResultText.Text = $"{choice.Model.Name} is downloaded: {path}";
            });
        }
    }

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        if (ModelBox.SelectedItem is not ModelChoice choice)
        {
            return;
        }

        await RunAsync(async log =>
        {
            var state = _hub.State!;
            var path = await EnsureModelAsync(choice.Model, log);
            var llama = state.ToolPath(state.Llama);
            ResultText.Text = $"testing {choice.Model.Name} with llama.cpp (it answers \"{ModelTest.LlamaPrompt}\") ...";
            var result = await Task.Run(() => ModelTest.TestLlama(
                llama, path, choice.Model, SystemDetector.DefaultRunner, Environment.ProcessorCount, onLogLine: log));
            ResultText.Text = $"{choice.Model.Name}: {result.Describe()}"
                + (result.Ok ? " - the model loaded and generated text (see the log)." : "");
        });
    }

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _busy || ModelBox.SelectedItem is not ModelChoice choice || _hub.State is not { } state)
        {
            return;
        }

        // the choice is saved right away (the run uses it); the state is
        // read again so the sections show the saved selection
        var settings = state.Settings
            ?? new AppSettings(_context?.RecordingsDir ?? AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        AppState.Save(settings with { LlamaModel = choice.Model.File }, state.BaseDir);
        _ = _hub.RefreshAsync();
    }

    /// <summary>A model downloaded through the Hugging Face search: it is offered, selected and saved as the run's model.</summary>
    private void OnModelAdded(object? sender, ModelInfo model)
    {
        if (_hub.State is not { } state)
        {
            return;
        }

        // the search saved the model in the settings (an older state would
        // not know it): the saved settings are read again
        var settings = AppState.Load(state.BaseDir)
            ?? new AppSettings(_context?.RecordingsDir ?? AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        ModelBox.ItemsSource = Models.All("llama", settings.HubModels).Select(m => new ModelChoice(m)).ToList();
        _loading = true;
        ModelBox.SelectedItem = ModelBox.Items.OfType<ModelChoice>().FirstOrDefault(c => c.Model.File == model.File);
        _loading = false;
        ShowModel(model, state);
        AppState.Save(settings with { LlamaModel = model.File }, state.BaseDir);
        if (_context is not null)
        {
            _context.LlamaModel = model.File;
        }

        _ = _hub.RefreshAsync();
    }

    /// <summary>Changed saved settings of the search (a renewed sign-in token, an added model) reach the context.</summary>
    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        if (_context is not null)
        {
            _context.HfToken = settings.HfToken;
            _context.HubModels = settings.HubModels;
        }
    }

    /// <summary>
    /// Runs an action while the section shows it busy (the progress bar and
    /// the log); the state is read again afterwards, whatever happened.
    /// </summary>
    private async Task RunAsync(Func<Action<string>, Task> action)
    {
        if (_busy || _context is null)
        {
            return;
        }

        _busy = true;
        BusyBar.Visibility = Visibility.Visible;
        LogScroll.Visibility = Visibility.Visible;
        LogText.Text = "";
        ResultText.Text = "";
        SetupButton.IsEnabled = false;
        DownloadButton.IsEnabled = false;
        TestButton.IsEnabled = false;
        try
        {
            await action(line => DispatcherQueue.TryEnqueue(() =>
            {
                LogText.Text += line + Environment.NewLine;
                _downloads.Stop(); // the action's next line: a download that ran is over
            }));
        }
        catch (Exception exc)
        {
            ResultText.Text = "failed: " + exc.Message;
        }
        finally
        {
            _busy = false;
            BusyBar.Visibility = Visibility.Collapsed;
            await _hub.RefreshAsync();
        }
    }
}
