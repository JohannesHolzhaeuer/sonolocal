using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sonolocal.Core;

/// <summary>A tool could not be checked, downloaded or built.</summary>
public sealed class ProvisionException : Exception
{
    public ProvisionException(string message)
        : base(message)
    {
    }
}

/// <summary>What a dry-run would do for a missing tool, e.g. ("download", "48.3 MB").</summary>
public sealed record Plan(string Action, string Hint);

/// <summary>Outcome of checking/provisioning one tool.</summary>
/// <param name="Spec">The tool.</param>
/// <param name="Ok">Whether the tool is usable.</param>
/// <param name="Path">Binary path relative to the base directory (posix separators).</param>
/// <param name="Version">Installed version (release tag, "src-&lt;tag&gt;", or null).</param>
/// <param name="Detail">Human-readable problem or plan note.</param>
/// <param name="Planned">Plan for a dry-run, or <see langword="null"/>.</param>
public sealed record ToolStatus(
    ToolSpec Spec,
    bool Ok,
    string? Path = null,
    string? Version = null,
    string Detail = "",
    Plan? Planned = null)
{
    public string Describe()
    {
        var mark = Ok ? "OK " : "FAIL";
        var where = Path is null ? "" : $" -> {Path}";
        var detail = Detail.Length == 0 ? "" : $" - {Detail}";
        return $"[{mark}] {Spec.Name} {Version ?? ""}{where}{detail}";
    }
}

/// <summary>One GitHub release (the fields Sonolocal cares about).</summary>
public sealed record ReleaseInfo(
    [property: JsonPropertyName("tag_name")] string? TagName,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("assets")] List<AssetInfo>? Assets,
    [property: JsonPropertyName("prerelease")] bool Prerelease = false)
{
    public IReadOnlyList<AssetInfo> AssetList => Assets ?? [];
}

/// <summary>One release asset.</summary>
public sealed record AssetInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("digest")] string? Digest = null);

/// <summary>
/// Checks and provisions tools into a base directory:
/// <c>&lt;base&gt;/tools/&lt;tool&gt;/&lt;extracted&gt;</c> plus
/// <c>&lt;base&gt;/environment.json</c>. Files needed to *build* anything
/// (source checkouts, archives, build trees) only ever go into the build area
/// in the temp directory, never into the base directory.
/// All I/O dependencies (release lookup, downloads, external commands) are
/// injectable so the whole flow is unit-testable offline.
/// </summary>
public sealed class Provisioner
{
    private const int Chunk = 1 << 16;

    /// <summary>
    /// Downloads <paramref name="url"/> to <paramref name="dest"/>, returning the
    /// lowercase SHA-256 hex digest of the complete file. <paramref name="progress"/>
    /// reports the bytes on disk so far and the total (Content-Length plus any
    /// resumed prefix, or <see langword="null"/> when unknown).
    /// </summary>
    public delegate Task<string> DownloadFile(
        Uri url,
        string dest,
        Action<long, long?>? progress,
        CancellationToken cancellationToken);

    internal static readonly JsonSerializerOptions ReleaseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    internal static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    /// <summary>Base directory for tools and state (e.g. <c>%APPDATA%\sonolocal</c>).</summary>
    public string BaseDir { get; }

    /// <summary>Scratch area for downloads/builds (default: <c>%TEMP%\sonolocal</c>).</summary>
    public string BuildArea { get; }

    /// <summary>Human-readable milestone lines ("downloading ...", "building ...").</summary>
    public Action<string> Milestone { get; }

    private readonly Func<string, Task<string>> _fetchJson;
    private readonly DownloadFile _downloadFile;
    private readonly SystemDetector.Runner _runner;
    private readonly Func<string, Task<ToolchainResult>> _toolchain;

    public Provisioner(
        string baseDir,
        string? buildArea = null,
        Func<string, Task<string>>? fetchJson = null,
        DownloadFile? downloadFile = null,
        SystemDetector.Runner? runner = null,
        Action<string>? milestone = null,
        Func<string, Task<ToolchainResult>>? toolchain = null)
    {
        BaseDir = baseDir;
        BuildArea = buildArea ?? DefaultBuildArea();
        _fetchJson = fetchJson ?? DefaultFetchJson;
        _downloadFile = downloadFile ?? DefaultDownloadFile;
        _runner = runner ?? SystemDetector.DefaultRunner;
        Milestone = milestone ?? (_ => { });
        _toolchain = toolchain ?? (backend =>
            new BuildToolchain(BuildArea, _fetchJson, _downloadFile, _runner, Milestone).EnsureAsync(backend));
    }

    /// <summary><c>%TEMP%/transcribe</c> on Windows, <c>$TMPDIR</c>/<c>/tmp</c> elsewhere.</summary>
    public static string DefaultBuildArea()
    {
        var root =
            Environment.GetEnvironmentVariable("TEMP")
            ?? Environment.GetEnvironmentVariable("TMPDIR")
            ?? "/tmp";
        return Path.Combine(root, "sonolocal");
    }

    public string ToolDir(ToolSpec spec) => Path.Combine(BaseDir, "tools", spec.Name);

    // -- checks -------------------------------------------------------------

    /// <summary>
    /// Checks whether <paramref name="spec"/> is already provisioned in the base
    /// dir, and - when <paramref name="backend"/> is given - whether the installed
    /// build matches it. A build for a different backend is treated as not
    /// installed (a tool installed for <c>cpu</c> does not satisfy a
    /// <c>vulkan</c> selection). A manifest without a recorded backend is
    /// accepted: it cannot be contradicted.
    /// </summary>
    public ToolStatus Check(ToolSpec spec, string? backend = null)
    {
        var toolDir = ToolDir(spec);
        var manifestPath = Path.Combine(toolDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return new ToolStatus(spec, false, Detail: "not installed");
        }

        string? version;
        string? installedBackend;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            version = document.RootElement.TryGetProperty("version", out var v) ? v.GetString() : "?";
            installedBackend = document.RootElement.TryGetProperty("backend", out var b) ? b.GetString() : null;
        }
        catch (Exception)
        {
            return new ToolStatus(spec, false, Detail: "manifest unreadable");
        }

        if (backend is not null && installedBackend is not null && installedBackend != backend)
        {
            return new ToolStatus(
                spec, false, Version: version,
                Detail: $"installed for '{installedBackend}', but '{backend}' is selected");
        }

        var binary = FindBinary(toolDir, spec.BinaryNames);
        if (binary is null)
        {
            return new ToolStatus(spec, false, Detail: "binary missing");
        }

        var relative = Path.GetRelativePath(BaseDir, binary).Replace('\\', '/');
        return new ToolStatus(spec, true, Path: relative, Version: version);
    }

    public IReadOnlyList<ToolStatus> CheckAll(IEnumerable<ToolSpec> specs, string? backend = null) =>
        specs.Select(spec => Check(spec, backend)).ToList();

    /// <summary>
    /// True when the recorded state is complete, all binaries exist, and - when
    /// the state records a backend - every tool matches it (a backend switch
    /// must re-provision, not silently keep a build for the old backend).
    /// </summary>
    public bool EnvironmentReady()
    {
        var state = EnvironmentState.Load(BaseDir);
        if (state is null || EnvironmentState.IsCurrent(state, BaseDir) is false)
        {
            return false;
        }

        var machineBackend = state.TryGetValue("backend", out var b) ? b as string : null;
        var ok = true;
        foreach (var spec in Tools.All)
        {
            // each tool may be built for its own backend (whisper and llama do
            // not share one); a tool entry without a recorded backend falls
            // back to the machine-wide one
            var toolBackend = ToolBackendFor(state, spec.Name) ?? machineBackend;
            ok = Check(spec, toolBackend).Ok && ok;
        }

        return ok;
    }

    /// <summary>
    /// The backend recorded for one tool in the environment state (schema 2
    /// tool entries), or <see langword="null"/> when the state does not record
    /// one (schema 1 files carry only the machine-wide backend).
    /// </summary>
    public static string? ToolBackendFor(Dictionary<string, object?> state, string toolName)
    {
        if (state.TryGetValue("tools", out var raw) is false
            || raw is not Dictionary<string, object> tools
            || tools.TryGetValue(toolName, out var entry) is false
            || entry is not Dictionary<string, object> tool)
        {
            return null;
        }

        return tool.TryGetValue("backend", out var backend) ? backend as string : null;
    }

    // -- releases -----------------------------------------------------------

    /// <summary>
    /// The newest actual release (GitHub's "latest" release: neither a draft
    /// nor a prerelease) with a tag. The payload is checked again so a feed
    /// that still offers a draft or prerelease is rejected rather than
    /// installed.
    /// </summary>
    public async Task<ReleaseInfo> LatestReleaseAsync(ToolSpec spec)
    {
        string json;
        try
        {
            json = await _fetchJson(spec.LatestReleaseApiUrl).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not fetch {spec.Name} releases: {exc.Message}");
        }

        ReleaseInfo? release;
        try
        {
            release = JsonSerializer.Deserialize<ReleaseInfo>(json, ReleaseJsonOptions);
        }
        catch (Exception)
        {
            throw new ProvisionException($"unexpected releases payload for {spec.Name}");
        }

        if (release is null || release.Draft || release.Prerelease || string.IsNullOrEmpty(release.TagName))
        {
            throw new ProvisionException($"no usable releases found for {spec.Name}");
        }

        return release;
    }

    /// <summary>
    /// The newest actual release and its prebuilt asset for the given
    /// backend/os/arch, when the release ships one. Returns
    /// <c>(release, assetName)</c>; <c>assetName</c> is <see langword="null"/>
    /// when the release ships no matching binary (the caller then builds the
    /// release's tag from source - the usual case: the actual releases carry
    /// no binaries, the prebuilts live in the <c>b&lt;build&gt;</c>
    /// prereleases, which are never used).
    /// </summary>
    public async Task<(ReleaseInfo Release, string? Asset)> FindReleaseAndAssetAsync(
        ToolSpec spec, string backend, string osName, string arch)
    {
        var release = await LatestReleaseAsync(spec).ConfigureAwait(false);
        var names = release.AssetList.Select(a => a.Name).ToList();
        // A release can ship assets for several tools. Prefer this tool's
        // namespace so a llama update never picks a similarly-shaped whisper zip.
        var preferred = names.Where(n => n.StartsWith(spec.Name + "-", StringComparison.OrdinalIgnoreCase)).ToList();
        var asset = Tools.SelectAsset(preferred.Count > 0 ? preferred : names, backend, osName, arch);
        return (release, asset);
    }

    public static string AssetUrl(ReleaseInfo release, string assetName) =>
        release.AssetList.FirstOrDefault(a => a.Name == assetName)?.BrowserDownloadUrl
        ?? throw new ProvisionException($"asset '{assetName}' not in release");

    /// <summary>
    /// Why the SYCL (Intel GPU) backend cannot be provisioned for one tool,
    /// or <see langword="null"/> when it can: whisper.cpp has no SYCL build at
    /// all, and llama.cpp's SYCL binaries are prebuilt only - the portable
    /// MinGW toolchain cannot compile them (the Intel oneAPI DPC++ compiler
    /// is required).
    /// </summary>
    public static string? SyclProblem(ToolSpec spec, bool hasPrebuilt) =>
        spec.Name == "whisper"
            ? "whisper.cpp has no Intel SYCL build - pick the Vulkan or CPU backend for whisper (Vulkan runs on Intel GPUs too)"
            : hasPrebuilt
                ? null
                : "no prebuilt SYCL binary for this OS/architecture, and SYCL cannot be built from source with the portable toolchain (it needs the Intel oneAPI DPC++ compiler) - pick the Vulkan or CPU backend";

    /// <summary>What would be done for a missing tool (dry-run).</summary>
    public async Task<Plan?> PlanAsync(ToolSpec spec, string backend, string osName, string arch)
    {
        var (release, asset) = await FindReleaseAndAssetAsync(spec, backend, osName, arch).ConfigureAwait(false);
        if (backend == "sycl")
        {
            var problem = SyclProblem(spec, asset is not null);
            if (problem is not null)
            {
                return new Plan("not possible", problem);
            }
        }
        else if (asset is null)
        {
            return new Plan(
                "build from source",
                "downloads a portable build toolchain (compiler, CMake, Ninja"
                    + (backend == "vulkan" ? ", Vulkan SDK parts" : "") + ") and builds the source");
        }

        // FindReleaseAndAssetAsync selected this asset from the same list.
        var size = release.AssetList.First(a => a.Name == asset).Size;
        return new Plan("download", HumanSize(size));
    }

    // -- provisioning ---------------------------------------------------------

    /// <summary>Makes sure <paramref name="spec"/> is installed; downloads a prebuilt binary or builds the source.</summary>
    public async Task<ToolStatus> EnsureAsync(
        ToolSpec spec, string backend, string osName, string arch, bool dryRun = false, bool force = false)
    {
        // a build for a different backend counts as missing: it is replaced below
        var status = Check(spec, backend);
        if (status.Ok && !force)
        {
            return status;
        }

        if (dryRun)
        {
            return new ToolStatus(spec, false, Detail: "planned", Planned: await PlanAsync(spec, backend, osName, arch).ConfigureAwait(false));
        }

        try
        {
            await InstallAsync(spec, backend, osName, arch).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            // Mirror the failure into the milestone stream: a failure before
            // the first milestone (release lookup, missing git/cmake) would
            // otherwise leave the wizard log without any explanation.
            Milestone($"ERROR {spec.Name}: {exc.Message}");
            return new ToolStatus(spec, false, Detail: exc.Message);
        }

        return Check(spec);
    }

    private async Task InstallAsync(ToolSpec spec, string backend, string osName, string arch)
    {
        var (release, asset) = await FindReleaseAndAssetAsync(spec, backend, osName, arch).ConfigureAwait(false);
        var tag = release.TagName!;
        if (backend == "sycl")
        {
            var problem = SyclProblem(spec, asset is not null);
            if (problem is not null)
            {
                throw new ProvisionException(problem);
            }
        }

        if (asset is not null)
        {
            await InstallPrebuiltAsync(spec, tag, asset, release, backend).ConfigureAwait(false);
        }
        else
        {
            // no matching prebuilt binary: build this tag from source
            await InstallSourceAsync(spec, tag, backend).ConfigureAwait(false);
        }
    }

    private async Task InstallPrebuiltAsync(
        ToolSpec spec, string tag, string asset, ReleaseInfo release, string backend)
    {
        Directory.CreateDirectory(BuildArea);
        var archivePath = Path.Combine(BuildArea, asset);
        var url = AssetUrl(release, asset);
        TryDelete(archivePath); // a leftover from an interrupted install would block (re)creation
        Milestone($"downloading {asset} ...");
        var sha256 = await _downloadFile(new Uri(url), archivePath, null, CancellationToken.None).ConfigureAwait(false);
        VerifySha256(archivePath, sha256, Sha256FromDigest(release.AssetList.First(a => a.Name == asset).Digest), asset);
        var toolDir = ToolDir(spec);
        DeleteDirectoryTree(toolDir);

        Directory.CreateDirectory(toolDir);
        Milestone($"extracting {asset} ...");
        ExtractArchive(archivePath, toolDir);
        var binary = FindBinary(toolDir, spec.BinaryNames);
        if (binary is null)
        {
            throw new ProvisionException($"binary {string.Join("/", spec.BinaryNames)} not found in {asset}");
        }

        WriteManifest(spec, toolDir, version: tag, source: $"release:{asset}", sha256, backend);
        TryDelete(archivePath);
        Milestone($"{spec.Name} {tag} installed.");
    }

    private async Task InstallSourceAsync(ToolSpec spec, string tag, string backend)
    {
        // The build (toolchain download, source build) is long-running; keep it off the caller's thread.
        await Task.Run(async () =>
        {
            RequireWindows();

            Milestone($"preparing build toolchain for {spec.Name} ...");
            var toolchain = await _toolchain(backend).ConfigureAwait(false);

            // Source tarball from codeload (no git needed; both repos vendor ggml in-tree).
            await BuildToolchain.FetchSourceAsync(
                _downloadFile, BuildArea, spec.Repo, tag, Path.Combine(BuildArea, spec.BuildDir), Milestone)
                .ConfigureAwait(false);
            var src = Path.Combine(BuildArea, spec.BuildDir);

            var build = Path.Combine(src, "build");
            var flags = new List<string> { "-DCMAKE_BUILD_TYPE=Release" };
            if (backend == "cuda")
            {
                flags.Add("-DGGML_CUDA=ON");
            }
            else if (backend == "vulkan" && toolchain.Vulkan is not null)
            {
                flags.Add("-DGGML_VULKAN=ON");
                flags.Add($"-DVulkan_INCLUDE_DIR={toolchain.Vulkan.IncludeDir}");
                flags.Add($"-DVulkan_LIBRARY={toolchain.Vulkan.Library}");
                flags.Add($"-DVulkan_GLSLC_EXECUTABLE={toolchain.Vulkan.Glslc}");
                flags.Add($"-DSPIRV-Headers_DIR={toolchain.Vulkan.SpirvConfigDir}");
            }

            Milestone($"configuring {spec.Name} ({backend}) ...");
            var configure = new List<string> { toolchain.Cmake, "-S", src, "-B", build, "-G", "Ninja" };
            configure.AddRange(flags);
            RunOrThrow(
                "cmake configure failed",
                _runner([..configure], toolchain.Environment, BuildToolchain.ConfigureTimeoutMs));

            Milestone($"building {spec.Name} (this can take a while) ...");
            // Only the targets the app runs (the tool's binary and, for
            // llama.cpp, its server): the default build adds the quantizer and
            // tests the app never runs, and would not finish within the build
            // timeout on a slow machine.
            RunOrThrow(
                "build failed",
                _runner([toolchain.Cmake, "--build", build, "--target", .. spec.BuildTargets, "-j"], toolchain.Environment, BuildToolchain.BuildTimeoutMs));

            var binary = FindBinary(build, spec.BinaryNames);
            if (binary is null)
            {
                throw new ProvisionException($"binary {string.Join("/", spec.BinaryNames)} not found in build output");
            }

            // Ship the whole folder containing the binary (DLLs, libs) plus the
            // toolchain runtime DLLs the build depends on (MinGW runtime, vulkan-1.dll).
            CopyBinaryDir(spec, binary, toolchain.RuntimeDlls);
            WriteManifest(spec, ToolDir(spec), version: $"src-{tag}", source: $"build:{backend}", sha256: null, backend);
            Milestone($"{spec.Name} {tag} built from source.");
        }).ConfigureAwait(false);
    }

    [ExcludeFromCodeCoverage] // the app is Windows-only; the branch is unreachable on the test host
    private static void RequireWindows()
    {
        if (OperatingSystem.IsWindows() is false)
        {
            throw new ProvisionException("building from source is currently only supported on Windows");
        }
    }

    private static void RunOrThrow(string context, (int ReturnCode, string Stdout) result)
    {
        if (result.ReturnCode != 0)
        {
            var detail = result.Stdout.Trim();
            detail = detail.Length > 500 ? detail[^500..] : detail;
            throw new ProvisionException($"{context}: {detail}");
        }
    }

    private void CopyBinaryDir(ToolSpec spec, string binary, IReadOnlyList<string> runtimeDlls)
    {
        var sourceDir = Path.GetDirectoryName(binary)!;
        var toolDir = ToolDir(spec);
        DeleteDirectoryTree(toolDir);
        CopyDirectory(sourceDir, toolDir);
        foreach (var dll in runtimeDlls)
        {
            if (File.Exists(dll))
            {
                File.Copy(dll, Path.Combine(toolDir, Path.GetFileName(dll)), overwrite: true);
            }
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            // build symbols are not needed at runtime
            if (Path.GetExtension(file).ToLowerInvariant() is ".pdb" or ".ilk")
            {
                continue;
            }

            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)));
        }
    }

    private static void WriteManifest(ToolSpec spec, string toolDir, string version, string source, string? sha256, string backend)
    {
        var manifest = new Dictionary<string, object?>
        {
            ["tool"] = spec.Name,
            ["version"] = version,
            ["source"] = source,
            ["backend"] = backend,
            ["sha256"] = sha256,
            ["installed_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        File.WriteAllText(
            Path.Combine(toolDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, IndentedJsonOptions) + "\n");
    }

    /// <summary>
    /// Persists environment.json for the given (successful) statuses.
    /// <paramref name="backendsByTool"/> records each tool's own backend in
    /// its entry (whisper and llama do not always share one); <see
    /// langword="null"/> keeps the machine-wide <paramref name="backend"/> for
    /// all of them.
    /// </summary>
    public Dictionary<string, object> RecordEnvironment(
        string backend, IEnumerable<ToolStatus> statuses,
        IReadOnlyDictionary<string, string>? backendsByTool = null)
    {
        var tools = new Dictionary<string, (string Binary, string Version)>();
        foreach (var status in statuses)
        {
            if (status.Ok && status.Path is not null)
            {
                tools[status.Spec.Name] = (status.Path, status.Version ?? "");
            }
        }

        return EnvironmentState.Save(BaseDir, backend, tools, backendsByTool);
    }

    // -- file helpers -----------------------------------------------------------

    /// <summary>
    /// Deletes a directory tree, or nothing when it does not exist. Git marks
    /// its pack files (<c>pack-*.idx</c> &amp; co) read-only, and .NET's
    /// <see cref="Directory.Delete(string, bool)"/> refuses to remove read-only
    /// files, so the attribute is cleared first; a leftover clone from an
    /// interrupted build must never break the next provisioning run.
    /// </summary>
    public static void DeleteDirectoryTree(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }

    /// <summary>Extracts a .zip / .tar.gz into <paramref name="dest"/> (skips path-traversal entries).</summary>
    public static void ExtractArchive(string archive, string dest)
    {
        var destPath = Path.GetFullPath(dest);
        var name = Path.GetFileName(archive).ToLowerInvariant();
        if (name.EndsWith(".zip", StringComparison.Ordinal))
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                // directory entries are not needed: the parent of every file entry is created below
                // (and ExtractToFile mishandles them - a target with a trailing separator is
                // treated as a file)
                if (entry.FullName.EndsWith('/'))
                {
                    continue;
                }

                var target = Path.GetFullPath(Path.Combine(destPath, entry.FullName));
                if (!target.StartsWith(destPath, StringComparison.Ordinal))
                {
                    continue;
                }

                // archives often omit directory entries; ExtractToFile does not create parents
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
        }
        else if (name.EndsWith(".tar.gz", StringComparison.Ordinal) || name.EndsWith(".tgz", StringComparison.Ordinal))
        {
            // System.IO.Compression does not read tar; use the tar CLI (present on Linux/macOS,
            // and on Windows via tar.exe since Windows 10).
            var (rc, output) = SystemDetector.DefaultRunner(["tar", "-xzf", archive, "-C", dest], null);
            if (rc != 0)
            {
                throw new ProvisionException($"tar failed: {output.Trim()}");
            }
        }
        else
        {
            throw new ProvisionException($"unsupported archive type: {Path.GetFileName(archive)}");
        }
    }

    /// <summary>First file with the exact name <paramref name="fileName"/> under <paramref name="root"/>, or <see langword="null"/>.</summary>
    public static string? FindFile(string root, string fileName)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        var atRoot = Path.Combine(root, fileName);
        if (File.Exists(atRoot))
        {
            return atRoot;
        }

        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderBy(d => d, StringComparer.Ordinal))
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// First executable under <paramref name="root"/> whose base name is in
    /// <paramref name="names"/>, preferring the names in the given order (e.g.
    /// <c>whisper-cli</c> before the deprecated <c>main</c> stub shipped alongside it).
    /// Within a name the root level comes first (some releases ship the binary at the
    /// archive root), then subdirectories in deterministic order.
    /// </summary>
    public static string? FindBinary(string root, IEnumerable<string> names)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        // The root level first (some releases ship the binary at the archive root),
        // then subdirectories in deterministic order.
        var files = Directory.EnumerateFiles(root).OrderBy(f => f, StringComparer.Ordinal)
            .Concat(Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                .OrderBy(d => d, StringComparer.Ordinal)
                .SelectMany(d => Directory.EnumerateFiles(d).OrderBy(f => f, StringComparer.Ordinal)))
            .ToList();

        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            var wanted = new HashSet<string>([name], StringComparer.Ordinal);
            foreach (var file in files)
            {
                var match = IsBinary(file, wanted);
                if (match is not null)
                {
                    return match;
                }
            }
        }

        return null;
    }

    private static string? IsBinary(string file, HashSet<string> wanted)
    {
        var stem = Path.GetFileNameWithoutExtension(file);
        if (!wanted.Contains(stem, StringComparer.Ordinal))
        {
            return null;
        }

        var extension = Path.GetExtension(file).ToLowerInvariant();
        if (extension is ".exe" or ".bat" or ".cmd")
        {
            return file;
        }

        return NativeBinary(file, extension);
    }

    [ExcludeFromCodeCoverage] // host-OS dependent (OperatingSystem.IsWindows); the
                              // Unix-only branch is unreachable on a Windows host
    private static string? NativeBinary(string file, string extension) =>
        extension.Length == 0 && OperatingSystem.IsWindows() is false && IsExecutable(file) ? file : null;

    [ExcludeFromCodeCoverage] // Unix-only branch (never taken on a Windows host)
    private static bool IsExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            return File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute);
        }
        catch (Exception)
        {
            return false;
        }
    }

    [ExcludeFromCodeCoverage] // best-effort cleanup of the downloaded archive
    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // best-effort cleanup of the archive
        }
    }

    // -- default I/O ------------------------------------------------------------

    [ExcludeFromCodeCoverage] // network seam; tested via the injectable fetchJson
    internal static async Task<string> DefaultFetchJson(string url)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"transcribe/{Version()}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return await client.GetStringAsync(url).ConfigureAwait(false);
    }

    /// <summary>How a download should react to a server response.</summary>
    public enum ResumeDecision
    {
        /// <summary>Append the body to the existing file (206 Partial Content).</summary>
        Append,

        /// <summary>Truncate the file and restart the hash (200 OK).</summary>
        Restart,

        /// <summary>Delete the file and retry without a Range header (416).</summary>
        Retry,

        /// <summary>Any other status: fail the download.</summary>
        Fail,
    }

    /// <summary>Maps a response status to the resume decision for a download.</summary>
    public static ResumeDecision DecideResume(HttpStatusCode status) => status switch
    {
        HttpStatusCode.PartialContent => ResumeDecision.Append,
        HttpStatusCode.OK => ResumeDecision.Restart,
        HttpStatusCode.RequestedRangeNotSatisfiable => ResumeDecision.Retry,
        _ => ResumeDecision.Fail,
    };

    /// <summary>
    /// Rejects a partial response that cannot belong to the requested resumed
    /// prefix. This prevents appending a different range or accepting a partial
    /// representation when no range was requested at all.
    /// </summary>
    internal static void ValidateResumeResponse(HttpResponseMessage response, bool resumed, long existing)
    {
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            return;
        }

        var range = response.Content.Headers.ContentRange;
        if (!resumed)
        {
            throw new HttpRequestException("received a partial response without requesting a range");
        }

        if (range?.From != existing)
        {
            throw new HttpRequestException(
                $"server returned an invalid resume offset; expected {existing}");
        }

        if (response.Content.Headers.ContentLength is { } body
            && range.To.GetValueOrDefault() - existing + 1 != body)
        {
            throw new HttpRequestException("the partial response's Content-Range and Content-Length disagree");
        }
    }

    /// <summary>
    /// Integer download percent (0–100), or <see langword="null"/> when the total is unknown.
    /// </summary>
    public static int? Percent(long done, long? total)
    {
        if (total is not { } t || t <= 0)
        {
            return null;
        }

        if (done <= 0)
        {
            return 0;
        }

        if (done >= t)
        {
            return 100;
        }

        return (int)(done * 100 / t);
    }

    /// <summary>
    /// Extracts the hex digest from a GitHub release asset <c>digest</c> field
    /// (<c>sha256:&lt;hex&gt;</c>), or <see langword="null"/> when absent or in another form.
    /// </summary>
    public static string? Sha256FromDigest(string? digest)
    {
        if (digest is null)
        {
            return null;
        }

        const string prefix = "sha256:";
        return digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? digest[prefix.Length..]
            : null;
    }

    /// <summary>
    /// Verifies <paramref name="actual"/> against <paramref name="expected"/> (case-insensitive).
    /// When <paramref name="expected"/> is <see langword="null"/>, does nothing. On a mismatch,
    /// deletes <paramref name="path"/> and throws a <see cref="ProvisionException"/>.
    /// </summary>
    public static void VerifySha256(string path, string actual, string? expected, string what)
    {
        if (expected is null)
        {
            return;
        }

        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(path);
            throw new ProvisionException($"checksum mismatch for {what}: expected {expected}, got {actual}");
        }
    }

    private static readonly HttpClient DownloadClient = CreateDownloadClient();

    [ExcludeFromCodeCoverage]
    private static HttpClient CreateDownloadClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"transcribe/{Version()}");
        return client;
    }

    /// <summary>
    /// Streams <paramref name="url"/> to <paramref name="dest"/>, resuming an existing partial
    /// file, and returns the lowercase SHA-256 hex digest of the complete file.
    /// </summary>
    [ExcludeFromCodeCoverage] // network seam; tested via the injectable downloadFile
    public static Task<string> DefaultDownloadFile(
        Uri url, string dest, Action<long, long?>? progress, CancellationToken cancellationToken) =>
        DownloadAsync(url, null, dest, progress, cancellationToken);

    /// <summary>
    /// <see cref="DefaultDownloadFile"/> with an <c>Authorization</c> header
    /// (<paramref name="authorization"/>): a searched model is downloaded as
    /// the signed-in Hugging Face user, so gated repositories the user has
    /// accepted the terms of work too.
    /// </summary>
    [ExcludeFromCodeCoverage] // network seam
    public static Task<string> DefaultDownloadFileAuthorized(
        Uri url, string? authorization, string dest, Action<long, long?>? progress, CancellationToken cancellationToken) =>
        DownloadAsync(url, authorization, dest, progress, cancellationToken);

    [ExcludeFromCodeCoverage] // network seam
    private static async Task<string> DownloadAsync(
        Uri url, string? authorization, string dest, Action<long, long?>? progress, CancellationToken cancellationToken)
    {
        var digest = SHA256.Create();
        long existing = 0;
        if (File.Exists(dest))
        {
            existing = new FileInfo(dest).Length;
            if (existing > 0)
            {
                await HashExistingAsync(dest, digest, cancellationToken).ConfigureAwait(false);
            }
        }

        var resume = existing > 0;
        var representationTag = dest + ".etag";
        var retried = false;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (authorization is not null)
            {
                request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
            }

            if (resume)
            {
                request.Headers.Range = new RangeHeaderValue(existing, null);
                if (File.Exists(representationTag)
                    && EntityTagHeaderValue.TryParse(
                        File.ReadAllText(representationTag).Trim(), out var tag)
                    && tag.IsWeak is false)
                {
                    request.Headers.IfRange = new RangeConditionHeaderValue(tag);
                }
            }

            using var response = await DownloadClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            ValidateResumeResponse(response, resume, existing);
            switch (DecideResume(response.StatusCode))
            {
                case ResumeDecision.Append:
                    if (response.Headers.ETag is { } appendedTag)
                    {
                        File.WriteAllText(representationTag, appendedTag.ToString());
                    }

                    await AppendAsync(response, dest, digest, existing, progress, cancellationToken)
                        .ConfigureAwait(false);
                    digest.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    return Convert.ToHexString(digest.Hash!).ToLowerInvariant();
                case ResumeDecision.Restart:
                    TryDelete(representationTag);
                    if (response.Headers.ETag is { } restartedTag)
                    {
                        File.WriteAllText(representationTag, restartedTag.ToString());
                    }

                    digest.Dispose();
                    digest = SHA256.Create();
                    existing = 0;
                    await AppendAsync(response, dest, digest, 0, progress, cancellationToken)
                        .ConfigureAwait(false);
                    digest.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    return Convert.ToHexString(digest.Hash!).ToLowerInvariant();
                case ResumeDecision.Retry:
                    if (retried)
                    {
                        throw new HttpRequestException(
                            $"unexpected status {(int)response.StatusCode} from {url}");
                    }

                    retried = true;
                    TryDelete(dest);
                    TryDelete(representationTag);
                    digest.Dispose();
                    digest = SHA256.Create();
                    existing = 0;
                    resume = false;
                    continue;
                default:
                    throw new HttpRequestException(
                        $"unexpected status {(int)response.StatusCode} from {url}");
            }
        }
    }

    [ExcludeFromCodeCoverage]
    private static async Task HashExistingAsync(
        string dest, SHA256 digest, CancellationToken cancellationToken)
    {
        var buffer = new byte[Chunk];
        await using var stream = File.OpenRead(dest);
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            digest.TransformBlock(buffer, 0, read, buffer, 0);
        }
    }

    internal static async Task AppendAsync(
        HttpResponseMessage response,
        string dest,
        SHA256 digest,
        long existing,
        Action<long, long?>? progress,
        CancellationToken cancellationToken)
    {
        long? total = response.Content.Headers.ContentRange is { } range
            ? range.Length ?? (range.To.GetValueOrDefault() + 1)
            : response.Content.Headers.ContentLength is { } length ? existing + length : null;
        var buffer = new byte[Chunk];
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var handle = new FileStream(
            dest, existing > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, Chunk, useAsync: true);
        long done = existing;
        progress?.Invoke(done, total);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            var read = await stream.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            await handle.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            digest.TransformBlock(buffer, 0, read, buffer, 0);
            done += read;
            progress?.Invoke(done, total);
            stall.CancelAfter(TimeSpan.FromSeconds(60));
        }

        if (total is { } expected && done != expected)
        {
            throw new HttpRequestException(
                $"download ended after {done} bytes, but the server announced {expected}");
        }
    }

    [ExcludeFromCodeCoverage] // only used by the excluded network seams
    private static string Version()
    {
        try
        {
            return typeof(Provisioner).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }
        catch (Exception)
        {
            return "0.0.0";
        }
    }

    /// <summary>``5 B`` / ``2.0 KB`` / ``1.2 MB`` / ``1.5 GB`` (binary units, one decimal, invariant culture).</summary>
    public static string HumanSize(long numBytes)
    {
        var value = (double)numBytes;
        foreach (var unit in new[] { "B", "KB", "MB" })
        {
            if (value < 1024)
            {
                return unit == "B"
                    ? $"{(long)value} B"
                    : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {unit}";
            }

            value /= 1024;
        }

        return $"{value.ToString("0.0", CultureInfo.InvariantCulture)} GB";
    }
}
