using System.Text.Json;
using System.Text.Json.Serialization;

namespace Transcribe.Core;

/// <summary>Vulkan build dependencies provisioned in the toolchain area.</summary>
/// <param name="IncludeDir">Directory containing both <c>vulkan/vulkan.h</c> and <c>spirv/unified1/spirv.hpp</c> (the SDK's Include tree).</param>
/// <param name="Library">Import library of the built Vulkan loader (for linking).</param>
/// <param name="Glslc">Path to <c>glslc</c> (the shader compiler).</param>
/// <param name="LoaderDll">The <c>vulkan-1.dll</c> to ship next to a built binary.</param>
/// <param name="SpirvConfigDir">Directory containing <c>SPIRV-HeadersConfig.cmake</c>.</param>
public sealed record VulkanToolchain(
    string IncludeDir,
    string Library,
    string Glslc,
    string LoaderDll,
    string SpirvConfigDir);

/// <summary>A self-provisioned, portable toolchain ready to build whisper.cpp/llama.cpp from source.</summary>
/// <param name="Cmake">The <c>cmake</c> executable to invoke (system or downloaded).</param>
/// <param name="GccDir">The <c>w64devkit/bin</c> directory (gcc, g++, ar, ...).</param>
/// <param name="NinjaDir">The directory containing <c>ninja.exe</c>.</param>
/// <param name="RuntimeDlls">DLLs a built binary needs at runtime (MinGW runtime, vulkan-1.dll).</param>
/// <param name="Vulkan">Vulkan dependencies, <see langword="null"/> unless the backend is "vulkan".</param>
/// <param name="Environment">Environment for build processes (toolchain dirs prepended to PATH).</param>
public sealed record ToolchainResult(
    string Cmake,
    string GccDir,
    string NinjaDir,
    IReadOnlyList<string> RuntimeDlls,
    VulkanToolchain? Vulkan,
    IDictionary<string, string> Environment);

/// <summary>
/// Self-provisions a portable build toolchain into <c>&lt;build area&gt;/toolchain</c>:
/// a MinGW GCC compiler (<c>skeeto/w64devkit</c>), ninja, CMake (the system one when
/// present, otherwise a portable download from <c>Kitware/CMake</c>), and - for the
/// "vulkan" backend - a minimal Vulkan stack: <c>Vulkan-Headers</c> installed from
/// source, a <c>Vulkan-Loader</c> built from source, and the official Vulkan SDK
/// (which provides glslc - the only official distribution of the shaderc shader
/// compiler - plus the combined vulkan/spirv header tree and the SPIRV-Headers CMake
/// config). Except for the SDK, everything is downloaded from GitHub; nothing is
/// installed system-wide. Existing components are detected by marker files, so the
/// flow is idempotent and cached components are never re-downloaded.
/// </summary>
public sealed class BuildToolchain
{
    /// <summary>Timeout for extraction and configure/install steps.</summary>
    public const int ConfigureTimeoutMs = 10 * 60 * 1000;

    /// <summary>Timeout for compiling (the Vulkan loader, whisper.cpp, llama.cpp).</summary>
    public const int BuildTimeoutMs = 30 * 60 * 1000;

    private readonly Func<string, Task<string>> _fetchJson;
    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly SystemDetector.Runner _runner;
    private readonly Action<string> _milestone;

    /// <summary>Toolchain root (default: <c>&lt;build area&gt;/toolchain</c>).</summary>
    public string RootDir { get; }

    public BuildToolchain(
        string buildArea,
        Func<string, Task<string>> fetchJson,
        Provisioner.DownloadFile downloadFile,
        SystemDetector.Runner runner,
        Action<string> milestone)
    {
        RootDir = Path.Combine(buildArea, "toolchain");
        _fetchJson = fetchJson;
        _downloadFile = downloadFile;
        _runner = runner;
        _milestone = milestone;
    }

    // -- public API -----------------------------------------------------------------

    /// <summary>Makes sure everything needed to build <paramref name="backend"/> from source is available.</summary>
    public async Task<ToolchainResult> EnsureAsync(string backend)
    {
        Directory.CreateDirectory(RootDir);
        var gccDir = await EnsureW64DevKitAsync().ConfigureAwait(false);
        var ninjaDir = await EnsureNinjaAsync().ConfigureAwait(false);
        var cmake = await EnsureCmakeAsync().ConfigureAwait(false);
        var env = BuildEnvironment(gccDir, ninjaDir);

        VulkanToolchain? vulkan = null;
        if (backend == "vulkan")
        {
            vulkan = await EnsureVulkanAsync(cmake, env).ConfigureAwait(false);
        }

        var runtimeDlls = Directory.EnumerateFiles(gccDir, "*.dll")
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();
        if (vulkan is not null)
        {
            runtimeDlls.Add(vulkan.LoaderDll);
        }

        return new ToolchainResult(cmake, gccDir, ninjaDir, runtimeDlls, vulkan, env);
    }

    /// <summary>Environment for build processes: toolchain directories prepended to PATH.</summary>
    public static IDictionary<string, string> BuildEnvironment(string gccDir, string ninjaDir)
    {
        var existing = Environment.GetEnvironmentVariable("PATH") ?? "";
        var path = existing.Length == 0
            ? string.Join(Path.PathSeparator, [gccDir, ninjaDir])
            : string.Join(Path.PathSeparator, [gccDir, ninjaDir, existing]);
        return new Dictionary<string, string>
        {
            ["PATH"] = path,
        };
    }

    /// <summary>
    /// Downloads the source tarball of a GitHub <paramref name="repo"/> at
    /// <paramref name="tag"/> (codeload - no git required) and moves the extracted
    /// top-level directory to <paramref name="sourceDir"/>, replacing any existing one.
    /// </summary>
    public static async Task FetchSourceAsync(
        Provisioner.DownloadFile downloadFile,
        string scratchDir,
        string repo,
        string tag,
        string sourceDir,
        Action<string> milestone)
    {
        Provisioner.DeleteDirectoryTree(sourceDir);
        var repoName = repo[(repo.IndexOf('/') + 1)..];
        var archive = Path.Combine(scratchDir, $"{repoName}-{tag}.tar.gz");
        Provisioner.TryDelete(archive);
        milestone($"downloading {repo} source ({tag}) ...");
        try
        {
            await downloadFile(new Uri($"https://codeload.github.com/{repo}/tar.gz/refs/tags/{tag}"), archive, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download {repo} source ({tag}): {exc.Message}");
        }

        var extractDir = Path.Combine(scratchDir, "src-extract");
        Provisioner.DeleteDirectoryTree(extractDir);
        Directory.CreateDirectory(extractDir);
        Provisioner.ExtractArchive(archive, extractDir);
        var top = Directory.EnumerateDirectories(extractDir).SingleOrDefault();
        if (top is null)
        {
            throw new ProvisionException($"unexpected tarball layout for {repo}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(sourceDir)!);
        Directory.Move(top, sourceDir);
        Provisioner.TryDelete(archive);
        Provisioner.DeleteDirectoryTree(extractDir);
    }

    // -- components -------------------------------------------------------------------

    private async Task<string> EnsureW64DevKitAsync()
    {
        var dir = Path.Combine(RootDir, "w64devkit");
        var binDir = Path.Combine(dir, "bin");
        if (File.Exists(Path.Combine(binDir, "gcc.exe")))
        {
            return binDir;
        }

        var sevenZip = await Ensure7zAsync().ConfigureAwait(false);
        var release = await LatestReleaseAsync("skeeto/w64devkit").ConfigureAwait(false);
        var asset = release.AssetList.FirstOrDefault(a =>
            a.Name.StartsWith("w64devkit-x64-", StringComparison.Ordinal) &&
            a.Name.EndsWith(".7z.exe", StringComparison.Ordinal))
            ?? throw new ProvisionException($"no w64devkit x64 asset in release {release.TagName}");

        var archive = await DownloadAsync(asset).ConfigureAwait(false);
        _milestone("installing MinGW toolchain (w64devkit) ...");
        Provisioner.DeleteDirectoryTree(dir); // a partial extraction from a failed attempt
        // the release asset is a 7z self-extracting archive. Running it shows a GUI
        // dialog, so instead 7zr (a plain console tool) extracts the 7z payload
        // embedded in the SFX; it creates the "w64devkit/" directory in -o<dir>.
        var (rc, output) = _runner(
            [sevenZip, "x", "-y", $"-o{RootDir}", archive], null, ConfigureTimeoutMs);
        if (rc != 0 || !File.Exists(Path.Combine(binDir, "gcc.exe")))
        {
            throw new ProvisionException($"w64devkit extraction failed: {Tail(output)}");
        }

        Provisioner.TryDelete(archive);
        return binDir;
    }

    /// <summary>
    /// Downloads <c>7zr.exe</c> (the 7-Zip console tool) from the official
    /// <c>ip7z/7zip</c> releases; needed to unpack the w64devkit SFX without running it.
    /// </summary>
    private async Task<string> Ensure7zAsync()
    {
        var exe = Path.Combine(RootDir, "7z", "7zr.exe");
        if (File.Exists(exe))
        {
            return exe;
        }

        var release = await LatestReleaseAsync("ip7z/7zip").ConfigureAwait(false);
        var asset = release.AssetList.FirstOrDefault(a => a.Name == "7zr.exe")
            ?? throw new ProvisionException($"no 7zr.exe asset in release {release.TagName}");
        _milestone($"downloading 7zr.exe ({Provisioner.HumanSize(asset.Size)}) ...");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        try
        {
            await _downloadFile(new Uri(asset.BrowserDownloadUrl), exe, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download 7zr.exe: {exc.Message}");
        }

        return exe;
    }

    private async Task<string> EnsureNinjaAsync()
    {
        var dir = Path.Combine(RootDir, "ninja");
        if (Provisioner.FindBinary(dir, ["ninja"]) is not null)
        {
            return dir;
        }

        var release = await LatestReleaseAsync("ninja-build/ninja").ConfigureAwait(false);
        var asset = release.AssetList.FirstOrDefault(a => a.Name == "ninja-win.zip")
            ?? throw new ProvisionException($"no ninja-win.zip asset in release {release.TagName}");
        var archive = await DownloadAsync(asset).ConfigureAwait(false);
        Provisioner.ExtractArchive(archive, dir);
        if (Provisioner.FindBinary(dir, ["ninja"]) is null)
        {
            throw new ProvisionException("ninja.exe not found after extraction");
        }

        Provisioner.TryDelete(archive);
        return dir;
    }

    private async Task<string> EnsureCmakeAsync()
    {
        var system = Executables.FindOnPath("cmake");
        if (system is not null)
        {
            return system;
        }

        var dir = Path.Combine(RootDir, "cmake");
        var existing = Provisioner.FindBinary(dir, ["cmake"]);
        if (existing is not null)
        {
            return existing;
        }

        var release = await LatestReleaseAsync("Kitware/CMake").ConfigureAwait(false);
        var asset = release.AssetList.FirstOrDefault(a =>
            a.Name.StartsWith("cmake-", StringComparison.Ordinal) &&
            a.Name.EndsWith("-windows-x86_64.zip", StringComparison.Ordinal))
            ?? throw new ProvisionException($"no cmake x64 asset in release {release.TagName}");
        var archive = await DownloadAsync(asset).ConfigureAwait(false);
        Provisioner.ExtractArchive(archive, dir);
        var cmake = Provisioner.FindBinary(dir, ["cmake"])
            ?? throw new ProvisionException("cmake.exe not found after extraction");
        Provisioner.TryDelete(archive);
        return cmake;
    }

    private async Task<VulkanToolchain> EnsureVulkanAsync(string cmake, IDictionary<string, string> env)
    {
        // All Khronos repos share the version-locked "vulkan-sdk-*" tags; each component
        // resolves the tag itself, and only when it is not cached yet.
        var (_, headersPrefix) = await EnsureInstalledHeadersAsync(
            cmake, env, "Vulkan-Headers", "headers", "VulkanHeaders",
            ["-DVULKAN_HEADERS_ENABLE_TESTS=OFF", "-DVULKAN_HEADERS_ENABLE_MODULE=OFF"]).ConfigureAwait(false);
        var (loaderDll, loaderLibrary) = await EnsureLoaderAsync(cmake, env, headersPrefix).ConfigureAwait(false);
        var sdkDir = await EnsureSdkAsync().ConfigureAwait(false);

        // The SDK Include/ directory holds both the vulkan/ and the spirv/ headers, and
        // ggml picks up the SPIRV headers only through the Vulkan::Vulkan include dirs.
        return new VulkanToolchain(
            IncludeDir: Path.Combine(sdkDir, "Include"),
            Library: loaderLibrary,
            Glslc: Path.Combine(sdkDir, "Bin", "glslc.exe"),
            LoaderDll: loaderDll,
            SpirvConfigDir: Path.Combine(sdkDir, "Lib", "cmake", "SPIRV-Headers"));
    }

    /// <summary>
    /// Downloads a header-only Khronos repo (at the current vulkan-sdk tag) and installs it
    /// (configure + install; no compilation) so its CMake config package is usable.
    /// </summary>
    private async Task<(string Src, string Prefix)> EnsureInstalledHeadersAsync(
        string cmake,
        IDictionary<string, string> env,
        string repo,
        string subDir,
        string configDirName,
        string[] extraFlags)
    {
        var baseDir = Path.Combine(RootDir, "vulkan", subDir);
        var src = Path.Combine(baseDir, "src");
        var prefix = Path.Combine(baseDir, "prefix");
        var marker = Path.Combine(prefix, "share", "cmake", configDirName, $"{configDirName}Config.cmake");
        if (File.Exists(marker))
        {
            return (src, prefix);
        }

        var tag = await VulkanSdkTagAsync().ConfigureAwait(false);
        await FetchSourceAsync(
            _downloadFile, Path.Combine(RootDir, "downloads"), $"KhronosGroup/{repo}", tag, src, _milestone).ConfigureAwait(false);
        var build = Path.Combine(src, "build");
        var configure = new List<string>
        {
            cmake, "-S", src, "-B", build, "-G", "Ninja",
            "-DCMAKE_BUILD_TYPE=Release",
            $"-DCMAKE_INSTALL_PREFIX={prefix}",
        };
        configure.AddRange(extraFlags);
        RunOrThrow($"{repo} configure failed", _runner([..configure], env, ConfigureTimeoutMs));
        RunOrThrow($"{repo} install failed", _runner([cmake, "--install", build], env, ConfigureTimeoutMs));
        if (!File.Exists(marker))
        {
            throw new ProvisionException($"{configDirName}Config.cmake not found after installing {repo}");
        }

        return (src, prefix);
    }

    private async Task<(string Dll, string Library)> EnsureLoaderAsync(
        string cmake, IDictionary<string, string> env, string headersPrefix)
    {
        var src = Path.Combine(RootDir, "vulkan", "loader", "src");
        var build = Path.Combine(src, "build");
        var (cachedDll, cachedLib) = FindLoaderOutputs(build);
        if (cachedDll is not null && cachedLib is not null)
        {
            return (cachedDll, cachedLib);
        }

        var tag = await VulkanSdkTagAsync().ConfigureAwait(false);
        await FetchSourceAsync(
            _downloadFile, Path.Combine(RootDir, "downloads"), "KhronosGroup/Vulkan-Loader", tag, src, _milestone).ConfigureAwait(false);
        _milestone("building Vulkan loader ...");
        var configure = new List<string>
        {
            cmake, "-S", src, "-B", build, "-G", "Ninja",
            "-DCMAKE_BUILD_TYPE=Release",
            $"-DVulkanHeaders_DIR={Path.Combine(headersPrefix, "share", "cmake", "VulkanHeaders")}",
            "-DBUILD_TESTS=OFF",
        };
        RunOrThrow("Vulkan loader configure failed", _runner([..configure], env, ConfigureTimeoutMs));
        RunOrThrow("Vulkan loader build failed", _runner([cmake, "--build", build, "-j"], env, BuildTimeoutMs));

        var (dll, library) = FindLoaderOutputs(build);
        if (dll is null || library is null)
        {
            throw new ProvisionException("vulkan-1.dll/import library not found in the loader build output");
        }

        return (dll, library);
    }

    private static (string? Dll, string? Library) FindLoaderOutputs(string buildDir)
    {
        var dll = Provisioner.FindFile(buildDir, "vulkan-1.dll");
        var library = Provisioner.FindFile(buildDir, "vulkan-1.lib")
            ?? Provisioner.FindFile(buildDir, "libvulkan-1.dll.a");
        return (dll, library);
    }

    /// <summary>
    /// Downloads the official Vulkan SDK and installs it into the toolchain. The SDK
    /// provides <c>glslc</c> (part of Google's shaderc project, which publishes no
    /// binaries - the SDK is the only official distribution), the combined
    /// <c>Include/</c> tree (vulkan + spirv headers), and the SPIRV-Headers CMake
    /// config. The installer (Qt Installer Framework) is run unattended; with
    /// <c>copy_only=1</c> it copies the files only and does not touch the registry or
    /// the system PATH. Returns the SDK root directory.
    /// </summary>
    private async Task<string> EnsureSdkAsync()
    {
        var sdkDir = Path.Combine(RootDir, "vulkan", "sdk");
        var glslc = Path.Combine(sdkDir, "Bin", "glslc.exe");
        if (File.Exists(glslc) && File.Exists(Path.Combine(sdkDir, "Include", "spirv", "unified1", "spirv.hpp")))
        {
            return sdkDir;
        }

        var version = await VulkanSdkVersionAsync().ConfigureAwait(false);
        var installer = Path.Combine(RootDir, "downloads", $"vulkansdk-windows-X64-{version}.exe");
        var url = $"https://sdk.lunarg.com/sdk/download/{version}/windows/vulkansdk-windows-X64-{version}.exe";
        _milestone($"downloading Vulkan SDK {version} installer ...");
        try
        {
            await _downloadFile(new Uri(url), installer, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download the Vulkan SDK installer: {exc.Message}");
        }

        Provisioner.DeleteDirectoryTree(sdkDir); // a partial install from a failed attempt
        _milestone("installing Vulkan SDK (for glslc) ...");
        RunOrThrow("Vulkan SDK install failed", _runner(
            [installer,
                "--root", sdkDir,
                "--accept-licenses",
                "--default-answer",
                "--confirm-command",
                "install",
                "copy_only=1"],
            null, ConfigureTimeoutMs));
        if (!File.Exists(glslc) || !File.Exists(Path.Combine(sdkDir, "Include", "spirv", "unified1", "spirv.hpp")))
        {
            throw new ProvisionException("glslc.exe or the SDK headers are missing after the Vulkan SDK install");
        }

        Provisioner.TryDelete(installer);
        return sdkDir;
    }

    // -- plumbing -----------------------------------------------------------------------

    private async Task<string> DownloadAsync(AssetInfo asset)
    {
        var archive = Path.Combine(RootDir, "downloads", asset.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        _milestone($"downloading {asset.Name} ({Provisioner.HumanSize(asset.Size)}) ...");
        try
        {
            await _downloadFile(new Uri(asset.BrowserDownloadUrl), archive, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download {asset.Name}: {exc.Message}");
        }

        return archive;
    }

    private async Task<ReleaseInfo> LatestReleaseAsync(string repo)
    {
        string json;
        try
        {
            json = await _fetchJson($"https://api.github.com/repos/{repo}/releases/latest").ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not fetch {repo} releases: {exc.Message}");
        }

        ReleaseInfo? release;
        try
        {
            release = JsonSerializer.Deserialize<ReleaseInfo>(json, Provisioner.ReleaseJsonOptions);
        }
        catch (Exception)
        {
            throw new ProvisionException($"unexpected releases payload for {repo}");
        }

        if (release is null || string.IsNullOrEmpty(release.TagName))
        {
            throw new ProvisionException($"no usable release found for {repo}");
        }

        return release;
    }

    private async Task<string> VulkanSdkTagAsync()
    {
        string json;
        try
        {
            json = await _fetchJson("https://api.github.com/repos/KhronosGroup/Vulkan-Headers/tags?per_page=20").ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not fetch Vulkan tags: {exc.Message}");
        }

        List<TagInfo>? tags;
        try
        {
            tags = JsonSerializer.Deserialize<List<TagInfo>>(json, Provisioner.ReleaseJsonOptions);
        }
        catch (Exception)
        {
            throw new ProvisionException("unexpected Vulkan tags payload");
        }

        var tag = (tags ?? [])
            .FirstOrDefault(t => (t.Name ?? "").StartsWith("vulkan-sdk-", StringComparison.Ordinal))?.Name;
        return tag ?? throw new ProvisionException("no vulkan-sdk-* tag found in the Khronos repos");
    }

    /// <summary>The vulkan-sdk version (e.g. <c>1.4.363.0</c>) from the shared <c>vulkan-sdk-*</c> tag.</summary>
    private async Task<string> VulkanSdkVersionAsync()
    {
        var tag = await VulkanSdkTagAsync().ConfigureAwait(false);
        return tag["vulkan-sdk-".Length..];
    }

    private static void RunOrThrow(string context, (int ReturnCode, string Stdout) result)
    {
        if (result.ReturnCode != 0)
        {
            var detail = result.Stdout.Trim();
            detail = detail.Length > 300 ? detail[^300..] : detail;
            throw new ProvisionException($"{context}: {detail}");
        }
    }

    private static string Tail(string output)
    {
        var detail = output.Trim();
        return detail.Length > 300 ? detail[^300..] : detail;
    }

    private sealed record TagInfo([property: JsonPropertyName("name")] string? Name);
}
