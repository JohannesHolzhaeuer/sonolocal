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
    public static SystemInfo DetectSystem(SystemDetector.Runner? runner = null) => SystemDetector.Detect(runner);

    /// <summary>Picks the machine-wide backend for this system (override wins).</summary>
    public static string PickBackend(SystemInfo system, string? backendOverride = null) =>
        Backends.Pick(system, backendOverride);

    /// <summary>Picks the backend for one tool (whisper or llama; override wins).</summary>
    public static string PickToolBackend(SystemInfo system, string tool, string? backendOverride = null) =>
        Backends.PickForTool(system, tool, backendOverride);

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
    /// <paramref name="backendsByTool"/> holds the backend per tool (the two
    /// do not always share one - e.g. llama on an Intel GPU runs SYCL while
    /// whisper runs Vulkan/CPU); a tool without an entry uses the CPU
    /// backend. Reports milestone lines and current-download byte counts
    /// through the callbacks.
    /// </summary>
    public async Task<IReadOnlyList<ToolStatus>> EnsureToolsAsync(
        IReadOnlyDictionary<string, string> backendsByTool,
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
            var backend = backendsByTool.TryGetValue(spec.Name, out var b) ? b : "cpu";
            milestone($"checking {spec.Name} ({backend}) ...");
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
                : (uri, dest, progress, ct) => Provisioner.DefaultDownloadFile(
                    uri, dest, (done, total) =>
                    {
                        progress?.Invoke(done, total);
                        downloadProgress(done);
                    }, ct));

    /// <summary>
    /// Persists the environment state for the (successful) tool statuses,
    /// recording each tool's own backend when <paramref name="backendsByTool"/> is given.
    /// </summary>
    public Dictionary<string, object> RecordEnvironment(
        string backend, IEnumerable<ToolStatus> statuses,
        IReadOnlyDictionary<string, string>? backendsByTool = null) =>
        new Provisioner(BaseDir).RecordEnvironment(backend, statuses, backendsByTool);

    /// <summary>Recommends whisper + llama models for this machine (and the recording's language).</summary>
    public static Recommendation RecommendModels(SystemInfo system, string backend, string language = "auto") =>
        Models.Recommend(system, backend, language);
}
