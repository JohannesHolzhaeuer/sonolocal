using System.IO.Compression;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class BuildToolchainTests
{
    // -- fixtures -------------------------------------------------------------------

    private const string W64ReleaseJson = """
        {"tag_name": "2.11.0", "draft": false, "assets": [
          {"name": "w64devkit-x64-2.11.0.7z.exe", "browser_download_url": "https://example.org/w64devkit-x64-2.11.0.7z.exe", "size": 65000000}
        ]}
        """;

    private const string SevenZipReleaseJson = """
        {"tag_name": "26.06", "draft": false, "assets": [
          {"name": "7zr.exe", "browser_download_url": "https://example.org/7zr.exe", "size": 570000},
          {"name": "7z2606-x64.exe", "browser_download_url": "https://example.org/7z2606-x64.exe", "size": 1580000}
        ]}
        """;

    private const string NinjaReleaseJson = """
        {"tag_name": "v1.13.2", "draft": false, "assets": [
          {"name": "ninja-win.zip", "browser_download_url": "https://example.org/ninja-win.zip", "size": 300000}
        ]}
        """;

    private const string CmakeReleaseJson = """
        {"tag_name": "4.5.1", "draft": false, "assets": [
          {"name": "cmake-4.5.1-windows-x86_64.zip", "browser_download_url": "https://example.org/cmake.zip", "size": 54000000}
        ]}
        """;

    private const string VulkanTagsJson = """
        [{"name": "v1.3.290"}, {"name": null}, {"name": "vulkan-sdk-1.4.363.0"}]
        """;

    // covers every branch of the stable-tag filter: rolling tag, null tag, empty
    // version part, non-numeric version part, draft release
    private const string GlslangReleasesJson = """
        [
          {"tag_name": "main-tot", "draft": false, "assets": []},
          {"tag_name": null, "draft": false, "assets": []},
          {"tag_name": "16..0", "draft": false, "assets": []},
          {"tag_name": "16.6.x", "draft": false, "assets": []},
          {"tag_name": "16.6.0", "draft": false, "assets": [
            {"name": "glslang-16.6.0-windows-x86_64-release.zip", "browser_download_url": "https://example.org/glslang.zip", "size": 13000000}
          ]},
          {"tag_name": "16.5.0", "draft": true, "assets": []}
        ]
        """;

    private static (string UrlPart, string Json)[] DefaultFetchRoutes() => [
        ("ip7z/7zip", SevenZipReleaseJson),
        ("skeeto/w64devkit", W64ReleaseJson),
        ("ninja-build/ninja", NinjaReleaseJson),
        ("Kitware/CMake", CmakeReleaseJson),
        ("Vulkan-Headers/tags", VulkanTagsJson),
        ("KhronosGroup/glslang", GlslangReleasesJson),
    ];

    private static Func<string, Task<string>> FakeFetch(IEnumerable<(string UrlPart, string Json)> routes) => url =>
    {
        foreach (var (urlPart, json) in routes)
        {
            if (url.Contains(urlPart, StringComparison.Ordinal))
            {
                return Task.FromResult(json);
            }
        }

        throw new HttpRequestException($"unexpected fetch {url}");
    };

    private static Func<string, Task<string>> DefaultFetch() => FakeFetch(DefaultFetchRoutes());

    /// <summary>Default fetch routes with <paramref name="urlPart"/> served by <paramref name="json"/>.</summary>
    private static Func<string, Task<string>> FetchWith(string urlPart, string json)
    {
        var routes = new List<(string, string)> { (urlPart, json) };
        routes.AddRange(DefaultFetchRoutes());
        return FakeFetch(routes);
    }

    private static (string UrlPart, Action<string> Write)[] DefaultDownloadRoutes() => [
        ("example.org/7zr.exe", dest => File.WriteAllBytes(dest, [0x00])),
        ("w64devkit-x64", dest => File.WriteAllBytes(dest, [0x4D, 0x5A])),
        ("ninja-win.zip", dest => WriteZip(dest, ("ninja.exe", "ninja"))),
        ("example.org/cmake.zip", dest => WriteZip(dest, ("cmake-4.5.1-windows-x86_64/bin/cmake.exe", "cmake"))),
        ("KhronosGroup/Vulkan-Headers", dest =>
            Tarball.Create(dest, "Vulkan-Headers-vulkan-sdk-1.4.363.0", ("CMakeLists.txt", "cmake"))),
        ("KhronosGroup/SPIRV-Headers", dest =>
            Tarball.Create(dest, "SPIRV-Headers-vulkan-sdk-1.4.363.0", ("CMakeLists.txt", "cmake"))),
        ("KhronosGroup/Vulkan-Loader", dest =>
            Tarball.Create(dest, "Vulkan-Loader-vulkan-sdk-1.4.363.0", ("CMakeLists.txt", "cmake"))),
        ("example.org/glslang.zip", dest => WriteZip(dest, ("glslang-16.6.0/glslc.exe", "glslc"))),
    ];

    private static Func<Uri, string, Action<long>?, Task<string>> FakeDownload(
        IEnumerable<(string UrlPart, Action<string> Write)> routes) =>
        (uri, dest, _) =>
        {
            var text = uri.ToString();
            foreach (var (urlPart, write) in routes)
            {
                if (text.Contains(urlPart, StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    write(dest);
                    return Task.FromResult("deadbeef");
                }
            }

            throw new HttpRequestException($"unexpected download {uri}");
        };

    private static Func<Uri, string, Action<long>?, Task<string>> DefaultDownload() =>
        FakeDownload(DefaultDownloadRoutes());

    /// <summary>Default download routes with <paramref name="urlPart"/> written by <paramref name="write"/>.</summary>
    private static Func<Uri, string, Action<long>?, Task<string>> DownloadWith(string urlPart, Action<string> write)
    {
        var routes = new List<(string, Action<string>)> { (urlPart, write) };
        routes.AddRange(DefaultDownloadRoutes());
        return FakeDownload(routes);
    }

    private static void WriteZip(string dest, params (string Entry, string Content)[] entries)
    {
        using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
        foreach (var (entry, content) in entries)
        {
            var entryStream = zip.CreateEntry(entry).Open();
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            entryStream.Write(bytes, 0, bytes.Length);
        }
    }

    /// <summary>Sets the process PATH for the scope's lifetime (restored on dispose).</summary>
    private sealed class PathScope : IDisposable
    {
        private readonly string? _original;

        /// <param name="prepend">Directory to prepend; null clears PATH entirely.</param>
        public PathScope(string? prepend)
        {
            _original = Environment.GetEnvironmentVariable("PATH");
            Environment.SetEnvironmentVariable("PATH",
                prepend is null ? "" : prepend + Path.PathSeparator + (_original ?? ""));
        }

        public void Dispose() => Environment.SetEnvironmentVariable("PATH", _original);
    }

    /// <summary>
    /// Emulates the 7zr extraction of the w64devkit SFX and the cmake
    /// configure/--build/--install invocations. 7zr and cmake are recognized by
    /// their second argument (they may be any path).
    /// </summary>
    private sealed class FakeBuild
    {
        private readonly Dictionary<string, (string Prefix, string Config)> _installs = new();

        public List<string[]> Commands { get; } = [];

        /// <summary>Timeouts passed to the runner, parallel to <see cref="Commands"/>.</summary>
        public List<int> Timeouts { get; } = [];

        /// <summary>Exit code / output for the 7zr extraction invocation.</summary>
        public int SfxExit { get; set; }
        public string SfxOutput { get; set; } = "";
        public bool SfxCreatesMarker { get; set; } = true;

        /// <summary>When true, <c>cmake --install</c> creates no files (the marker goes missing).</summary>
        public bool SkipInstall { get; set; }

        /// <summary>Exit code / output for the <c>cmake -S ...</c> configure invocations.</summary>
        public int ConfigureExit { get; set; }
        public string ConfigureOutput { get; set; } = "";

        /// <summary>Exit code / output for the <c>cmake --build</c> invocations.</summary>
        public int BuildExit { get; set; }
        public string BuildOutput { get; set; } = "";

        /// <summary>Whether the Vulkan loader build produces the expected outputs.</summary>
        public bool ProduceLoaderOutputs { get; set; } = true;

        /// <summary>When true, the loader build produces libvulkan-1.dll.a instead of vulkan-1.lib.</summary>
        public bool DllImportLib { get; set; }

        /// <summary>When true, the loader build produces vulkan-1.dll only (no import library).</summary>
        public bool ProduceDllOnly { get; set; }

        /// <summary>When true, the loader build puts its outputs one level down (FindFile subdir scan).</summary>
        public bool NestOutputs { get; set; }

        public (int, string) Run(string[] command, IDictionary<string, string>? environment, int timeoutMs)
        {
            Commands.Add(command);
            Timeouts.Add(timeoutMs);

            // "7zr.exe x -y -o<dir> <sfx>" - extracts a w64devkit/ tree into <dir>
            if (command.Length > 1 && command[1] == "x" && command[0].EndsWith("7zr.exe", StringComparison.Ordinal))
            {
                if (SfxExit == 0 && SfxCreatesMarker)
                {
                    var extracted = Path.Combine(command[3]["-o".Length..], "w64devkit");
                    Directory.CreateDirectory(Path.Combine(extracted, "bin"));
                    File.WriteAllText(Path.Combine(extracted, "bin", "gcc.exe"), "gcc");
                    File.WriteAllText(Path.Combine(extracted, "bin", "libgcc_s_seh-1.dll"), "dll");
                    File.WriteAllText(Path.Combine(extracted, "bin", "libstdc++-6.dll"), "dll");
                }

                return (SfxExit, SfxOutput);
            }

            if (command[1] == "-S")
            {
                if (ConfigureExit == 0)
                {
                    Directory.CreateDirectory(command[4]); // -B <build>
                    var src = command[2];
                    if (command.Any(a => a.StartsWith("-DCMAKE_INSTALL_PREFIX=", StringComparison.Ordinal)))
                    {
                        var prefix = command.First(a => a.StartsWith("-DCMAKE_INSTALL_PREFIX=", StringComparison.Ordinal))
                            ["-DCMAKE_INSTALL_PREFIX=".Length..];
                        // the header-only Khronos repos install their CMake config package;
                        // the source dir is <root>/vulkan/<headers|spirv>/src
                        var config = Path.GetFileName(Path.GetDirectoryName(src)!) == "headers"
                            ? "VulkanHeaders"
                            : "SPIRV-Headers";
                        _installs[command[4]] = (prefix, config);
                    }
                }

                return (ConfigureExit, ConfigureOutput);
            }

            if (command[1] == "--install")
            {
                var build = command[2];
                if (!SkipInstall && _installs.TryGetValue(build, out var install))
                {
                    var (prefix, config) = install;
                    var dir = Path.Combine(prefix, "share", "cmake", config);
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, $"{config}Config.cmake"), "config");
                }

                return (0, "");
            }

            if (command[1] == "--build")
            {
                if (BuildExit == 0 && ProduceLoaderOutputs)
                {
                    var outDir = NestOutputs ? Path.Combine(command[2], "lib") : command[2];
                    Directory.CreateDirectory(outDir);
                    File.WriteAllText(Path.Combine(outDir, "vulkan-1.dll"), "dll");
                    if (!ProduceDllOnly)
                    {
                        File.WriteAllText(Path.Combine(outDir, DllImportLib ? "libvulkan-1.dll.a" : "vulkan-1.lib"), "lib");
                    }
                }

                return (BuildExit, BuildOutput);
            }

            return (0, "");
        }
    }

    private static T NotNull<T>(T? value)
        where T : class
    {
        Assert.NotNull(value);
        return value!;
    }

    private sealed class ToolchainSetup
    {
        public required BuildToolchain Toolchain { get; init; }
        public required FakeBuild Build { get; init; }
        public required List<string> Milestones { get; init; }
    }

    private static ToolchainSetup CreateToolchain(
        TempDir area,
        Func<string, Task<string>>? fetch = null,
        Func<Uri, string, Action<long>?, Task<string>>? download = null)
    {
        var build = new FakeBuild();
        var milestones = new List<string>();
        return new ToolchainSetup
        {
            Toolchain = new BuildToolchain(area.Path, fetch ?? DefaultFetch(), download ?? DefaultDownload(), build.Run, milestones.Add),
            Build = build,
            Milestones = milestones,
        };
    }

    /// <summary>Prepends a directory containing a fake cmake.exe to PATH (deterministic "system" cmake).</summary>
    private static (string Cmake, IDisposable Scope) FakeSystemCmake(TempDir dir)
    {
        var bin = Path.Combine(dir.Path, "cmake-bin");
        Directory.CreateDirectory(bin);
        var cmake = Path.Combine(bin, "cmake.exe");
        File.WriteAllBytes(cmake, [0x00]);
        return (cmake, new PathScope(bin));
    }

    private static void CacheW64DevKit(TempDir area)
    {
        var gccDir = Path.Combine(area.Path, "toolchain", "w64devkit", "bin");
        Directory.CreateDirectory(gccDir);
        File.WriteAllText(Path.Combine(gccDir, "gcc.exe"), "gcc");
    }

    private static void CacheNinja(TempDir area)
    {
        var dir = Path.Combine(area.Path, "toolchain", "ninja");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "ninja.exe"), "ninja");
    }

    // -- cpu happy path ---------------------------------------------------------------

    [Fact]
    public async Task EnsureAsync_CpuHappyPath()
    {
        using var dir = new TempDir();
        var (cmake, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(dir);
            var result = await setup.Toolchain.EnsureAsync("cpu");
            var root = Path.Combine(dir.Path, "toolchain");

            Assert.Equal(cmake, result.Cmake);
            Assert.Equal(Path.Combine(root, "w64devkit", "bin"), result.GccDir);
            Assert.Equal(Path.Combine(root, "ninja"), result.NinjaDir);
            Assert.True(File.Exists(Path.Combine(result.GccDir, "gcc.exe")));
            Assert.True(File.Exists(Path.Combine(result.NinjaDir, "ninja.exe")));
            // the MinGW runtime DLLs from the toolchain, sorted
            Assert.Equal(
                new[]
                {
                    Path.Combine(result.GccDir, "libgcc_s_seh-1.dll"),
                    Path.Combine(result.GccDir, "libstdc++-6.dll"),
                },
                result.RuntimeDlls);
            Assert.Null(result.Vulkan);
            // toolchain dirs prepended to PATH
            Assert.StartsWith(
                result.GccDir + Path.PathSeparator + result.NinjaDir + Path.PathSeparator,
                result.Environment["PATH"]);
            // 7zr is provisioned (kept as the extraction marker) and used to unpack the SFX
            var sevenZip = Path.Combine(root, "7z", "7zr.exe");
            Assert.True(File.Exists(sevenZip));
            var extraction = setup.Build.Commands.Single(c => c.Length > 1 && c[1] == "x");
            Assert.Equal(sevenZip, extraction[0]);
            Assert.Equal($"-o{root}", extraction[3]);
            // the extraction runs with a generous timeout (the default 30 s would kill it)
            Assert.True(setup.Build.Timeouts[setup.Build.Commands.IndexOf(extraction)] > 30_000);
            // downloaded archives are cleaned up
            Assert.False(File.Exists(Path.Combine(root, "downloads", "w64devkit-x64-2.11.0.7z.exe")));
            Assert.False(File.Exists(Path.Combine(root, "downloads", "ninja-win.zip")));
            var log = string.Join("\n", setup.Milestones);
            Assert.Contains("downloading 7zr.exe", log);
            Assert.Contains("downloading w64devkit-x64-2.11.0.7z.exe", log);
            Assert.Contains("installing MinGW toolchain (w64devkit) ...", log);
            Assert.Contains("downloading ninja-win.zip", log);
        }
    }

    [Fact]
    public async Task EnsureAsync_IsIdempotentWhenAllComponentsCached()
    {
        using var dir = new TempDir();
        CacheW64DevKit(dir);
        CacheNinja(dir);
        var (cmake, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(
                dir,
                fetch: _ => throw new HttpRequestException("must not fetch"),
                download: (_, _, _) => throw new HttpRequestException("must not download"));
            var result = await setup.Toolchain.EnsureAsync("cpu");

            Assert.Equal(cmake, result.Cmake);
            Assert.Empty(setup.Build.Commands);
        }
    }

    [Fact]
    public async Task EnsureAsync_RespectsPreviouslyDownloadedCmake()
    {
        using var dir = new TempDir();
        CacheW64DevKit(dir);
        CacheNinja(dir);
        var cmake = Path.Combine(dir.Path, "toolchain", "cmake", "cmake-4.5.1-windows-x86_64", "bin", "cmake.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(cmake)!);
        File.WriteAllBytes(cmake, [0x00]);
        using var scope = new PathScope(null); // no cmake on PATH
        var setup = CreateToolchain(
            dir,
            fetch: _ => throw new HttpRequestException("must not fetch"),
            download: (_, _, _) => throw new HttpRequestException("must not download"));
        var result = await setup.Toolchain.EnsureAsync("cpu");

        Assert.Equal(cmake, result.Cmake);
        Assert.Empty(setup.Build.Commands);
    }

    [Fact]
    public async Task EnsureAsync_UsesCached7zr()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            // a previously downloaded 7zr is reused without a release lookup
            var sevenZip = Path.Combine(dir.Path, "toolchain", "7z", "7zr.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(sevenZip)!);
            File.WriteAllBytes(sevenZip, [0x00]);
            var fetch = (Func<string, Task<string>>)(url => url.Contains("ip7z/7zip")
                ? throw new HttpRequestException("must not fetch")
                : DefaultFetch()(url));
            var setup = CreateToolchain(dir, fetch: fetch);
            var result = await setup.Toolchain.EnsureAsync("cpu");
            Assert.True(File.Exists(Path.Combine(result.GccDir, "gcc.exe")));
        }
    }

    [Fact]
    public async Task EnsureAsync_DownloadsCmakeWhenNoneOnPath()
    {
        using var dir = new TempDir();
        CacheW64DevKit(dir);
        CacheNinja(dir);
        using var scope = new PathScope(null); // no cmake on PATH
        var setup = CreateToolchain(dir);
        var result = await setup.Toolchain.EnsureAsync("cpu");

        Assert.EndsWith(Path.Combine("cmake-4.5.1-windows-x86_64", "bin", "cmake.exe"), result.Cmake);
        Assert.True(File.Exists(result.Cmake));
        Assert.False(File.Exists(Path.Combine(dir.Path, "toolchain", "downloads", "cmake-4.5.1-windows-x86_64.zip")));
    }

    // -- component errors -------------------------------------------------------------

    [Fact]
    public async Task EnsureAsync_W64DevKitAssetMissingThrows()
    {
        using var dir = new TempDir();
        const string json = """
            {"tag_name": "2.11.0", "draft": false, "assets": [
              {"name": "w64devkit-x86-2.11.0.7z.exe", "browser_download_url": "https://example.org/x", "size": 1}
            ]}
            """;
        var setup = CreateToolchain(dir, fetch: FetchWith("skeeto/w64devkit", json));
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal("no w64devkit x64 asset in release 2.11.0", exc.Message);
    }

    [Theory]
    [InlineData(1, 600, 300, true)]
    [InlineData(0, 5, 5, false)]
    public async Task EnsureAsync_W64DevKitExtractionFailureThrows(int exit, int outputLength, int tailLength, bool marker)
    {
        using var dir = new TempDir();
        var setup = CreateToolchain(dir);
        setup.Build.SfxExit = exit;
        setup.Build.SfxOutput = new string('e', outputLength);
        setup.Build.SfxCreatesMarker = marker;
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal($"w64devkit extraction failed: {new string('e', tailLength)}", exc.Message);
    }

    [Fact]
    public async Task EnsureAsync_NinjaAssetMissingThrows()
    {
        using var dir = new TempDir();
        CacheW64DevKit(dir);
        const string json = """
            {"tag_name": "v1.13.2", "draft": false, "assets": [
              {"name": "ninja-linux.zip", "browser_download_url": "https://example.org/x", "size": 1}
            ]}
            """;
        var setup = CreateToolchain(dir, fetch: FetchWith("ninja-build/ninja", json));
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal("no ninja-win.zip asset in release v1.13.2", exc.Message);
    }

    [Fact]
    public async Task EnsureAsync_NinjaMissingAfterExtractionThrows()
    {
        using var dir = new TempDir();
        CacheW64DevKit(dir);
        var setup = CreateToolchain(dir, download: DownloadWith("ninja-win.zip", _ => WriteZip(_)));
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal("ninja.exe not found after extraction", exc.Message);
    }

    [Fact]
    public async Task EnsureAsync_CmakeAssetMissingThrows()
    {
        using var dir = new TempDir();
        CacheW64DevKit(dir);
        CacheNinja(dir);
        using var scope = new PathScope(null);
        const string json = """
            {"tag_name": "4.5.1", "draft": false, "assets": [
              {"name": "CMakeGraph-4.5.1.zip", "browser_download_url": "https://example.org/x", "size": 1},
              {"name": "cmake-4.5.1-linux-x86_64.tar.gz", "browser_download_url": "https://example.org/x", "size": 1}
            ]}
            """;
        var setup = CreateToolchain(dir, fetch: FetchWith("Kitware/CMake", json));
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal("no cmake x64 asset in release 4.5.1", exc.Message);
    }

    [Fact]
    public async Task EnsureAsync_CmakeMissingAfterExtractionThrows()
    {
        using var dir = new TempDir();
        CacheW64DevKit(dir);
        CacheNinja(dir);
        using var scope = new PathScope(null);
        var setup = CreateToolchain(dir, download: DownloadWith("example.org/cmake.zip", _ => WriteZip(_)));
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal("cmake.exe not found after extraction", exc.Message);
    }

    // -- release lookup errors ---------------------------------------------------------

    [Theory]
    [InlineData("{nope", "unexpected releases payload for skeeto/w64devkit")]
    [InlineData("null", "no usable release found for skeeto/w64devkit")]
    [InlineData("{\"tag_name\": \"\"}", "no usable release found for skeeto/w64devkit")]
    public async Task EnsureAsync_W64DevKitReleasePayloadErrorsThrow(string json, string message)
    {
        using var dir = new TempDir();
        var setup = CreateToolchain(dir, fetch: FetchWith("skeeto/w64devkit", json));
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal(message, exc.Message);
    }

    [Fact]
    public async Task EnsureAsync_W64DevKitReleaseFetchFailureThrows()
    {
        using var dir = new TempDir();
        // the 7zr release lookup (which comes first) must succeed, only w64devkit fails
        var fetch = (Func<string, Task<string>>)(url => url.Contains("skeeto/w64devkit")
            ? throw new HttpRequestException("offline")
            : DefaultFetch()(url));
        var setup = CreateToolchain(dir, fetch: fetch);
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal("could not fetch skeeto/w64devkit releases: offline", exc.Message);
    }

    [Fact]
    public async Task EnsureAsync_7zrDownloadFailureThrows()
    {
        using var dir = new TempDir();
        var setup = CreateToolchain(dir, download: DownloadWith("example.org/7zr.exe", _ => throw new HttpRequestException("offline")));
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal("could not download 7zr.exe: offline", exc.Message);
    }

    [Fact]
    public async Task EnsureAsync_7zrAssetMissingThrows()
    {
        using var dir = new TempDir();
        const string json = """
            {"tag_name": "26.06", "draft": false, "assets": [
              {"name": "7z2606-x64.exe", "browser_download_url": "https://example.org/x", "size": 1}
            ]}
            """;
        var setup = CreateToolchain(dir, fetch: FetchWith("ip7z/7zip", json));
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal("no 7zr.exe asset in release 26.06", exc.Message);
    }

    [Fact]
    public async Task EnsureAsync_DownloadFailureThrows()
    {
        using var dir = new TempDir();
        // the w64devkit SFX download fails (the 7zr download before it succeeds)
        var setup = CreateToolchain(dir, download: DownloadWith("w64devkit-x64", _ => throw new HttpRequestException("offline")));
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("cpu"));
        Assert.Equal("could not download w64devkit-x64-2.11.0.7z.exe: offline", exc.Message);
    }

    // -- vulkan -----------------------------------------------------------------------

    [Fact]
    public async Task EnsureAsync_VulkanHappyPath()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(dir);
            var result = await setup.Toolchain.EnsureAsync("vulkan");
            var root = Path.Combine(dir.Path, "toolchain");
            var vk = NotNull(result.Vulkan);

            Assert.Equal(Path.Combine(root, "vulkan", "headers", "prefix", "include"), vk.IncludeDir);
            Assert.Equal(Path.Combine(root, "vulkan", "spirv", "prefix", "share", "cmake", "SPIRV-Headers"), vk.SpirvConfigDir);
            Assert.True(File.Exists(Path.Combine(root, "vulkan", "headers", "prefix", "share", "cmake", "VulkanHeaders", "VulkanHeadersConfig.cmake")));
            Assert.True(File.Exists(vk.Glslc));
            Assert.Equal(Path.Combine(root, "vulkan", "loader", "src", "build", "vulkan-1.dll"), vk.LoaderDll);
            Assert.Equal(Path.Combine(root, "vulkan", "loader", "src", "build", "vulkan-1.lib"), vk.Library);
            Assert.True(File.Exists(vk.LoaderDll));
            // the MinGW runtime DLLs plus the loader DLL that a built binary needs
            Assert.Equal(
                new[]
                {
                    Path.Combine(result.GccDir, "libgcc_s_seh-1.dll"),
                    Path.Combine(result.GccDir, "libstdc++-6.dll"),
                    vk.LoaderDll,
                },
                result.RuntimeDlls);

            // three configures (both header repos + the loader), two installs, one build
            var configures = setup.Build.Commands.Where(c => c.Length > 1 && c[1] == "-S").ToList();
            Assert.Equal(3, configures.Count);
            Assert.Contains("-DVULKAN_HEADERS_ENABLE_TESTS=OFF", configures[0]);
            Assert.Contains("-DVULKAN_HEADERS_ENABLE_MODULE=OFF", configures[0]);
            Assert.Contains("-DSPIRV_HEADERS_ENABLE_TESTS=OFF", configures[1]);
            Assert.Contains(
                "-DVulkanHeaders_DIR=" + Path.Combine(root, "vulkan", "headers", "prefix", "share", "cmake", "VulkanHeaders"),
                configures[2]);
            Assert.Contains("-DBUILD_TESTS=OFF", configures[2]);
            Assert.Equal(2, setup.Build.Commands.Count(c => c.Length > 1 && c[1] == "--install"));
            var buildIndex = setup.Build.Commands.FindIndex(c => c.Length > 1 && c[1] == "--build");
            // compiling gets the long timeout, not the 30 s detection default
            Assert.Equal(BuildToolchain.BuildTimeoutMs, setup.Build.Timeouts[buildIndex]);

            var log = string.Join("\n", setup.Milestones);
            Assert.Contains("downloading KhronosGroup/Vulkan-Headers source (vulkan-sdk-1.4.363.0)", log);
            Assert.Contains("building Vulkan loader ...", log);
            Assert.Contains("downloading glslang-16.6.0-windows-x86_64-release.zip", log);
        }
    }

    [Fact]
    public async Task EnsureAsync_VulkanIdempotentWhenCached()
    {
        using var dir = new TempDir();
        CacheW64DevKit(dir);
        CacheNinja(dir);
        var root = Path.Combine(dir.Path, "toolchain");
        var headersMarker = Path.Combine(root, "vulkan", "headers", "prefix", "share", "cmake", "VulkanHeaders", "VulkanHeadersConfig.cmake");
        Directory.CreateDirectory(Path.GetDirectoryName(headersMarker)!);
        File.WriteAllText(headersMarker, "config");
        var spirvMarker = Path.Combine(root, "vulkan", "spirv", "prefix", "share", "cmake", "SPIRV-Headers", "SPIRV-HeadersConfig.cmake");
        Directory.CreateDirectory(Path.GetDirectoryName(spirvMarker)!);
        File.WriteAllText(spirvMarker, "config");
        var loaderBuild = Path.Combine(root, "vulkan", "loader", "src", "build");
        Directory.CreateDirectory(loaderBuild);
        File.WriteAllText(Path.Combine(loaderBuild, "vulkan-1.dll"), "dll");
        File.WriteAllText(Path.Combine(loaderBuild, "vulkan-1.lib"), "lib");
        var glslc = Path.Combine(root, "vulkan", "glslc", "glslc.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(glslc)!);
        File.WriteAllBytes(glslc, [0x00]);

        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(
                dir,
                fetch: _ => throw new HttpRequestException("must not fetch"),
                download: (_, _, _) => throw new HttpRequestException("must not download"));
            var result = await setup.Toolchain.EnsureAsync("vulkan");
            var vk = NotNull(result.Vulkan);

            Assert.Equal(glslc, vk.Glslc);
            Assert.Equal(Path.Combine(loaderBuild, "vulkan-1.dll"), vk.LoaderDll);
            Assert.Equal(Path.Combine(loaderBuild, "vulkan-1.lib"), vk.Library);
            Assert.Contains(vk.LoaderDll, result.RuntimeDlls);
            Assert.Empty(setup.Build.Commands);
        }
    }

    [Fact]
    public async Task EnsureAsync_VulkanHeadersInstallWithoutMarkerThrows()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(dir);
            setup.Build.SkipInstall = true;
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal(
                "VulkanHeadersConfig.cmake not found after installing Vulkan-Headers", exc.Message);
        }
    }

    [Theory]
    [InlineData(600, 300)]
    [InlineData(10, 10)]
    public async Task EnsureAsync_VulkanConfigureFailureTruncatesTail(int outputLength, int tailLength)
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(dir);
            setup.Build.ConfigureExit = 1;
            setup.Build.ConfigureOutput = new string('c', outputLength);
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal($"Vulkan-Headers configure failed: {new string('c', tailLength)}", exc.Message);
        }
    }

    [Fact]
    public async Task EnsureAsync_VulkanLoaderBuildFailureThrows()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(dir);
            setup.Build.BuildExit = 1;
            setup.Build.BuildOutput = "boom";
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal("Vulkan loader build failed: boom", exc.Message);
        }
    }

    [Fact]
    public async Task EnsureAsync_VulkanLoaderOutputsMissingThrows()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            // an empty subdirectory makes FindFile scan below the build root before giving up
            Directory.CreateDirectory(Path.Combine(dir.Path, "toolchain", "vulkan", "loader", "src", "build", "empty"));
            var setup = CreateToolchain(dir);
            setup.Build.ProduceLoaderOutputs = false;
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal("vulkan-1.dll/import library not found in the loader build output", exc.Message);
        }
    }

    [Fact]
    public async Task EnsureAsync_VulkanLoaderDllWithoutImportLibThrows()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            // a partially cached loader (dll without import library) must be rebuilt,
            // and the missing import library is still an error afterwards
            var buildDir = Path.Combine(dir.Path, "toolchain", "vulkan", "loader", "src", "build");
            Directory.CreateDirectory(buildDir);
            File.WriteAllText(Path.Combine(buildDir, "vulkan-1.dll"), "dll");
            var setup = CreateToolchain(dir);
            setup.Build.ProduceDllOnly = true;
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal("vulkan-1.dll/import library not found in the loader build output", exc.Message);
        }
    }

    [Fact]
    public async Task EnsureAsync_VulkanLoaderUsesDlImportLibWhenNoLib()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(dir);
            setup.Build.DllImportLib = true;
            setup.Build.NestOutputs = true;
            var result = await setup.Toolchain.EnsureAsync("vulkan");
            var vk = NotNull(result.Vulkan);
            Assert.EndsWith("libvulkan-1.dll.a", vk.Library);
        }
    }

    // -- vulkan tag lookup --------------------------------------------------------------

    [Theory]
    [InlineData("{nope", "unexpected Vulkan tags payload")]
    [InlineData("null", "no vulkan-sdk-* tag found in the Khronos repos")]
    [InlineData("[{\"name\": \"v1.0\"}]", "no vulkan-sdk-* tag found in the Khronos repos")]
    public async Task EnsureAsync_VulkanTagPayloadErrorsThrow(string json, string message)
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(dir, fetch: FetchWith("Vulkan-Headers/tags", json));
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal(message, exc.Message);
        }
    }

    [Fact]
    public async Task EnsureAsync_VulkanTagFetchFailureThrows()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            // the tags fetch fails; the w64devkit/ninja steps before it must still succeed
            var fetch = (Func<string, Task<string>>)(url => url.Contains("Vulkan-Headers/tags")
                ? throw new HttpRequestException("offline")
                : DefaultFetch()(url));
            var setup = CreateToolchain(dir, fetch: fetch);
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal("could not fetch Vulkan tags: offline", exc.Message);
        }
    }

    // -- glslc ---------------------------------------------------------------------------

    [Theory]
    [InlineData("{nope", "unexpected releases payload for KhronosGroup/glslang")]
    [InlineData("null", "no stable glslang release found")]
    [InlineData("[{\"tag_name\": \"main-tot\", \"draft\": false, \"assets\": []}]", "no stable glslang release found")]
    [InlineData("[{\"tag_name\": \"16.5.0\", \"draft\": true, \"assets\": []}]", "no stable glslang release found")]
    public async Task EnsureAsync_GlslangPayloadErrorsThrow(string json, string message)
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(dir, fetch: FetchWith("KhronosGroup/glslang", json));
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal(message, exc.Message);
        }
    }

    [Fact]
    public async Task EnsureAsync_GlslangFetchFailureThrows()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var fetch = (Func<string, Task<string>>)(url => url.Contains("KhronosGroup/glslang")
                ? throw new HttpRequestException("offline")
                : DefaultFetch()(url));
            var setup = CreateToolchain(dir, fetch: fetch);
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal("could not fetch KhronosGroup/glslang releases: offline", exc.Message);
        }
    }

    [Fact]
    public async Task EnsureAsync_GlslangAssetMissingThrows()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            const string json = """
                [{"tag_name": "16.6.0", "draft": false, "assets": [
                  {"name": "glslang-16.6.0-linux-x86_64.zip", "browser_download_url": "https://example.org/x", "size": 1}
                ]}]
                """;
            var setup = CreateToolchain(dir, fetch: FetchWith("KhronosGroup/glslang", json));
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal("asset glslang-16.6.0-windows-x86_64-release.zip not found in glslang 16.6.0", exc.Message);
        }
    }

    [Fact]
    public async Task EnsureAsync_GlslangMissingAfterExtractionThrows()
    {
        using var dir = new TempDir();
        var (_, scope) = FakeSystemCmake(dir);
        using (scope)
        {
            var setup = CreateToolchain(dir, download: DownloadWith("example.org/glslang.zip", _ => WriteZip(_)));
            var exc = await Assert.ThrowsAsync<ProvisionException>(() => setup.Toolchain.EnsureAsync("vulkan"));
            Assert.Equal("glslc.exe not found after extraction", exc.Message);
        }
    }

    // -- environment ---------------------------------------------------------------------

    [Fact]
    public void BuildEnvironment_PrependsToolchainDirsToPath()
    {
        var original = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", "a;b");
        try
        {
            var env = BuildToolchain.BuildEnvironment("gcc", "ninja");
            Assert.Equal(string.Join(Path.PathSeparator, "gcc", "ninja", "a;b"), env["PATH"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    [Fact]
    public void BuildEnvironment_WithoutExistingPath()
    {
        var original = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", null);
        try
        {
            var env = BuildToolchain.BuildEnvironment("gcc", "ninja");
            Assert.Equal(string.Join(Path.PathSeparator, "gcc", "ninja"), env["PATH"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    // -- source tarballs -------------------------------------------------------------------

    [Fact]
    public async Task FetchSourceAsync_MovesTopLevelDirectoryIntoPlace()
    {
        using var dir = new TempDir();
        var sourceDir = Path.Combine(dir.Path, "nested", "src");
        Directory.CreateDirectory(sourceDir);
        File.WriteAllText(Path.Combine(sourceDir, "stale.txt"), "old");
        var milestones = new List<string>();

        await BuildToolchain.FetchSourceAsync(
            (uri, dest, _) =>
            {
                Tarball.Create(dest, "Vulkan-Headers-v1.0", ("CMakeLists.txt", "cmake"));
                return Task.FromResult("sha");
            },
            dir.Path,
            "KhronosGroup/Vulkan-Headers",
            "v1.0",
            sourceDir,
            milestones.Add);

        Assert.True(File.Exists(Path.Combine(sourceDir, "CMakeLists.txt")));
        Assert.False(File.Exists(Path.Combine(sourceDir, "stale.txt")));
        Assert.Contains("downloading KhronosGroup/Vulkan-Headers source (v1.0) ...", milestones);
    }

    [Fact]
    public async Task FetchSourceAsync_DownloadFailureThrows()
    {
        using var dir = new TempDir();
        var exc = await Assert.ThrowsAsync<ProvisionException>(() =>
            BuildToolchain.FetchSourceAsync(
                (_, _, _) => throw new HttpRequestException("offline"),
                dir.Path,
                "ggerganov/whisper.cpp",
                "b5907",
                Path.Combine(dir.Path, "src"),
                _ => { }));
        Assert.Equal("could not download ggerganov/whisper.cpp source (b5907): offline", exc.Message);
    }

    [Fact]
    public async Task FetchSourceAsync_UnexpectedLayoutThrows()
    {
        using var dir = new TempDir();
        var exc = await Assert.ThrowsAsync<ProvisionException>(() =>
            BuildToolchain.FetchSourceAsync(
                (uri, dest, _) =>
                {
                    Tarball.CreateFlat(dest, "CMakeLists.txt", "cmake");
                    return Task.FromResult("sha");
                },
                dir.Path,
                "KhronosGroup/Vulkan-Headers",
                "v1.0",
                Path.Combine(dir.Path, "src"),
                _ => { }));
        Assert.Equal("unexpected tarball layout for KhronosGroup/Vulkan-Headers", exc.Message);
    }
}
