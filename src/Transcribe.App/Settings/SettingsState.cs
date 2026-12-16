using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// What the settings sections show and work with, read once when the
/// settings page opens and again after a setup action: the detected
/// machine, the backend each tool is installed for, the status of the
/// tools (whisper.cpp, llama.cpp, ffmpeg) and of the speaker attribution,
/// and the saved settings.
/// </summary>
public sealed record SettingsState(
    string BaseDir,
    SystemInfo System,
    string WhisperBackend,
    string LlamaBackend,
    IReadOnlyList<ToolStatus> ToolStatuses,
    ToolStatus Ffmpeg,
    ToolStatus Pyannote,
    AppSettings? Settings)
{
    /// <summary>Whether every file of a model is in place ("downloaded"), or not.</summary>
    public const string Downloaded = "downloaded";

    /// <summary>Whether every file of a model is missing.</summary>
    public const string NotDownloaded = "not downloaded";

    /// <summary>The statuses of whisper.cpp and llama.cpp (each for its backend).</summary>
    public IReadOnlyList<ToolStatus> Tools => ToolStatuses;

    /// <summary>The status of whisper.cpp (for its backend).</summary>
    public ToolStatus Whisper => Tools.First(t => t.Spec.Name == "whisper");

    /// <summary>The status of llama.cpp (for its backend).</summary>
    public ToolStatus Llama => Tools.First(t => t.Spec.Name == "llama");

    /// <summary>The models directory in effect: the saved one, or the default under the base directory.</summary>
    public string ModelsDir => Settings?.ModelsDir ?? ModelStore.ModelsRoot(BaseDir);

    /// <summary>The backends keyed by tool name (for provisioning).</summary>
    public Dictionary<string, string> ToolBackends() =>
        new(StringComparer.OrdinalIgnoreCase) { ["whisper"] = WhisperBackend, ["llama"] = LlamaBackend };

    /// <summary>The installed tool's path (a status's path is relative to the base directory).</summary>
    public string ToolPath(ToolStatus status) =>
        Path.Combine(BaseDir, status.Path?.Replace('/', Path.DirectorySeparatorChar) ?? "");

    /// <summary>The path a model's main file is cached at.</summary>
    public string ModelPath(ModelInfo model) => Path.Combine(ModelsDir, model.Family, model.File);

    /// <summary><see cref="Downloaded"/> or <see cref="NotDownloaded"/> (every file of a split model counts).</summary>
    public string ModelFiles(ModelInfo model) =>
        model.Files.All(file => File.Exists(Path.Combine(ModelsDir, model.Family, file))) ? Downloaded : NotDownloaded;

    /// <summary>
    /// Detects the machine and checks every component. The tool checks run
    /// off the caller's thread.
    /// </summary>
    public static async Task<SettingsState> LoadAsync(string baseDir)
    {
        var system = await Task.Run(() => SetupService.DetectSystem());
        var envState = EnvironmentState.Load(baseDir);
        var machineBackend = envState?.TryGetValue("backend", out var recorded) == true && recorded is string s
            ? s
            : SetupService.PickBackend(system);
        // each tool may be installed for its own backend (llama on an Intel
        // GPU runs SYCL while whisper runs Vulkan/CPU)
        var whisperBackend = envState is null
            ? SetupService.PickToolBackend(system, "whisper")
            : Provisioner.ToolBackendFor(envState, "whisper") ?? machineBackend;
        var llamaBackend = envState is null
            ? SetupService.PickToolBackend(system, "llama")
            : Provisioner.ToolBackendFor(envState, "llama") ?? machineBackend;
        var backends = new Dictionary<string, string> { ["whisper"] = whisperBackend, ["llama"] = llamaBackend };
        var pyannoteDevice = Diarization.PickDevice(system);

        var (tools, ffmpeg, pyannote) = await Task.Run(() =>
        {
            var provisioner = new Provisioner(baseDir);
            var tools = Transcribe.Core.Tools.All
                .Select(spec => provisioner.Check(spec, backends[spec.Name]))
                .ToList();
            var ffmpeg = new FfmpegToolchain(baseDir).Check();
            var pyannote = new PyannoteToolchain(baseDir, device: pyannoteDevice).Check();
            return (tools, ffmpeg, pyannote);
        });

        return new SettingsState(baseDir, system, whisperBackend, llamaBackend, tools, ffmpeg, pyannote, AppState.Load(baseDir));
    }
}
