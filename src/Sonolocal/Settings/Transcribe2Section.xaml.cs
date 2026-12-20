using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sonolocal.App.Workbench;
using Sonolocal.Core;

namespace Sonolocal.App.Settings;

/// <summary>
/// The Transcribe 2 section of the optional speech recognition engine: the
/// status of what it needs (llama.cpp's server in a build that speaks
/// Transcribe 2, the model's files), the Transcribe 2 model the profiles
/// that select the engine transcribe with (saved in <c>sonolocal.json</c>),
/// and the actions on them: update llama.cpp when its build is too old,
/// download the selected model, and test the model (loading it into the
/// server).
/// </summary>
public sealed partial class Transcribe2Section : SettingsSection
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

    public Transcribe2Section(SettingsPage hub)
    {
        InitializeComponent();
        _hub = hub;
        _downloads = new DownloadDisplay(BusyBar, ResultText);
        ModelBox.ItemsSource = Models.TranscribeModels.Select(m => new ModelChoice(m)).ToList();
    }

    public override string Title => "Transcribe 2";

    public override string Glyph => "\uE1D6";

    /// <summary>
    /// Whether the installed llama.cpp is too old for Transcribe 2 (older
    /// than <see cref="LlamaRuntime.MinimumTranscribe2Build"/>) or is not
    /// installed; the Llama section offers the update then.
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
        NeedsNewerBuild = !llama.Ok || !LlamaRuntime.SupportsTranscribe2(llama.Version);
        ToolText.Text = !llama.Ok
            ? $"llama.cpp is not installed for {state.LlamaBackend}: {llama.Detail}"
            : NeedsNewerBuild
                ? $"llama.cpp {llama.Version} is installed for {state.LlamaBackend}, but its server does not speak Transcribe 2 (llama.cpp {LlamaRuntime.MinimumTranscribe2Build} or v1.2.0+ is needed)."
                : $"llama.cpp {llama.Version} is installed for {state.LlamaBackend}: {state.ToolPath(llama)} (its server runs Transcribe 2)";
        UpdateText.Text = _hub.HasUpdate("llama")
            ? "A newer llama.cpp release is available."
            : "";
        SetupButton.IsEnabled = !_busy && (NeedsNewerBuild || _hub.HasUpdate("llama"));

        var settings = state.Settings;
        var selected = Models.Resolve(Transcribe2.Family, settings?.TranscribeModel ?? Models.TranscribeModels[0].File, settings?.HubModels);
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
        TestButton.IsEnabled = !_busy && !NeedsNewerBuild;
    }

    /// <summary>
    /// Replaces llama.cpp with the newest release when one is available or
    /// the installed build does not speak Transcribe 2.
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

    /// <summary>Downloads the selected model when it is missing; returns its decoder path.</summary>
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
            var decoder = await EnsureModelAsync(choice.Model, log);
            var llamaServer = Transcribe2.LlamaServerPath(Path.Combine(state.BaseDir, "tools", Tools.Llama.Name));
            if (llamaServer is null)
            {
                ResultText.Text = "llama-server is not installed (update llama.cpp first).";
                return;
            }

            var encoder = Path.Combine(Path.GetDirectoryName(decoder)!, choice.Model.AdditionalFiles[0]);
            ResultText.Text = $"testing {choice.Model.Name} (loading it into llama-server) ...";
            var result = await ModelTest.TestTranscribe2(
                llamaServer, decoder, encoder, Environment.ProcessorCount, onLogLine: log);
            ResultText.Text = result.Ok
                ? $"{choice.Model.Name}: {result.Describe()} - the model loaded into the server (the silent test audio has nothing to transcribe)."
                : $"{choice.Model.Name}: {result.Describe()}";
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
        AppState.Save(settings with { TranscribeModel = choice.Model.File }, state.BaseDir);
        _ = _hub.RefreshAsync();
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
