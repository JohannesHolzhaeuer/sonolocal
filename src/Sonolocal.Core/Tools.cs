namespace Sonolocal.Core;

/// <summary>
/// A tool Sonolocal checks and provisions. Both tools come from
/// <c>ggml-org</c> GitHub releases - only an actual release (e.g.
/// <c>v1.2.0</c>), never a prerelease: llama.cpp publishes its rolling
/// <c>b&lt;number&gt;</c> builds as prereleases. A release is installed from
/// its prebuilt asset when it ships one; the actual releases ship none, so the
/// usual install is a source build of the release's tag.
/// </summary>
/// <param name="Name">"whisper" | "llama".</param>
/// <param name="Repo">GitHub "owner/repo" providing the releases.</param>
/// <param name="BinaryNames">Acceptable executable base names (the first one is the source build's target).</param>
/// <param name="BuildDir">Directory for source checkouts inside the build (temp) area.</param>
public sealed record ToolSpec(
    string Name,
    string Repo,
    IReadOnlyList<string> BinaryNames,
    string BuildDir)
{
    /// <summary>
    /// GitHub's newest actual release of this tool: this endpoint skips drafts
    /// and prereleases by definition, so the rolling build releases need not
    /// be paged through.
    /// </summary>
    public string LatestReleaseApiUrl => $"https://api.github.com/repos/{Repo}/releases/latest";

    /// <summary>
    /// Further CMake targets a source build compiles besides the main binary
    /// (<see cref="BinaryNames"/>[0]): llama.cpp's server, which Transcribe 2
    /// (<see cref="Transcribe2"/>) runs through. A prebuilt release ships every
    /// binary; a source build only compiles what the app runs.
    /// </summary>
    public IReadOnlyList<string> AdditionalBuildTargets { get; init; } = [];

    /// <summary>Every CMake target of a source build.</summary>
    public IReadOnlyList<string> BuildTargets => [BinaryNames[0], .. AdditionalBuildTargets];
}

/// <summary>Required local tools and prebuilt binary selection.</summary>
public static class Tools
{
    public static readonly ToolSpec Whisper =
        new("whisper", "ggerganov/whisper.cpp", ["whisper-cli", "main"], "whisper.cpp");

    public static readonly ToolSpec Llama =
        new("llama", "ggerganov/llama.cpp", ["llama-cli", "main"], "llama.cpp")
        {
            AdditionalBuildTargets = ["llama-server"],
        };

        /// <summary>
    /// ffmpeg (converts locally imported audio files to FLAC). Not part of
    /// <see cref="All"/>: it is optional (only needed for local file imports)
    /// and is provisioned on demand by <see cref="FfmpegToolchain"/> from a
    /// pinned build.
    /// </summary>
    public static readonly ToolSpec Ffmpeg =
        new("ffmpeg", "BtbN/FFmpeg-Builds", ["ffmpeg"], "ffmpeg");

        /// <summary>
    /// The speaker-attribution pipeline (a pinned Python plus a virtual
    /// environment with a torch-free ONNX pipeline and runtime). Not part of
    /// <see cref="All"/>: it is optional (speaker labels are opt-in) and is
    /// provisioned on demand by <see cref="PyannoteToolchain"/>.
    /// </summary>
    public static readonly ToolSpec Pyannote =
        new("pyannote", "pyannote/pyannote-audio", ["python"], "pyannote");

    /// <summary>All tools the setup provisions, in display order.</summary>
    public static readonly IReadOnlyList<ToolSpec> All = [Whisper, Llama];

    public static ToolSpec ByName(string name) =>
        All.FirstOrDefault(t => t.Name == name)
        ?? throw new KeyNotFoundException($"unknown tool '{name}'");

    private static string? OsTagFor(string osName) => osName switch
    {
        "windows" => "win",
        "linux" => "linux",
        "darwin" => "macos",
        _ => null,
    };

    // Markers that identify GPU/alternate builds (never a plain CPU asset).
    private static readonly string[] GpuMarkers =
        ["cuda", "vulkan", "opencl", "openvino", "rocm", "sycl", "zdnn"];

    // Markers that identify non-CLI or foreign-OS assets.
    private static readonly string[] MiscMarkers =
        ["blas", "cublas", "android", "snapdragon", "ios", "xcframework", "ui"];

    /// <summary>Architecture tag used in release asset names, or <see langword="null"/> (unsupported).</summary>
    public static string? ArchTag(string arch) => arch switch
    {
        "x86_64" => "x64",
        "aarch64" => "arm64",
        _ => null,
    };

    /// <summary>
    /// (marker, excludedMarkers) pairs in priority order for one backend/OS/arch.
    /// An asset name matches when it contains the marker, contains none of the excluded
    /// markers, contains the architecture tag, and has a supported archive extension
    /// (all enforced by <see cref="SelectAsset"/>).
    /// </summary>
    public static IReadOnlyList<(string Marker, string[] Excluded)> AssetCandidates(
        string backend, string osName, string arch)
    {
        var osTag = OsTagFor(osName);
        var archTag = ArchTag(arch);
        if (osTag is null || archTag is null)
        {
            return [];
        }

        if (backend == "cuda")
        {
            // "cudart" variants bundle CUDA runtimes for other consumers
            return
            [
                ($"{osTag}-cuda-", ["cudart"]),
                ("ubuntu-cuda-", []),
            ];
        }

        if (backend == "vulkan")
        {
            return
            [
                ($"{osTag}-vulkan-", []),
                ("ubuntu-vulkan-", []),
            ];
        }

        if (backend == "sycl")
        {
            // llama.cpp ships Intel SYCL prebuilts (they bundle the oneAPI
            // runtime); whisper.cpp has no SYCL build, so this never matches
            // its assets
            return [($"{osTag}-sycl-", [])];
        }

        // cpu: prefer explicit cpu builds, then the plain per-OS/arch assets
        var excluded = GpuMarkers.Concat(MiscMarkers).ToArray();
        var candidates = new List<(string, string[])>
        {
            ($"{osTag}-cpu-avx2-", []),
            ($"{osTag}-cpu-", []),
            ($"bin-{osTag}-{archTag}", excluded),
        };
        if (osName == "windows")
        {
            // Legacy whisper plain builds drop the OS tag ("whisper-bin-x64.zip"),
            // but never accept linux/macos assets on Windows.
            candidates.Add(($"bin-{archTag}", excluded.Concat(["ubuntu", "macos"]).ToArray()));
        }
        else if (osName == "linux")
        {
            // Both projects ship the plain linux build as the "ubuntu" asset.
            candidates.Add(($"ubuntu-{archTag}", excluded));
        }
        else
        {
            candidates.Add(($"macos-{archTag}", excluded));
        }

        return candidates;
    }

    /// <summary>
    /// Picks the prebuilt asset for the backend/OS/arch, or <see langword="null"/>
    /// (= no matching prebuilt binary; build from source).
    /// </summary>
    public static string? SelectAsset(IReadOnlyList<string> assetNames, string backend, string osName, string arch)
    {
        var archTag = ArchTag(arch);
        if (archTag is null)
        {
            return null; // unsupported architecture: never trust a prebuilt binary
        }

        foreach (var (marker, excluded) in AssetCandidates(backend, osName, arch))
        {
            foreach (var name in assetNames)
            {
                var low = name.ToLowerInvariant();
                if (!low.Contains(marker, StringComparison.Ordinal))
                {
                    continue;
                }

                if (excluded.Any(ex => low.Contains(ex, StringComparison.Ordinal)))
                {
                    continue;
                }

                if (!low.Contains(archTag, StringComparison.Ordinal))
                {
                    continue; // architecture must match
                }

                if (!low.EndsWith(".zip", StringComparison.Ordinal)
                    && !low.EndsWith(".tar.gz", StringComparison.Ordinal)
                    && !low.EndsWith(".tgz", StringComparison.Ordinal))
                {
                    continue;
                }

                return name;
            }
        }

        return null;
    }
}
