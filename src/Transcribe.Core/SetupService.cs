using System.Diagnostics.CodeAnalysis;

namespace Transcribe.Core;

/// <summary>
/// Orchestrates the first-run setup (what the wizard drives): system
/// detection, backend selection, tool provisioning with progress, model
/// recommendations, and the recordings directory choice.
/// </summary>
public sealed class SetupService
{
    /// <summary>Base directory for tools/models/state (default: <see cref="AppPaths.BaseDir"/>).</summary>
    public string BaseDir { get; }

    public SetupService(string? baseDir = null)
    {
        BaseDir = baseDir ?? AppPaths.BaseDir;
    }

    /// <summary>Detects the host system (OS, CPU, RAM, GPUs, Vulkan).</summary>
    public SystemInfo DetectSystem(SystemDetector.Runner? runner = null) => SystemDetector.Detect(runner);

    /// <summary>Picks the backend for this system (override wins).</summary>
    public string PickBackend(SystemInfo system, string? override_ = null) => Backends.Pick(system, override_);

    /// <summary>
    /// True when the environment is fully configured: the state file is
    /// complete, all tool binaries exist, and a recordings directory is saved.
    /// The wizard only shows on first start, i.e. while this is false.
    /// </summary>
    public bool IsConfigured() => EnvironmentReady() && PlaudState.LoadRecordingsDir(BaseDir) is not null;

    /// <summary>True when the recorded tool state is complete and all binaries exist.</summary>
    public bool EnvironmentReady() => new Provisioner(BaseDir).EnvironmentReady();

    /// <summary>
    /// True when the plaude CLI (the Plaud Note device source) is available:
    /// self-provisioned under the base directory or on the PATH.
    /// </summary>
    public bool PlaudeAvailable() =>
        PlaudToolchain.FindInstalled(BaseDir) is not null || Plaud.FindPlaud() is not null;

    /// <summary>
    /// True when the workbench can start without the setup wizard: whisper and
    /// llama are ready (matching the recorded backend), the recordings
    /// directory is saved, and the plaude CLI is available.
    /// </summary>
    public bool WorkbenchReady() => IsConfigured() && PlaudeAvailable();

    /// <summary>
    /// Ensures both tools are installed (download prebuilt or build source).
    /// Reports milestone lines and current-download byte counts through the
    /// callbacks.
    /// </summary>
    public async Task<IReadOnlyList<ToolStatus>> EnsureToolsAsync(
        string backend,
        SystemInfo system,
        bool dryRun = false,
        Action<string>? milestone = null,
        Action<long>? downloadProgress = null,
        Provisioner? provisioner = null)
    {
        milestone ??= _ => { };
        provisioner ??= CreateProvisioner(milestone, downloadProgress);
        var statuses = new List<ToolStatus>();
        foreach (var spec in Tools.All)
        {
            milestone($"checking {spec.Name} ...");
            statuses.Add(
                await provisioner.EnsureAsync(spec, backend, system.OsName, system.Arch, dryRun)
                    .ConfigureAwait(false));
        }

        return statuses;
    }

    [ExcludeFromCodeCoverage] // default wiring around the network seams; covered via injected Provisioner
    private Provisioner CreateProvisioner(Action<string> milestone, Action<long>? downloadProgress) =>
        new(
            BaseDir,
            milestone: milestone,
            downloadFile: downloadProgress is null
                ? null
                : (uri, dest, progress) => Provisioner.DefaultDownloadFile(
                    uri, dest, bytes =>
                    {
                        progress?.Invoke(bytes);
                        downloadProgress(bytes);
                    }));

    /// <summary>Persists the environment state for the (successful) tool statuses.</summary>
    public Dictionary<string, object> RecordEnvironment(string backend, IEnumerable<ToolStatus> statuses) =>
        new Provisioner(BaseDir).RecordEnvironment(backend, statuses);

    /// <summary>Recommends whisper + llama models for this machine (and the recording's language).</summary>
    public Recommendation RecommendModels(SystemInfo system, string backend, string language = "auto") =>
        Models.Recommend(system, backend, language);
}
