using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// The whisper section: the status of whisper.cpp for the backend it is
/// installed for, the whisper model to transcribe with (saved in
/// <c>transcribe.json</c>; the machine's recommendation is preselected), and
/// the actions on them: set up or update whisper.cpp, download the selected
/// model, and test the model (a short real transcription of silent audio).
/// </summary>
public sealed partial class WhisperSection : SettingsSection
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

    public WhisperSection(SettingsPage hub)
    {
        InitializeComponent();
        _hub = hub;
        _downloads = new DownloadDisplay(BusyBar, ResultText);
        ModelBox.ItemsSource = Models.WhisperModels.Select(m => new ModelChoice(m)).ToList();
    }

    public override string Title => "Whisper";

    public override string Glyph => "\uE720";

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        if (_hub.State is not { } state)
        {
            return Task.CompletedTask;
        }

        var whisper = state.Whisper;
        ToolText.Text = whisper.Ok
            ? $"whisper.cpp {whisper.Version} is installed for {state.WhisperBackend}: {state.ToolPath(whisper)}"
            : $"whisper.cpp is not installed for {state.WhisperBackend}: {whisper.Detail}";
        var update = _hub.HasUpdate("whisper");
        UpdateText.Text = update ? "A newer whisper.cpp release is available." : "";
        SetupButton.IsEnabled = !_busy && (!whisper.Ok || update);

        var settings = state.Settings;
        var recommended = Models.Recommend(
            state.System, state.WhisperBackend, Profile.RecommendationLanguage(settings?.Profiles ?? [])).Whisper;
        var selected = Models.Resolve("whisper", settings?.WhisperModel ?? recommended.File, settings?.HubModels);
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
            + $"{model.Estimate(state.WhisperBackend)} - {state.ModelFiles(model)}";
        DownloadButton.IsEnabled = !_busy && state.ModelFiles(model) != SettingsState.Downloaded;
        TestButton.IsEnabled = !_busy && state.Whisper.Ok;
    }

    /// <summary>
    /// Sets up whisper.cpp for its backend, or replaces it with the newest
    /// release when one is available (<see cref="SettingsPage.HasUpdate"/>).
    /// </summary>
    public Task EnsureToolAsync() => RunAsync(async log =>
    {
        var state = _hub.State!;
        var status = await _hub.Service.EnsureToolAsync(
            "whisper", state.WhisperBackend, state.System,
            milestone: log,
            downloadProgress: (done, total) => DispatcherQueue.TryEnqueue(
                () => _downloads.Show("whisper.cpp", done, total)),
            force: _hub.HasUpdate("whisper"));
        ResultText.Text = status.Ok
            ? $"whisper.cpp {status.Version} is ready."
            : $"whisper.cpp could not be set up: {status.Detail}";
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
            var whisper = state.ToolPath(state.Whisper);
            ResultText.Text = $"testing {choice.Model.Name} with whisper.cpp (a short transcription of silent audio) ...";
            var result = await Task.Run(() => ModelTest.TestWhisper(
                whisper, path, SystemDetector.DefaultRunner, Environment.ProcessorCount, onLogLine: log));
            ResultText.Text = result.Ok
                ? $"{choice.Model.Name}: {result.Describe()} - the model loaded and ran (the silent test audio has nothing to transcribe)."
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
        AppState.Save(settings with { WhisperModel = choice.Model.File }, state.BaseDir);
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
