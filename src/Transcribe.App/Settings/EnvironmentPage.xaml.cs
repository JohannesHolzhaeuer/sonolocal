using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// The always-available environment check: shows the state of the tools
/// (whisper, llama, plaude CLI) for the current backend and can set up
/// whatever is missing - or fall back to the full setup wizard.
/// </summary>
public sealed partial class EnvironmentPage : SettingsPage
{
    private readonly SetupService _service;
    private SystemInfo? _system;
    private string _whisperBackend = "cpu";
    private string _llamaBackend = "cpu";
    private string _lastLine = "";
    private bool _busy;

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

    public override Task LoadAsync(WorkbenchContext context)
    {
        // the check always reads the current state from disk (it is opened
        // from any page, wizard or workbench)
        _ = UpdateAsync();
        return Task.CompletedTask;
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
        var plaudeOk = _service.PlaudeAvailable();
        var settings = PlaudState.Load(baseDir);
        var recordingsDir = settings?.RecordingsDir;
        var modelsDir = settings?.ModelsDir ?? ModelStore.ModelsRoot(baseDir);
        var pyannoteDevice = Diarization.PickDevice(_system);
        var pyannote = await Task.Run(() => new PyannoteToolchain(baseDir, device: pyannoteDevice).Check());

        SystemText.Text = $"{_system.Describe()}   (compute backend: whisper {_whisperBackend} / llama {_llamaBackend})";
        StatusPanel.Children.Clear();
        foreach (var status in statuses)
        {
            StatusPanel.Children.Add(StatusLine(
                status.Ok,
                status.Spec.Name,
                status.Ok ? $"installed ({(status.Version ?? status.Path ?? "?")})" : status.Detail));
        }

        StatusPanel.Children.Add(StatusLine(plaudeOk, "plaude CLI (device source)",
            plaudeOk ? "available" : "not set up"));
        StatusPanel.Children.Add(StatusLine(
            recordingsDir is not null, "recordings directory",
            recordingsDir is null ? "not saved yet (the setup wizard picks it)" : recordingsDir));
        StatusPanel.Children.Add(StatusLine(true, "model directory", modelsDir));
        StatusPanel.Children.Add(StatusLine(pyannote.Ok, "speaker attribution (optional)",
            pyannote.Ok ? $"pyannote {pyannote.Version} installed ({pyannoteDevice})" : $"not set up for {pyannoteDevice}"));

        SetupToolsButton.IsEnabled = !statuses.All(s => s.Ok);
        SetupPlaudeButton.IsEnabled = !plaudeOk;
        SetupPyannoteButton.IsEnabled = !pyannote.Ok;
    }

    private static TextBlock StatusLine(bool ok, string name, string detail) => new()
    {
        Text = $"{(ok ? "✓" : "✗")}  {name} - {detail}",
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
    };

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SetupToolsButton.IsEnabled = !busy;
        SetupPlaudeButton.IsEnabled = !busy;
        SetupPyannoteButton.IsEnabled = !busy;
    }

    private void LogLine(string line)
    {
        _lastLine = line;
        LogText.Text += line + Environment.NewLine;
    }

    private async void OnSetupTools(object sender, RoutedEventArgs e)
    {
        if (_system is null || _busy)
        {
            return;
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
                    BusyText.Text = $"{_lastLine} ({Provisioner.HumanSize(bytes)})"));
            if (statuses.All(s => s.Ok))
            {
                _service.RecordEnvironment(
                    _whisperBackend == _llamaBackend ? _whisperBackend : "mixed", statuses, ToolBackends());
            }

            BusyText.Text = statuses.All(s => s.Ok)
                ? "All tools are ready."
                : "Some tools could not be set up; see the ERROR lines in the log.";
        }
        finally
        {
            SetBusy(false);
        }

        await UpdateAsync();
    }

    private async void OnSetupPlaude(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        LogText.Text = "";
        try
        {
            var toolchain = new PlaudToolchain(
                _service.BaseDir,
                milestone: line => DispatcherQueue.TryEnqueue(() => LogLine(line)));
            var status = await toolchain.EnsureAsync();
            BusyText.Text = status.Ok
                ? "plaude CLI ready."
                : $"plaude CLI setup failed: {status.Detail}";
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
