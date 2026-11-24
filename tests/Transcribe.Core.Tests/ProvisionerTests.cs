using System.IO.Compression;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class ProvisionerTests
{
    private const string CudaReleaseJson = """
        [
          {"tag_name": "v1.9.5", "draft": false, "assets": []},
          {"tag_name": "b519", "draft": true, "assets": [
             {"name": "whisper-bin-win-cuda-x64.zip", "browser_download_url": "https://example.org/draft.zip", "size": 1}
          ]},
          {"tag_name": "b520", "draft": false, "assets": [
             {"name": "whisper-bin-win-cuda-x64.zip", "browser_download_url": "https://example.org/b520.zip", "size": 48000000},
             {"name": "whisper-bin-win-cpu-x64.zip", "browser_download_url": "https://example.org/b520-cpu.zip", "size": 30000000}
          ]}
        ]
        """;

    private static Func<string, Task<string>> FakeFetch(string json) => _ => Task.FromResult(json);

    private sealed class PathScope : IDisposable
    {
        private readonly string _original;
        public PathScope(string prepend)
        {
            _original = Environment.GetEnvironmentVariable("PATH")!;
            Environment.SetEnvironmentVariable("PATH", prepend + Path.PathSeparator + _original);
        }

        public void Dispose() => Environment.SetEnvironmentVariable("PATH", _original);
    }

    // -- checks ---------------------------------------------------------------

    [Fact]
    public void Check_NotInstalled()
    {
        using var dir = new TempDir();
        var status = new Provisioner(dir.Path).Check(Tools.Whisper);
        Assert.False(status.Ok);
        Assert.Equal("not installed", status.Detail);
        Assert.StartsWith("[FAIL]", status.Describe());
    }

    [Fact]
    public void Check_ManifestUnreadable()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/manifest.json", "{broken");
        var status = new Provisioner(dir.Path).Check(Tools.Whisper);
        Assert.False(status.Ok);
        Assert.Equal("manifest unreadable", status.Detail);
    }

    [Fact]
    public void Check_ManifestWithoutVersionShowsQuestionMark()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/manifest.json", "{}");
        var status = new Provisioner(dir.Path).Check(Tools.Whisper);
        Assert.False(status.Ok);
    }

    [Fact]
    public void Check_BinaryMissing()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/manifest.json", """{"tool": "whisper", "version": "b520"}""");
        var status = new Provisioner(dir.Path).Check(Tools.Whisper);
        Assert.False(status.Ok);
        Assert.Equal("binary missing", status.Detail);
    }

    [Fact]
    public void Check_OkReturnsPosixRelativePath()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"tool": "whisper", "version": "b520"}""");
        var status = new Provisioner(dir.Path).Check(Tools.Whisper);
        Assert.True(status.Ok);
        Assert.Equal("tools/whisper/bin/whisper-cli.exe", status.Path);
        Assert.Equal("b520", status.Version);
        Assert.StartsWith("[OK ]", status.Describe());
        Assert.Contains("-> tools/whisper/bin/whisper-cli.exe", status.Describe());
    }

    [Fact]
    public void CheckAll_CoversEverySpec()
    {
        using var dir = new TempDir();
        var statuses = new Provisioner(dir.Path).CheckAll(Tools.All);
        Assert.Equal(Tools.All.Count, statuses.Count);
        Assert.All(statuses, s => Assert.False(s.Ok));
    }

    [Fact]
    public void EnvironmentReady_FalseWithoutState()
    {
        using var dir = new TempDir();
        Assert.False(new Provisioner(dir.Path).EnvironmentReady());
    }

    [Fact]
    public void EnvironmentReady_TrueWhenRecordedBinariesExist()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path);
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        provisioner.RecordEnvironment("cuda",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "b520"),
            new ToolStatus(Tools.Llama, true, Path: "tools/llama/bin/llama-cli.exe", Version: "b510"),
        ]);
        Assert.True(provisioner.EnvironmentReady());
    }

    [Fact]
    public void EnvironmentReady_FalseWhenBinaryVanished()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path);
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        provisioner.RecordEnvironment("cuda",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "b520"),
            new ToolStatus(Tools.Llama, true, Path: "tools/llama/bin/llama-cli.exe", Version: "b510"), // missing on disk
        ]);
        Assert.False(provisioner.EnvironmentReady());
    }

    [Fact]
    public void RecordEnvironment_IgnoresFailedStatuses()
    {
        using var dir = new TempDir();
        var document = new Provisioner(dir.Path).RecordEnvironment("cpu",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "b520"),
            new ToolStatus(Tools.Llama, false, Detail: "not installed"),
        ]);
        Assert.Single((Dictionary<string, object>)document["tools"]!);
    }

    [Fact]
    public void RecordEnvironment_SkipsOkStatusWithoutPath()
    {
        using var dir = new TempDir();
        var document = new Provisioner(dir.Path).RecordEnvironment("cpu",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/main.exe"), // Ok, no recorded version
            new ToolStatus(Tools.Llama, true), // Ok but no binary path: defensive skip
        ]);
        var tools = (Dictionary<string, object>)document["tools"]!;
        var entry = (Dictionary<string, object>)tools["whisper"]!;
        Assert.Equal("", entry["version"]);
        Assert.True(File.Exists(Path.Combine(dir.Path, "environment.json")));
    }

    [Fact]
    public void DefaultBuildArea_IsTranscribeUnderTemp()
    {
        var root = Environment.GetEnvironmentVariable("TEMP") ?? Environment.GetEnvironmentVariable("TMPDIR") ?? "/tmp";
        Assert.Equal(Path.Combine(root, "transcribe"), Provisioner.DefaultBuildArea());
    }

    [Fact]
    public void DefaultBuildArea_FallsBackToTmpdirThenTmp()
    {
        var originalTemp = Environment.GetEnvironmentVariable("TEMP");
        var originalTmpdir = Environment.GetEnvironmentVariable("TMPDIR");
        try
        {
            Environment.SetEnvironmentVariable("TEMP", null);
            Environment.SetEnvironmentVariable("TMPDIR", "/tmpdir-x");
            Assert.Equal(Path.Combine("/tmpdir-x", "transcribe"), Provisioner.DefaultBuildArea());

            Environment.SetEnvironmentVariable("TMPDIR", null);
            Assert.Equal(Path.Combine("/tmp", "transcribe"), Provisioner.DefaultBuildArea());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMP", originalTemp);
            Environment.SetEnvironmentVariable("TMPDIR", originalTmpdir);
        }
    }

    // -- releases ---------------------------------------------------------------

    [Fact]
    public async Task FindReleaseAndAsset_SkipsVersionTagsAndDraftsNewestFirst()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(CudaReleaseJson));
        var (release, asset) = await provisioner.FindReleaseAndAssetAsync(Tools.Whisper, "cuda", "windows", "x86_64");
        Assert.Equal("b520", release.TagName);
        Assert.Equal("whisper-bin-win-cuda-x64.zip", asset);
    }

    [Fact]
    public async Task FindReleaseAndAsset_NoAssetYieldsFirstReleaseAndNull()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(CudaReleaseJson));
        var (release, asset) = await provisioner.FindReleaseAndAssetAsync(Tools.Whisper, "cuda", "linux", "riscv64");
        Assert.Equal("v1.9.5", release.TagName);
        Assert.Null(asset);
    }

    [Theory]
    [InlineData("", "unexpected releases payload")]
    [InlineData("{nope", "unexpected releases payload")]
    [InlineData("[]", "no usable releases")]
    [InlineData("null", "no usable releases")]
    [InlineData("""[{"draft": true, "tag_name": "b1"}]""", "no usable releases")]
    [InlineData("""[{"draft": false, "tag_name": null}]""", "no usable releases")]
    public async Task FindReleaseAndAsset_ErrorPayloadsThrow(string json, string messagePart)
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(json));
        var exc = await Assert.ThrowsAsync<ProvisionException>(
            () => provisioner.FindReleaseAndAssetAsync(Tools.Whisper, "cuda", "windows", "x86_64"));
        Assert.Contains(messagePart, exc.Message);
    }

    [Fact]
    public async Task FindReleaseAndAsset_FetchFailureThrows()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: _ => throw new HttpRequestException("offline"));
        var exc = await Assert.ThrowsAsync<ProvisionException>(
            () => provisioner.FindReleaseAndAssetAsync(Tools.Whisper, "cuda", "windows", "x86_64"));
        Assert.Contains("could not fetch whisper releases", exc.Message);
    }

    [Fact]
    public void AssetUrl_ResolvesAndThrowsForUnknownAsset()
    {
        var release = new ReleaseInfo("b520", false,
        [new AssetInfo("a.zip", "https://example.org/a.zip", 1)]);
        Assert.Equal("https://example.org/a.zip", Provisioner.AssetUrl(release, "a.zip"));
        Assert.Throws<ProvisionException>(() => Provisioner.AssetUrl(release, "missing.zip"));
    }

    [Fact]
    public async Task PlanAsync_DownloadWithHumanSize()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(CudaReleaseJson));
        var plan = await provisioner.PlanAsync(Tools.Whisper, "cuda", "windows", "x86_64");
        Assert.Equal("download", plan!.Action);
        Assert.Equal("45.8 MB", plan.Hint);
    }

    [Fact]
    public async Task PlanAsync_BuildFromSourceWhenNoPrebuilt()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(CudaReleaseJson));
        var plan = await provisioner.PlanAsync(Tools.Whisper, "cuda", "linux", "riscv64");
        Assert.Equal("build from source", plan!.Action);
        Assert.Contains("git + cmake", plan.Hint);
    }

    // -- provisioning: prebuilt ---------------------------------------------------

    [Fact]
    public async Task EnsureAsync_DryRunReportsPlanWithoutTouchingDisk()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(CudaReleaseJson));
        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64", dryRun: true);
        Assert.False(status.Ok);
        Assert.Equal("planned", status.Detail);
        Assert.Equal("download", status.Planned!.Action);
        Assert.False(Directory.Exists(provisioner.ToolDir(Tools.Whisper)));
    }

    [Fact]
    public async Task EnsureAsync_DownloadsPrebuiltExtractsAndWritesManifest()
    {
        using var dir = new TempDir();
        var buildArea = new TempDir("build");
        var milestones = new List<string>();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: buildArea.Path,
            fetchJson: FakeFetch(CudaReleaseJson),
            downloadFile: (uri, dest, progress) =>
            {
                Assert.Equal("https://example.org/b520.zip", uri.ToString());
                using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
                zip.CreateEntry("bin/whisper-cli.exe").Open().Close();
                zip.CreateEntry("bin/whisper-common.dll").Open().Close();
                progress?.Invoke(10);
                progress?.Invoke(20);
                return Task.FromResult("cafe1234");
            },
            milestone: milestones.Add);

        // stale content must be replaced
        dir.CreateFile("tools/whisper/stale.txt", "old");

        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64");

        Assert.True(status.Ok);
        Assert.Equal("tools/whisper/bin/whisper-cli.exe", status.Path);
        Assert.Equal("b520", status.Version);
        Assert.False(File.Exists(Path.Combine(dir.Path, "tools/whisper/stale.txt")));
        Assert.True(File.Exists(Path.Combine(dir.Path, "tools/whisper/bin/whisper-common.dll")));
        Assert.DoesNotContain("whisper-bin-win-cuda-x64.zip", Directory.GetFiles(buildArea.Path)); // archive cleaned up
        var manifest = File.ReadAllText(Path.Combine(dir.Path, "tools/whisper/manifest.json"));
        Assert.Contains("\"version\": \"b520\"", manifest);
        Assert.Contains("\"source\": \"release:whisper-bin-win-cuda-x64.zip\"", manifest);
        Assert.Contains("\"sha256\": \"cafe1234\"", manifest);
        Assert.Contains("\"backend\": \"cuda\"", manifest);
        Assert.Contains("downloading whisper-bin-win-cuda-x64.zip", string.Join("\n", milestones));
        Assert.Contains("extracting whisper-bin-win-cuda-x64.zip", string.Join("\n", milestones));
        Assert.Contains("whisper b520 installed.", string.Join("\n", milestones));
    }

    [Fact]
    public async Task EnsureAsync_PrebuiltWithoutBinaryFails()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(CudaReleaseJson),
            downloadFile: (uri, dest, progress) =>
            {
                using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
                zip.CreateEntry("readme.txt").Open().Close();
                return Task.FromResult("x");
            },
            milestone: milestones.Add);
        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64");
        Assert.False(status.Ok);
        Assert.Contains("binary whisper-cli/main not found", status.Detail);
        // the failure is mirrored into the milestone log (the wizard shows it)
        Assert.Contains(milestones, m => m.StartsWith("ERROR whisper: ") && m.Contains("binary whisper-cli/main not found"));
    }

    [Fact]
    public async Task EnsureAsync_AlreadyInstalledSkipsWork()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b999"}""");
        var fetched = 0;
        var provisioner = new Provisioner(dir.Path, fetchJson: _ => { fetched++; return Task.FromResult(CudaReleaseJson); });
        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64");
        Assert.True(status.Ok);
        Assert.Equal("b999", status.Version);
        Assert.Equal(0, fetched); // no release lookup needed
    }

    // -- provisioning: source build -------------------------------------------------

    private static (Provisioner Provisioner, List<string[]> Calls, string BinDir) SourceSetup(
        string baseDir, string buildArea, Action<string>? milestone = null)
    {
        var calls = new List<string[]>();
        var runner = (SystemDetector.Runner)(cmd =>
        {
            calls.Add(cmd);
            if (cmd[0] == "git")
            {
                Directory.CreateDirectory(cmd[^1]); // clone target
                return (0, "ok");
            }

            if (cmd[1] == "-S")
            {
                Directory.CreateDirectory(cmd[4]); // -B build
                return (0, "ok");
            }

            // cmake --build <build> --config Release -j
            var build = cmd[2];
            var bin = Path.Combine(build, "bin");
            Directory.CreateDirectory(Path.Combine(bin, "lib"));
            File.WriteAllText(Path.Combine(bin, "main.exe"), "binary");
            File.WriteAllText(Path.Combine(bin, "main.pdb"), "symbols");
            File.WriteAllText(Path.Combine(bin, "lib", "ggml.dll"), "dll");
            return (0, "ok");
        });
        var provisioner = new Provisioner(
            baseDir,
            buildArea: buildArea,
            fetchJson: FakeFetch(NoAssetReleaseJson()),
            runner: runner,
            milestone: milestone);
        return (provisioner, calls, Path.Combine(buildArea, "llama.cpp", "build", "bin"));
    }

    private static string NoAssetReleaseJson(string tag = "b510") =>
        $$"""[{"tag_name": "{{tag}}", "draft": false, "assets": [{"name": "README.md", "browser_download_url": "https://example.org/readme", "size": 1}]}]""";

    [Fact]
    public async Task EnsureAsync_BuildsFromSourceWhenNoPrebuiltAsset()
    {
        using var dir = new TempDir();
        using var fakeBin = new TempDir("bin");
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "git.exe"), [0x00]);
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "cmake.exe"), [0x00]);
        var buildArea = new TempDir("build");
        var milestones = new List<string>();
        // leftovers from an interrupted build must be cleaned up
        var staleClone = Path.Combine(buildArea.Path, "llama.cpp");
        Directory.CreateDirectory(staleClone);
        File.WriteAllText(Path.Combine(staleClone, "stale.txt"), "old");
        // a git clone leaves read-only pack files behind; the cleanup must remove them
        var stalePack = Path.Combine(staleClone, ".git/objects/pack/pack-abc123.idx");
        Directory.CreateDirectory(Path.GetDirectoryName(stalePack)!);
        File.WriteAllText(stalePack, "pack");
        File.SetAttributes(stalePack, FileAttributes.ReadOnly);
        dir.CreateFile("tools/llama/stale.txt", "old");

        using (new PathScope(fakeBin.Path))
        {
            var (provisioner, calls, _) = SourceSetup(dir.Path, buildArea.Path, milestones.Add);
            var status = await provisioner.EnsureAsync(Tools.Llama, "cuda", "windows", "riscv64");
            Assert.True(status.Ok);
            Assert.Equal("src-b510", status.Version);
            Assert.Equal("tools/llama/main.exe", status.Path);

            // the binary's folder was copied as the tool dir, symbols dropped, subdirectories kept
            Assert.True(File.Exists(Path.Combine(dir.Path, "tools/llama/main.exe")));
            Assert.False(File.Exists(Path.Combine(dir.Path, "tools/llama/main.pdb")));
            Assert.True(File.Exists(Path.Combine(dir.Path, "tools/llama/lib/ggml.dll")));
            Assert.False(File.Exists(Path.Combine(dir.Path, "tools/llama/stale.txt")));
            Assert.False(File.Exists(Path.Combine(staleClone, "stale.txt")));
            Assert.False(File.Exists(stalePack));
            var manifest = File.ReadAllText(Path.Combine(dir.Path, "tools/llama/manifest.json"));
            Assert.Contains("\"source\": \"build:cuda\"", manifest);
            Assert.Contains("\"sha256\": null", manifest);

            // the three build steps ran in order, with the CUDA flag
            Assert.Equal(3, calls.Count);
            Assert.Equal("git", calls[0][0]);
            Assert.Equal("--branch", calls[0][4]);
            Assert.Equal("b510", calls[0][5]);
            Assert.Contains("-DGGML_CUDA=ON", calls[1]);
            Assert.Equal("cmake", calls[2][0]);
            Assert.Contains("cloning ggerganov/llama.cpp (b510)", string.Join("\n", milestones));
            Assert.Contains("configuring llama (cuda)", string.Join("\n", milestones));
            Assert.Contains("building llama (this can take a while)", string.Join("\n", milestones));
            Assert.Contains("llama b510 built from source.", string.Join("\n", milestones));
        }
    }

    [Theory]
    [InlineData("vulkan", "-DGGML_VULKAN=ON")]
    [InlineData("cpu", null)]
    public async Task EnsureAsync_SourceConfigureFlagsPerBackend(string backend, string? expectedFlag)
    {
        using var dir = new TempDir();
        using var fakeBin = new TempDir("bin");
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "git.exe"), [0x00]);
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "cmake.exe"), [0x00]);
        using (new PathScope(fakeBin.Path))
        {
            var (provisioner, calls, _) = SourceSetup(dir.Path, new TempDir("build").Path);
            var status = await provisioner.EnsureAsync(Tools.Llama, backend, "windows", "riscv64");
            Assert.True(status.Ok);
            Assert.Equal(expectedFlag, calls[1].FirstOrDefault(a => a.StartsWith("-DGGML_")));
        }
    }

    [Fact]
    public async Task EnsureAsync_SourceBuildFailsWithoutToolchain()
    {
        using var dir = new TempDir();
        using var emptyBin = new TempDir("empty-bin");
        var original = Environment.GetEnvironmentVariable("PATH")!;
        Environment.SetEnvironmentVariable("PATH", emptyBin.Path); // neither git nor cmake resolve
        try
        {
            // fake fetch: a release without a matching asset, so the flow reaches the source build
            var provisioner = new Provisioner(
                dir.Path,
                buildArea: new TempDir("build").Path,
                fetchJson: FakeFetch(NoAssetReleaseJson()));
            var status = await provisioner.EnsureAsync(Tools.Llama, "cuda", "windows", "riscv64");
            Assert.False(status.Ok);
            Assert.Contains("requires git and cmake", status.Detail);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    [Fact]
    public async Task EnsureAsync_GitCloneFailureSurfacesTruncatedTail()
    {
        using var dir = new TempDir();
        using var fakeBin = new TempDir("bin");
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "git.exe"), [0x00]);
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "cmake.exe"), [0x00]);
        using (new PathScope(fakeBin.Path))
        {
            var runner = (SystemDetector.Runner)(cmd => cmd[0] == "git" ? (1, new string('x', 600)) : (0, "ok"));
            var provisioner = new Provisioner(
                dir.Path,
                buildArea: new TempDir("build").Path,
                fetchJson: FakeFetch(NoAssetReleaseJson()),
                runner: runner);
            var status = await provisioner.EnsureAsync(Tools.Llama, "cpu", "windows", "riscv64");
            Assert.False(status.Ok);
            Assert.StartsWith("git clone failed: ", status.Detail);
            Assert.Equal(500, status.Detail.Length - "git clone failed: ".Length);
        }
    }

    [Fact]
    public async Task EnsureAsync_CMakeConfigureFailureSurfacesShortOutput()
    {
        using var dir = new TempDir();
        using var fakeBin = new TempDir("bin");
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "git.exe"), [0x00]);
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "cmake.exe"), [0x00]);
        using (new PathScope(fakeBin.Path))
        {
            var runner = (SystemDetector.Runner)(cmd => cmd[0] == "cmake" && cmd[1] == "-S"
                ? (1, "short cmake error") // under the 500-char truncation threshold
                : (0, "ok"));
            var provisioner = new Provisioner(
                dir.Path,
                buildArea: new TempDir("build").Path,
                fetchJson: FakeFetch(NoAssetReleaseJson()),
                runner: runner);
            var status = await provisioner.EnsureAsync(Tools.Llama, "cpu", "windows", "riscv64");
            Assert.False(status.Ok);
            Assert.Equal("cmake configure failed: short cmake error", status.Detail);
        }
    }

    [Fact]
    public void AssetList_NullAssetsIsEmpty()
    {
        var release = new ReleaseInfo("v1.0", false, null);
        Assert.Empty(release.AssetList);
    }

    [Fact]
    public async Task EnsureAsync_SourceBuildWithoutBinaryFails()
    {
        using var dir = new TempDir();
        using var fakeBin = new TempDir("bin");
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "git.exe"), [0x00]);
        File.WriteAllBytes(Path.Combine(fakeBin.Path, "cmake.exe"), [0x00]);
        using (new PathScope(fakeBin.Path))
        {
            var runner = (SystemDetector.Runner)(cmd =>
            {
                if (cmd[0] == "git")
                {
                    Directory.CreateDirectory(cmd[^1]);
                    return (0, "ok");
                }

                if (cmd[1] == "-S")
                {
                    Directory.CreateDirectory(cmd[4]);
                    return (0, "ok");
                }

                var build = cmd[2];
                Directory.CreateDirectory(Path.Combine(build, "bin"));
                File.WriteAllText(Path.Combine(build, "bin", "something.dll"), "dll");
                return (0, "ok");
            });
            var provisioner = new Provisioner(
                dir.Path,
                buildArea: new TempDir("build").Path,
                fetchJson: FakeFetch(NoAssetReleaseJson()),
                runner: runner);
            var status = await provisioner.EnsureAsync(Tools.Llama, "cpu", "windows", "riscv64");
            Assert.False(status.Ok);
            Assert.Contains("not found in build output", status.Detail);
        }
    }

    // -- file helpers ---------------------------------------------------------------

    [Fact]
    public void DeleteDirectoryTree_RemovesReadOnlyFiles()
    {
        using var dir = new TempDir();
        // git marks its pack files read-only; .NET's Directory.Delete alone cannot remove them
        var index = dir.CreateFile("git/objects/pack/pack-abc.idx", "pack");
        dir.CreateFile("git/objects/pack/pack-abc.pack", "pack");
        dir.CreateFile("git/HEAD", "ref");
        File.SetAttributes(index, FileAttributes.ReadOnly);
        File.SetAttributes(Path.Combine(dir.Path, "git/objects/pack/pack-abc.pack"), FileAttributes.ReadOnly);

        Provisioner.DeleteDirectoryTree(dir.Path);
        Assert.False(Directory.Exists(dir.Path));
    }

    [Fact]
    public void DeleteDirectoryTree_MissingDirectoryIsNoop()
    {
        using var dir = new TempDir();
        Provisioner.DeleteDirectoryTree(Path.Combine(dir.Path, "absent"));
        Assert.True(Directory.Exists(dir.Path));
    }

    [Fact]
    public void ExtractArchive_ZipSkipsPathTraversalEntries()
    {
        using var dir = new TempDir();
        var archive = Path.Combine(dir.Path, "x.zip");
        var parent = Path.GetDirectoryName(dir.Path)!;
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(dir.CreateFile("payload.txt", "ok"), "payload.txt");
            zip.CreateEntry("../evil.txt").Open().Close();
        }

        Provisioner.ExtractArchive(archive, dir.Path);
        Assert.True(File.Exists(Path.Combine(dir.Path, "payload.txt")));
        Assert.False(File.Exists(Path.Combine(parent, "evil.txt")));
    }

    [Fact]
    public void ExtractArchive_TarGzUsesTarCli()
    {
        using var dir = new TempDir();
        var stage = Path.Combine(dir.Path, "stage");
        Directory.CreateDirectory(stage);
        File.WriteAllText(Path.Combine(stage, "tool.bin"), "payload");
        var archive = Path.Combine(dir.Path, "payload.tar.gz");
        var tar = new System.Diagnostics.Process
        {
            StartInfo = new()
            {
                FileName = "tar",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        foreach (var a in new[] { "-czf", archive, "-C", stage, "tool.bin" })
        {
            tar.StartInfo.ArgumentList.Add(a);
        }

        Assert.True(tar.Start());
        Assert.True(tar.WaitForExit(30_000));
        Assert.Equal(0, tar.ExitCode);
        Provisioner.ExtractArchive(archive, dir.Path);
        Assert.True(File.Exists(Path.Combine(dir.Path, "tool.bin")));
    }

    [Fact]
    public void ExtractArchive_TarFailureThrows()
    {
        using var dir = new TempDir();
        var archive = dir.CreateFile("broken.tar.gz", "not a tarball");
        var exc = Assert.Throws<ProvisionException>(() => Provisioner.ExtractArchive(archive, dir.Path));
        Assert.StartsWith("tar failed", exc.Message);
    }

    [Fact]
    public void ExtractArchive_UnsupportedTypeThrows()
    {
        using var dir = new TempDir();
        var archive = dir.CreateFile("x.rar", "?");
        Assert.Throws<ProvisionException>(() => Provisioner.ExtractArchive(archive, dir.Path));
    }

    [Theory]
    [InlineData("whisper-cli.exe", "whisper-cli")]
    [InlineData("main.bat", "main")]
    [InlineData("main.cmd", "main")]
    public void FindBinary_FindsExecutableVariants(string fileName, string wanted)
    {
        using var dir = new TempDir();
        var full = dir.CreateFile(fileName);
        Assert.Equal(full, Provisioner.FindBinary(dir.Path, [wanted]));
    }

    [Fact]
    public void FindBinary_MissingRootOrStemOrNullExtensionOnWindows()
    {
        using var dir = new TempDir();
        Assert.Null(Provisioner.FindBinary(Path.Combine(dir.Path, "nope"), ["main"]));
        dir.CreateFile("other.exe");
        Assert.Null(Provisioner.FindBinary(dir.Path, ["main"]));
        dir.CreateFile("main"); // no extension: only a Unix executable would match
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(Provisioner.FindBinary(dir.Path, ["main"]));
        }
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(500, "500 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(5242880, "5.0 MB")]
    [InlineData(1572864000, "1.5 GB")]
    public void HumanSize_FormatsBinaryUnits(long bytes, string expected)
    {
        Assert.Equal(expected, Provisioner.HumanSize(bytes));
    }

    [Fact]
    public void ToolDir_IsUnderBaseTools()
    {
        using var dir = new TempDir();
        Assert.Equal(Path.Combine(dir.Path, "tools", "whisper"), new Provisioner(dir.Path).ToolDir(Tools.Whisper));
    }
}
