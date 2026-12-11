using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// The always-available environment check: shows the state of the tools
/// (whisper, llama and local inference models) for the current backend and can
/// set up whatever is missing - or fall back to the full setup wizard.
/// </summary>
public sealed partial class EnvironmentPage : SettingsPage
{
    private readonly SetupService _service;
    private SystemInfo? _system;
    private string _whisperBackend = "cpu";
    private string _llamaBackend = "cpu";
    private string _lastLine = "";
    private bool _busy;
    private bool _toolsIncomplete;
    private bool _qwen4NeedsUpdate;
    private IReadOnlyList<ToolUpdate> _availableUpdates = [];

    /// <summary>The backends keyed by tool name (for provisioning).</summary>
    private Dictionary<string, string> ToolBackends() =>
        new Dictionary<string, string> { ["whisper"] = _whisperBackend, ["llama"] = _llamaBackend };

    /// <summary>Raised when the user wants the full setup wizard instead.</summary>
    public event EventHandler? WizardRequested;

    public EnvironmentPage(SetupService service)
    {
        InitializeComponent();
        _service = service;
    }

    public override string Title => "Environment";

    /// <summary>Makes release updates discovered at startup available on this page.</summary>
    public void SetAvailableUpdates(IReadOnlyList<ToolUpdate> updates)
    {
        _availableUpdates = updates;
        RefreshToolAction();
    }

    /// <summary>Installs accepted updates using each tool's current backend.</summary>
    public Task ApplyAvailableUpdatesAsync() => SetupToolsAsync();

    public override async Task LoadAsync(WorkbenchContext context)
    {
        // Await the current-state check: the startup update offer opens this page
        // and can start provisioning immediately afterward.
        await UpdateAsync();
    }

    private async Task UpdateAsync()
    {
        var baseDir = _service.BaseDir;
        _system = await Task.Run(() => SetupService.DetectSystem());
        var envState = EnvironmentState.Load(baseDir);
        var machineBackend = envState?.TryGetValue("backend", out var recorded) == true && recorded is string s
            ? s
            : SetupService.PickBackend(_system);
        // each tool may be installed for its own backend (llama on an Intel
        // GPU runs SYCL while whisper runs Vulkan/CPU)
        _whisperBackend = envState is null
            ? SetupService.PickToolBackend(_system, "whisper")
            : Provisioner.ToolBackendFor(envState, "whisper") ?? machineBackend;
        _llamaBackend = envState is null
            ? SetupService.PickToolBackend(_system, "llama")
            : Provisioner.ToolBackendFor(envState, "llama") ?? machineBackend;

        var statuses = await Task.Run(() =>
        {
            var provisioner = new Provisioner(baseDir);
            return Tools.All
                .Select(spec => provisioner.Check(spec, spec.Name == "whisper" ? _whisperBackend : _llamaBackend))
                .ToList();
        });
        var settings = AppState.Load(baseDir);
        var recommendedLlama = Models.Recommend(_system, _llamaBackend, settings?.Language ?? "auto").Llama;
        var selectedLlama = Models.Resolve("llama", settings?.LlamaModel ?? recommendedLlama.File);
        _toolsIncomplete = statuses.Any(s => !s.Ok);
        _qwen4NeedsUpdate = settings?.LlamaApi.Enabled != true
            && LlamaRuntime.IsQwen4(selectedLlama)
            && !LlamaRuntime.SupportsQwen4(statuses.FirstOrDefault(s => s.Spec.Name == "llama")?.Version);
        var recordingsDir = settings?.RecordingsDir;
        var modelsDir = settings?.ModelsDir ?? ModelStore.ModelsRoot(baseDir);
        var pyannoteDevice = Diarization.PickDevice(_system);
        var pyannote = await Task.Run(() => new PyannoteToolchain(baseDir, device: pyannoteDevice).Check());

        SystemText.Text = $"{_system.Describe()}   (compute backend: whisper {_whisperBackend} / llama {_llamaBackend})";
        StatusPanel.Children.Clear();
        foreach (var status in statuses)
        {
            var detail = status.Ok
                ? $"installed ({(status.Version ?? status.Path ?? "?")})"
                : status.Detail;
            var update = _availableUpdates.FirstOrDefault(u => u.Spec.Name == status.Spec.Name);
            if (status.Ok && update is not null)
            {
                detail += $" — update available: {update.LatestVersion}";
            }

            StatusPanel.Children.Add(StatusLine(status.Ok, status.Spec.Name, detail));
        }

        StatusPanel.Children.Add(StatusLine(
            recordingsDir is not null, "recordings directory",
            recordingsDir is null ? "not saved yet (the setup wizard picks it)" : recordingsDir));
        StatusPanel.Children.Add(StatusLine(true, "model directory", modelsDir));
        StatusPanel.Children.Add(StatusLine(pyannote.Ok, "speaker attribution (optional)",
            pyannote.Ok ? $"pyannote {pyannote.Version} installed ({pyannoteDevice})" : $"not set up for {pyannoteDevice}"));

        RefreshToolAction();
        SetupPyannoteButton.IsEnabled = !pyannote.Ok;
    }

    private static TextBlock StatusLine(bool ok, string name, string detail) => new()
    {
        Text = $"{(ok ? "✓" : "✗")}  {name} - {detail}",
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
    };

    private void RefreshToolAction()
    {
        SetupToolsButton.IsEnabled = !_busy
            && (_toolsIncomplete || _qwen4NeedsUpdate || _availableUpdates.Count > 0);
        SetupToolsText.Text = _toolsIncomplete
            ? "Set up missing tools"
            : _availableUpdates.Count > 0
                ? $"Update {_availableUpdates.Count} tool{(_availableUpdates.Count == 1 ? "" : "s")}"
                : _qwen4NeedsUpdate
                    ? "Update llama.cpp for Qwen4"
                    : "Set up missing tools";
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RefreshToolAction();
        SetupPyannoteButton.IsEnabled = !busy;
    }

    private void LogLine(string line)
    {
        _lastLine = line;
        LogText.Text += line + Environment.NewLine;
    }

    private async void OnSetupTools(object sender, RoutedEventArgs e) => await SetupToolsAsync();

    private async Task SetupToolsAsync()
    {
        if (_system is null || _busy)
        {
            return;
        }

        var forcedUpdates = _availableUpdates.Select(u => u.Spec.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_qwen4NeedsUpdate)
        {
            forcedUpdates.Add("llama");
        }

        SetBusy(true);
        LogText.Text = "";
        try
        {
            var statuses = await _service.EnsureToolsAsync(
                ToolBackends(),
                _system,
                milestone: line => DispatcherQueue.TryEnqueue(() => LogLine(line)),
                downloadProgress: bytes => DispatcherQueue.TryEnqueue(() =>
                    BusyText.Text = $"{_lastLine} ({Provisioner.HumanSize(bytes)})"),
                forceToolUpdates: forcedUpdates);
            var allReady = statuses.All(s => s.Ok);
            SetAvailableUpdates(_availableUpdates.Where(update =>
                statuses.FirstOrDefault(s => s.Spec.Name == update.Spec.Name)?.Ok != true).ToList());
            if (allReady)
            {
                _service.RecordEnvironment(
                    _whisperBackend == _llamaBackend ? _whisperBackend : "mixed", statuses, ToolBackends());
            }

            BusyText.Text = allReady
                ? "All tools are ready."
                : "Some tools could not be set up; see the ERROR lines in the log.";
        }
        finally
        {
            SetBusy(false);
        }

        await UpdateAsync();
    }

    private async void OnSetupPyannote(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        LogText.Text = "";
        try
        {
            var toolchain = new PyannoteToolchain(
                _service.BaseDir,
                milestone: line => DispatcherQueue.TryEnqueue(() => LogLine(line)),
                device: Diarization.PickDevice(_system));
            var status = await toolchain.EnsureAsync();
            BusyText.Text = status.Ok
                ? "pyannote ready (speaker attribution can be turned on in the workbench or the wizard)."
                : $"pyannote setup failed: {status.Detail}";
        }
        finally
        {
            SetBusy(false);
        }

        await UpdateAsync();
    }

    private void OnWizard(object sender, RoutedEventArgs e) => WizardRequested?.Invoke(this, EventArgs.Empty);
}
