namespace Transcribe.Core;

/// <summary>
/// A tool transcribe checks and provisions. Both tools come from
/// <c>ggerganov</c> GitHub releases (prebuilt assets when available,
/// source build as fallback).
/// </summary>
/// <param name="Name">"whisper" | "llama".</param>
/// <param name="Repo">GitHub "owner/repo" providing the releases.</param>
/// <param name="BinaryNames">Acceptable executable base names.</param>
/// <param name="BuildDir">Directory for source checkouts inside the build (temp) area.</param>
public sealed record ToolSpec(string Name, string Repo, IReadOnlyList<string> BinaryNames, string BuildDir)
{
    /// <summary>GitHub releases API endpoint for this tool (30 newest releases).</summary>
    public string ReleasesApiUrl => $"https://api.github.com/repos/{Repo}/releases?per_page=30";
}

/// <summary>Required local tools and prebuilt binary selection.</summary>
public static class Tools
{
    public static readonly ToolSpec Whisper =
        new("whisper", "ggerganov/whisper.cpp", ["whisper-cli", "main"], "whisper.cpp");

    public static readonly ToolSpec Llama =
        new("llama", "ggerganov/llama.cpp", ["llama-cli", "main"], "llama.cpp");

    /// <summary>
    /// The plaude CLI (Plaud Note device access). Not part of <see cref="All"/>:
    /// it is optional (the app works without a Plaud device) and is provisioned
    /// separately by <see cref="PlaudToolchain"/> (Rust toolchain + source build).
    /// </summary>
    public static readonly ToolSpec Plaud =
        new("plaud", "Sumatoshi-tech/plaude-cli", ["plaude"], "plaude-cli-master");

    /// <summary>
    /// ffmpeg (converts locally imported audio files to FLAC). Not part of
    /// <see cref="All"/>: it is optional (only needed for local file imports)
    /// and is provisioned on demand by <see cref="FfmpegToolchain"/> from a
    /// pinned build.
    /// </summary>
    public static readonly ToolSpec Ffmpeg =
        new("ffmpeg", "BtbN/FFmpeg-Builds", ["ffmpeg"], "ffmpeg");

    /// <summary>
    /// The official Plaud cloud CLI (a pinned Node.js distribution plus the
    /// @plaud-ai/cli npm package). Not part of <see cref="All"/>: it is
    /// optional (only needed for the Plaud cloud source) and is provisioned
    /// on demand by <see cref="PlaudCloudToolchain"/>.
    /// </summary>
    public static readonly ToolSpec PlaudCloud =
        new("plaud-cloud", "plaud-ai/cli", ["node"], "plaud-cloud");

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
