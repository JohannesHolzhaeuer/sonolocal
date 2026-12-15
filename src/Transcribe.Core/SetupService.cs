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
    public bool IsConfigured() => EnvironmentReady() && AppState.LoadRecordingsDir(BaseDir) is not null;

    /// <summary>True when the recorded tool state is complete and all binaries exist.</summary>
    public bool EnvironmentReady() => new Provisioner(BaseDir).EnvironmentReady();

    /// <summary>
    /// True when local-file workbench processing can start without the setup
    /// wizard: whisper and llama are ready and the recordings directory is saved.
    /// </summary>
    public bool WorkbenchReady() => IsConfigured();

    /// <summary>
    /// Ensures both tools are installed (download prebuilt or build source).
    /// <paramref name="backendsByTool"/> holds the backend per tool (the two
    /// do not always share one - e.g. llama on an Intel GPU runs SYCL while
    /// whisper runs Vulkan/CPU); a tool without an entry uses the CPU
    /// backend. Reports milestone lines and each download's progress (the
    /// bytes received so far and the total size) through the callbacks.
    /// <paramref name="forceToolUpdates"/> names installed
    /// tools to replace with the newest usable release even when their checks pass.
    /// </summary>
    public async Task<IReadOnlyList<ToolStatus>> EnsureToolsAsync(
        IReadOnlyDictionary<string, string> backendsByTool,
        SystemInfo system,
        bool dryRun = false,
        Action<string>? milestone = null,
        Action<long, long?>? downloadProgress = null,
        Provisioner? provisioner = null,
        IReadOnlyCollection<string>? forceToolUpdates = null)
    {
        milestone ??= _ => { };
        provisioner ??= CreateProvisioner(milestone, downloadProgress);
        var statuses = new List<ToolStatus>();
        foreach (var spec in Tools.All)
        {
            var backend = backendsByTool.TryGetValue(spec.Name, out var b) ? b : "cpu";
            statuses.Add(await EnsureAsync(spec, backend, system, dryRun, milestone, provisioner,
                    force: forceToolUpdates?.Contains(spec.Name) == true)
                .ConfigureAwait(false));
        }

        return statuses;
    }

    /// <summary>
    /// Ensures one tool (<paramref name="tool"/>: "whisper" or "llama") is
    /// installed for <paramref name="backend"/>: the settings page's
    /// per-tool action. <paramref name="force"/> replaces an installed tool
    /// with the newest usable release (an update).
    /// </summary>
    public async Task<ToolStatus> EnsureToolAsync(
        string tool,
        string backend,
        SystemInfo system,
        bool dryRun = false,
        Action<string>? milestone = null,
        Action<long, long?>? downloadProgress = null,
        Provisioner? provisioner = null,
        bool force = false)
    {
        milestone ??= _ => { };
        provisioner ??= CreateProvisioner(milestone, downloadProgress);
        return await EnsureAsync(Tools.ByName(tool), backend, system, dryRun, milestone, provisioner, force)
            .ConfigureAwait(false);
    }

    private static Task<ToolStatus> EnsureAsync(
        ToolSpec spec, string backend, SystemInfo system, bool dryRun,
        Action<string> milestone, Provisioner provisioner, bool force)
    {
        milestone($"checking {spec.Name} ({backend}) ...");
        return provisioner.EnsureAsync(spec, backend, system.OsName, system.Arch, dryRun, force);
    }

    [ExcludeFromCodeCoverage] // default wiring around the network seams; covered via injected Provisioner
    private Provisioner CreateProvisioner(Action<string> milestone, Action<long, long?>? downloadProgress) =>
        new(
            BaseDir,
            milestone: milestone,
            downloadFile: downloadProgress is null
                ? null
                : (uri, dest, progress, ct) => Provisioner.DefaultDownloadFile(
                    uri, dest, (done, total) =>
                    {
                        progress?.Invoke(done, total);
                        downloadProgress(done, total);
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
