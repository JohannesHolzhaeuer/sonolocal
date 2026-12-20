using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

public class ProvisionerTests
{
    private const string CudaReleaseJson = """
        {"tag_name": "b520", "draft": false, "assets": [
           {"name": "whisper-bin-win-cuda-x64.zip", "browser_download_url": "https://example.org/b520.zip", "size": 48000000},
           {"name": "whisper-bin-win-cpu-x64.zip", "browser_download_url": "https://example.org/b520-cpu.zip", "size": 30000000}
        ]}
        """;

    private const string CudaReleaseJsonWithDigest = """
        {"tag_name": "b520", "draft": false, "assets": [
           {"name": "whisper-bin-win-cuda-x64.zip", "browser_download_url": "https://example.org/b520.zip", "size": 48000000, "digest": "sha256:cafe1234"}
        ]}
        """;

    private static Func<string, Task<string>> FakeFetch(string json) => _ => Task.FromResult(json);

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
    public void Check_BackendMatchIsOk()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"tool": "whisper", "version": "b520", "backend": "cpu"}""");
        var status = new Provisioner(dir.Path).Check(Tools.Whisper, "cpu");
        Assert.True(status.Ok);
    }

    [Fact]
    public void Check_BackendMismatchIsNotInstalled()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"tool": "whisper", "version": "b520", "backend": "cpu"}""");
        var status = new Provisioner(dir.Path).Check(Tools.Whisper, "vulkan");
        Assert.False(status.Ok);
        Assert.Equal("b520", status.Version);
        Assert.Equal("installed for 'cpu', but 'vulkan' is selected", status.Detail);
        Assert.Null(status.Path);
    }

    [Fact]
    public void Check_WithoutABackendIgnoresTheManifestBackend()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"tool": "whisper", "version": "b520", "backend": "cuda"}""");
        Assert.True(new Provisioner(dir.Path).Check(Tools.Whisper).Ok);
    }

    [Fact]
    public void Check_AManifestWithoutABackendIsAccepted()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"tool": "whisper", "version": "b520"}""");
        Assert.True(new Provisioner(dir.Path).Check(Tools.Whisper, "vulkan").Ok);
    }

    [Fact]
    public void CheckAll_ForwardsTheBackend()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b520", "backend": "cpu"}""");
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "b510", "backend": "cpu"}""");
        Assert.All(new Provisioner(dir.Path).CheckAll(Tools.All, "vulkan"), s => Assert.False(s.Ok));
        Assert.All(new Provisioner(dir.Path).CheckAll(Tools.All, "cpu"), s => Assert.True(s.Ok));
        Assert.All(new Provisioner(dir.Path).CheckAll(Tools.All), s => Assert.True(s.Ok));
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
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b520", "backend": "cuda"}""");
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "b510", "backend": "cuda"}""");
        provisioner.RecordEnvironment("cuda",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "b520"),
            new ToolStatus(Tools.Llama, true, Path: "tools/llama/bin/llama-cli.exe", Version: "b510"),
        ]);
        Assert.True(provisioner.EnvironmentReady());
    }

    [Fact]
    public void EnvironmentReady_FalseWhenAToolWasBuiltForAnotherBackend()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path);
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b520", "backend": "cpu"}"""); // old build
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "b510", "backend": "vulkan"}""");
        provisioner.RecordEnvironment("vulkan",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "b520"),
            new ToolStatus(Tools.Llama, true, Path: "tools/llama/bin/llama-cli.exe", Version: "b510"),
        ]);
        Assert.False(provisioner.EnvironmentReady());
    }

    [Fact]
    public void EnvironmentReady_WithoutABackendInTheStateOnlyChecksTheBinaries()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b520"}""");
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "b510"}""");
        File.WriteAllText(
            Path.Combine(dir.Path, "environment.json"),
            """{"schema": 1, "tools": {"whisper": {"binary": "tools/whisper/bin/whisper-cli.exe", "version": "b520"}, "llama": {"binary": "tools/llama/bin/llama-cli.exe", "version": "b510"}}}""");
        Assert.True(new Provisioner(dir.Path).EnvironmentReady());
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
        Assert.Equal(Path.Combine(root, "sonolocal"), Provisioner.DefaultBuildArea());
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
            Assert.Equal(Path.Combine("/tmpdir-x", "sonolocal"), Provisioner.DefaultBuildArea());

            Environment.SetEnvironmentVariable("TMPDIR", null);
            Assert.Equal(Path.Combine("/tmp", "sonolocal"), Provisioner.DefaultBuildArea());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMP", originalTemp);
            Environment.SetEnvironmentVariable("TMPDIR", originalTmpdir);
        }
    }

    // -- releases ---------------------------------------------------------------

    [Fact]
    public async Task FindReleaseAndAsset_TakesTheLatestReleaseAndItsAsset()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(CudaReleaseJson));
        var (release, asset) = await provisioner.FindReleaseAndAssetAsync(Tools.Whisper, "cuda", "windows", "x86_64");
        Assert.Equal("b520", release.TagName);
        Assert.Equal("whisper-bin-win-cuda-x64.zip", asset);
    }

    [Fact]
    public async Task FindReleaseAndAsset_TakesTheLlamaReleaseWithoutABinary()
    {
        using var dir = new TempDir();
        // an actual llama.cpp release: no binaries, only the build number it corresponds to
        const string json = """
            {"tag_name": "v1.2.0", "draft": false, "prerelease": false, "assets": [
                {"name": "nightly-tag.txt", "browser_download_url": "https://example.org/nightly-tag.txt", "size": 6}
            ]}
            """;
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(json));

        var (release, asset) = await provisioner.FindReleaseAndAssetAsync(Tools.Llama, "vulkan", "windows", "x86_64");

        Assert.Equal("v1.2.0", release.TagName);
        Assert.Null(asset); // built from source
    }

    [Fact]
    public async Task FindReleaseAndAsset_RejectsALlamaPrereleaseBuild()
    {
        using var dir = new TempDir();
        // the rolling b<build> releases carry the prebuilt binaries, but are prereleases
        const string json = """
            {"tag_name": "b13171", "draft": false, "prerelease": true, "assets": [
                {"name": "llama-b13171-bin-win-vulkan-x64.zip", "browser_download_url": "https://example.org/llama.zip", "size": 1}
            ]}
            """;
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(json));

        var exc = await Assert.ThrowsAsync<ProvisionException>(
            () => provisioner.FindReleaseAndAssetAsync(Tools.Llama, "vulkan", "windows", "x86_64"));

        Assert.Contains("no usable releases", exc.Message);
    }

    [Fact]
    public async Task FindReleaseAndAsset_UsesGenericSelectionWhenTheToolPrefixIsMissing()
    {
        using var dir = new TempDir();
        const string json = """
            {"tag_name": "v1.0", "draft": false, "assets": [
                {"name": "tool-bin-win-cpu-x64.zip", "browser_download_url": "https://example.org/tool.zip", "size": 1}
            ]}
            """;
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(json));
        var (_, asset) = await provisioner.FindReleaseAndAssetAsync(Tools.Llama, "cpu", "windows", "x86_64");
        Assert.Equal("tool-bin-win-cpu-x64.zip", asset);
    }

    [Fact]
    public async Task FindReleaseAndAsset_NoAssetYieldsTheReleaseAndNull()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(CudaReleaseJson));
        var (release, asset) = await provisioner.FindReleaseAndAssetAsync(Tools.Whisper, "cuda", "linux", "riscv64");
        Assert.Equal("b520", release.TagName);
        Assert.Null(asset);
    }

    [Theory]
    [InlineData("", "unexpected releases payload")]
    [InlineData("{nope", "unexpected releases payload")]
    [InlineData("[]", "unexpected releases payload")]
    [InlineData("null", "no usable releases")]
    [InlineData("""{"draft": true, "tag_name": "b1"}""", "no usable releases")]
    [InlineData("""{"draft": false, "prerelease": true, "tag_name": "b1"}""", "no usable releases")]
    [InlineData("""{"draft": false, "tag_name": null}""", "no usable releases")]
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
    public void VerifySha256_MatchDoesNothing()
    {
        using var dir = new TempDir();
        var file = dir.CreateFile("a.bin", "data");
        Provisioner.VerifySha256(file, "abc123", "abc123", "a.bin");
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void VerifySha256_MismatchDeletesAndThrows()
    {
        using var dir = new TempDir();
        var file = dir.CreateFile("a.bin", "data");
        var exc = Assert.Throws<ProvisionException>(
            () => Provisioner.VerifySha256(file, "abc123", "deadbeef", "a.bin"));
        Assert.Equal("checksum mismatch for a.bin: expected deadbeef, got abc123", exc.Message);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void VerifySha256_NullExpectedDoesNothing()
    {
        using var dir = new TempDir();
        var file = dir.CreateFile("a.bin", "data");
        Provisioner.VerifySha256(file, "abc123", null, "a.bin");
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("md5:abcd", null)]
    [InlineData("sha256:cafe1234", "cafe1234")]
    [InlineData("SHA256:CAFE1234", "CAFE1234")]
    public void Sha256FromDigest_ExtractsOrSkips(string? digest, string? expected)
    {
        Assert.Equal(expected, Provisioner.Sha256FromDigest(digest));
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

    [Theory]
    [InlineData("cuda", "downloads a portable build toolchain (compiler, CMake, Ninja) and builds the source")]
    [InlineData("vulkan", "downloads a portable build toolchain (compiler, CMake, Ninja, Vulkan SDK parts) and builds the source")]
    public async Task PlanAsync_BuildFromSourceWhenNoPrebuilt(string backend, string hint)
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(CudaReleaseJson));
        var plan = await provisioner.PlanAsync(Tools.Whisper, backend, "linux", "riscv64");
        Assert.Equal("build from source", plan!.Action);
        Assert.Equal(hint, plan.Hint);
    }

    // -- SYCL (Intel GPU) --------------------------------------------------------

    private const string SyclReleaseJson = """
        {"tag_name": "b12823", "draft": false, "assets": [
           {"name": "llama-b12823-bin-win-sycl-x64.zip", "browser_download_url": "https://example.org/sycl.zip", "size": 50000000},
           {"name": "llama-b12823-bin-win-cpu-x64.zip", "browser_download_url": "https://example.org/cpu.zip", "size": 20000000}
        ]}
        """;

    [Fact]
    public void SyclProblem_WhisperHasNoSyclBuild()
    {
        Assert.Contains("whisper.cpp has no Intel SYCL build", Provisioner.SyclProblem(Tools.Whisper, hasPrebuilt: true));
        Assert.Contains("whisper.cpp has no Intel SYCL build", Provisioner.SyclProblem(Tools.Whisper, hasPrebuilt: false));
    }

    [Fact]
    public void SyclProblem_LlamaNeedsAPrebuilt()
    {
        Assert.Null(Provisioner.SyclProblem(Tools.Llama, hasPrebuilt: true));
        Assert.Contains("no prebuilt SYCL binary", Provisioner.SyclProblem(Tools.Llama, hasPrebuilt: false));
        Assert.Contains("Intel oneAPI DPC++ compiler", Provisioner.SyclProblem(Tools.Llama, hasPrebuilt: false));
    }

    [Fact]
    public async Task PlanAsync_SyclWhisperIsNotPossible()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(SyclReleaseJson));
        var plan = await provisioner.PlanAsync(Tools.Whisper, "sycl", "windows", "x86_64");
        Assert.Equal("not possible", plan!.Action);
        Assert.Contains("whisper.cpp has no Intel SYCL build", plan.Hint);
    }

    [Fact]
    public async Task PlanAsync_SyclLlamaWithoutPrebuiltIsNotPossible()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(SyclReleaseJson));
        var plan = await provisioner.PlanAsync(Tools.Llama, "sycl", "windows", "riscv64");
        Assert.Equal("not possible", plan!.Action);
        Assert.Contains("no prebuilt SYCL binary", plan.Hint);
    }

    [Fact]
    public async Task PlanAsync_SyclLlamaWithPrebuiltPlansADownload()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(SyclReleaseJson));
        var plan = await provisioner.PlanAsync(Tools.Llama, "sycl", "windows", "x86_64");
        Assert.Equal("download", plan!.Action);
        Assert.Equal("47.7 MB", plan.Hint);
    }

    [Fact]
    public async Task EnsureAsync_SyclLlamaDownloadsThePrebuilt()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(SyclReleaseJson),
            downloadFile: (uri, dest, progress, _) =>
            {
                Assert.Equal("https://example.org/sycl.zip", uri.ToString());
                using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
                zip.CreateEntry("llama-cli.exe").Open().Close();
                zip.CreateEntry("sycl9.dll").Open().Close(); // the prebuilt bundles the oneAPI runtime
                return Task.FromResult("syclsha");
            },
            milestone: milestones.Add);

        var status = await provisioner.EnsureAsync(Tools.Llama, "sycl", "windows", "x86_64");

        Assert.True(status.Ok);
        Assert.Equal("tools/llama/llama-cli.exe", status.Path);
        var manifest = File.ReadAllText(Path.Combine(dir.Path, "tools/llama/manifest.json"));
        Assert.Contains("\"backend\": \"sycl\"", manifest);
        Assert.Contains("downloading llama-b12823-bin-win-sycl-x64.zip", string.Join("\n", milestones));
    }

    [Fact]
    public async Task EnsureAsync_SyclWhisperFailsWithAClearMessage()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(SyclReleaseJson), milestone: milestones.Add);
        var status = await provisioner.EnsureAsync(Tools.Whisper, "sycl", "windows", "x86_64");
        Assert.False(status.Ok);
        Assert.Contains("whisper.cpp has no Intel SYCL build", status.Detail);
        Assert.Contains(milestones, m => m.StartsWith("ERROR whisper: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureAsync_SyclLlamaWithoutPrebuiltFailsInsteadOfBuilding()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path, fetchJson: FakeFetch(SyclReleaseJson));
        var status = await provisioner.EnsureAsync(Tools.Llama, "sycl", "windows", "riscv64");
        Assert.False(status.Ok);
        Assert.Contains("no prebuilt SYCL binary", status.Detail);
    }

    [Fact]
    public void ToolBackendFor_ReadsThePerToolBackend()
    {
        var state = new Dictionary<string, object?>
        {
            ["backend"] = "vulkan",
            ["tools"] = new Dictionary<string, object>
            {
                ["whisper"] = new Dictionary<string, object> { ["backend"] = "vulkan" },
                ["llama"] = new Dictionary<string, object> { ["binary"] = "b" },
            },
        };
        Assert.Equal("vulkan", Provisioner.ToolBackendFor(state, "whisper"));
        Assert.Null(Provisioner.ToolBackendFor(state, "llama")); // entry without a backend
        Assert.Null(Provisioner.ToolBackendFor(state, "ffmpeg")); // unknown tool
        Assert.Null(Provisioner.ToolBackendFor(new Dictionary<string, object?> { ["backend"] = "vulkan" }, "whisper")); // no tools key
    }

    [Fact]
    public void RecordEnvironment_WithToolBackendsWritesThemPerTool()
    {
        using var dir = new TempDir();
        var document = new Provisioner(dir.Path).RecordEnvironment("vulkan",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "b520"),
            new ToolStatus(Tools.Llama, true, Path: "tools/llama/bin/llama-cli.exe", Version: "b12823"),
        ],
        backendsByTool: new Dictionary<string, string> { ["whisper"] = "vulkan", ["llama"] = "sycl" });
        var tools = (Dictionary<string, object>)document["tools"]!;
        Assert.Equal("vulkan", (string)((Dictionary<string, object>)tools["whisper"])["backend"]!);
        Assert.Equal("sycl", (string)((Dictionary<string, object>)tools["llama"])["backend"]!);
    }

    [Fact]
    public void EnvironmentReady_TrueWhenEachToolMatchesItsOwnBackend()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path);
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b520", "backend": "vulkan"}""");
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "b12823", "backend": "sycl"}""");
        provisioner.RecordEnvironment("vulkan",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "b520"),
            new ToolStatus(Tools.Llama, true, Path: "tools/llama/bin/llama-cli.exe", Version: "b12823"),
        ],
        backendsByTool: new Dictionary<string, string> { ["whisper"] = "vulkan", ["llama"] = "sycl" });
        Assert.True(provisioner.EnvironmentReady());
    }

    [Fact]
    public void EnvironmentReady_FalseWhenAToolMissesItsOwnBackend()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(dir.Path);
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b520", "backend": "vulkan"}""");
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "b12823", "backend": "vulkan"}"""); // built for vulkan, sycl recorded
        provisioner.RecordEnvironment("vulkan",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "b520"),
            new ToolStatus(Tools.Llama, true, Path: "tools/llama/bin/llama-cli.exe", Version: "b12823"),
        ],
        backendsByTool: new Dictionary<string, string> { ["whisper"] = "vulkan", ["llama"] = "sycl" });
        Assert.False(provisioner.EnvironmentReady());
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
            downloadFile: (uri, dest, progress, _) =>
            {
                Assert.Equal("https://example.org/b520.zip", uri.ToString());
                using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
                zip.CreateEntry("bin/whisper-cli.exe").Open().Close();
                zip.CreateEntry("bin/whisper-common.dll").Open().Close();
                progress?.Invoke(10, null);
                progress?.Invoke(20, null);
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
    public async Task EnsureAsync_PrebuiltWithMatchingDigestSucceeds()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(CudaReleaseJsonWithDigest),
            downloadFile: (uri, dest, progress, _) =>
            {
                using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
                zip.CreateEntry("bin/whisper-cli.exe").Open().Close();
                return Task.FromResult("cafe1234");
            });
        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64");
        Assert.True(status.Ok);
    }

    [Fact]
    public async Task EnsureAsync_PrebuiltWithMismatchingDigestFails()
    {
        using var dir = new TempDir();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(CudaReleaseJsonWithDigest),
            downloadFile: (uri, dest, progress, _) =>
            {
                using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
                zip.CreateEntry("bin/whisper-cli.exe").Open().Close();
                return Task.FromResult("deadbeef");
            });
        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64");
        Assert.False(status.Ok);
        Assert.Contains("checksum mismatch for whisper-bin-win-cuda-x64.zip", status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_PrebuiltWithNonSha256DigestSkipsVerification()
    {
        using var dir = new TempDir();
        var json = """
            {"tag_name": "b520", "draft": false, "assets": [
                 {"name": "whisper-bin-win-cuda-x64.zip", "browser_download_url": "https://example.org/b520.zip", "size": 48000000, "digest": "md5:abcd"}
            ]}
            """;
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(json),
            downloadFile: (uri, dest, progress, _) =>
            {
                using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
                zip.CreateEntry("bin/whisper-cli.exe").Open().Close();
                return Task.FromResult("cafe1234");
            });
        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64");
        Assert.True(status.Ok);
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
            downloadFile: (uri, dest, progress, _) =>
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
        Assert.Contains(milestones, m => m.StartsWith("ERROR whisper: ", StringComparison.Ordinal) && m.Contains("binary whisper-cli/main not found"));
    }

    [Fact]
    public async Task EnsureAsync_AlreadyInstalledSkipsWork()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b999", "backend": "cuda"}""");
        var fetched = 0;
        var provisioner = new Provisioner(dir.Path, fetchJson: _ => { fetched++; return Task.FromResult(CudaReleaseJson); });
        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64");
        Assert.True(status.Ok);
        Assert.Equal("b999", status.Version);
        Assert.Equal(0, fetched); // no release lookup needed
    }

    [Fact]
    public async Task EnsureAsync_ForceUpdatesAnAlreadyInstalledTool()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b1", "backend": "cuda"}""");
        var downloads = 0;
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(CudaReleaseJson),
            downloadFile: (_, dest, _, _) =>
            {
                downloads++;
                using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
                zip.CreateEntry("bin/whisper-cli.exe").Open().Close();
                return Task.FromResult("sha");
            });

        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64", force: true);

        Assert.True(status.Ok);
        Assert.Equal("b520", status.Version);
        Assert.Equal(1, downloads);
    }

    [Fact]
    public async Task EnsureAsync_ReplacesABuildForAnotherBackend()
    {
        using var dir = new TempDir();
        // installed for the cpu backend, but cuda is selected now
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b999", "backend": "cpu"}""");
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(CudaReleaseJson),
            downloadFile: (uri, dest, progress, _) =>
            {
                Assert.Equal("https://example.org/b520.zip", uri.ToString());
                using var zip = ZipFile.Open(dest, ZipArchiveMode.Create);
                zip.CreateEntry("bin/whisper-cli.exe").Open().Close();
                return Task.FromResult("newsha");
            });

        var status = await provisioner.EnsureAsync(Tools.Whisper, "cuda", "windows", "x86_64");

        Assert.True(status.Ok);
        Assert.Equal("b520", status.Version);
        var manifest = File.ReadAllText(Path.Combine(dir.Path, "tools/whisper/manifest.json"));
        Assert.Contains("\"backend\": \"cuda\"", manifest);
    }

    // -- provisioning: source build -------------------------------------------------

    /// <summary>Records runner calls; emulates cmake configure/build producing a <c>bin/</c> output.</summary>
    private sealed class CMakeCalls
    {
        public sealed record Call(string[] Command, IDictionary<string, string>? Environment);

        public List<Call> Items { get; } = [];

        public CMakeCalls(bool produceBinary = true)
        {
            ProduceBinary = produceBinary;
        }

        public bool ProduceBinary { get; }

        public (int, string) Run(string[] command, IDictionary<string, string>? environment)
        {
            Items.Add(new Call(command, environment));
            if (command.Length >= 2 && command[1] == "-S")
            {
                Directory.CreateDirectory(command[4]); // -B build
                return (0, "ok");
            }

            // cmake --build <build> --target <targets> -j
            var bin = Path.Combine(command[2], "bin");
            Directory.CreateDirectory(Path.Combine(bin, "lib"));
            if (ProduceBinary)
            {
                File.WriteAllText(Path.Combine(bin, "main.exe"), "binary");
                File.WriteAllText(Path.Combine(bin, "main.pdb"), "symbols");
                File.WriteAllText(Path.Combine(bin, "lib", "ggml.dll"), "dll");
                if (command.Contains("llama-server"))
                {
                    File.WriteAllText(Path.Combine(bin, "llama-server.exe"), "server");
                }
            }
            else
            {
                File.WriteAllText(Path.Combine(bin, "something.dll"), "dll");
            }

            return (0, "ok");
        }
    }

    /// <summary>A toolchain standing in for the self-provisioned one.</summary>
    private static ToolchainResult FakeToolchain(string area, VulkanToolchain? vulkan = null, params string[] runtimeDlls)
    {
        var cmake = Path.Combine(area, "cmake.exe");
        File.WriteAllBytes(cmake, [0x00]);
        var gccDir = Path.Combine(area, "gcc");
        Directory.CreateDirectory(gccDir);
        var ninjaDir = Path.Combine(area, "ninja");
        Directory.CreateDirectory(ninjaDir);
        var dlls = runtimeDlls
            .Select(name => Path.Combine(area, name))
            .ToList();
        foreach (var dll in dlls)
        {
            File.WriteAllBytes(dll, [0x00]);
        }

        return new ToolchainResult(
            cmake, gccDir, ninjaDir, dlls, vulkan,
            new Dictionary<string, string>
            {
                ["PATH"] = string.Join(Path.PathSeparator, gccDir, ninjaDir),
            });
    }

    /// <summary>Download seam writing a real source tarball (<c>&lt;repo&gt;-&lt;tag&gt;/</c> layout).</summary>
    private static Provisioner.DownloadFile FakeTarballDownload(string repoName, string tag) =>
        (uri, dest, _, _) =>
        {
            Assert.Equal($"https://codeload.github.com/ggerganov/{repoName}/tar.gz/refs/tags/{tag}", uri.ToString());
            Tarball.Create(dest, $"{repoName}-{tag}", ("CMakeLists.txt", "cmake"));
            return Task.FromResult("deadbeef");
        };

    private static string NoAssetReleaseJson(string tag = "b510") =>
        $$"""{"tag_name": "{{tag}}", "draft": false, "assets": [{"name": "README.md", "browser_download_url": "https://example.org/readme", "size": 1}]}""";

    [Fact]
    public async Task EnsureAsync_BuildsFromSourceWhenNoPrebuiltAsset()
    {
        using var dir = new TempDir();
        using var area = new TempDir("area");
        var buildArea = new TempDir("build");
        var toolchain = FakeToolchain(area.Path, runtimeDlls: ["libstdc++-6.dll"]);
        var calls = new CMakeCalls();
        var milestones = new List<string>();
        // leftovers from an interrupted build must be cleaned up
        var staleClone = Path.Combine(buildArea.Path, "llama.cpp");
        Directory.CreateDirectory(staleClone);
        File.WriteAllText(Path.Combine(staleClone, "stale.txt"), "old");
        // a leftover checkout leaves read-only files behind; the cleanup must remove them
        var stalePack = Path.Combine(staleClone, ".git/objects/pack/pack-abc123.idx");
        Directory.CreateDirectory(Path.GetDirectoryName(stalePack)!);
        File.WriteAllText(stalePack, "pack");
        File.SetAttributes(stalePack, FileAttributes.ReadOnly);
        dir.CreateFile("tools/llama/stale.txt", "old");

        var provisioner = new Provisioner(
            dir.Path,
            buildArea: buildArea.Path,
            fetchJson: FakeFetch(NoAssetReleaseJson()),
            downloadFile: FakeTarballDownload("llama.cpp", "b510"),
            runner: (cmd, env, _) => calls.Run(cmd, env),
            milestone: milestones.Add,
            toolchain: _ => Task.FromResult(toolchain));
        var status = await provisioner.EnsureAsync(Tools.Llama, "cuda", "windows", "riscv64");
        Assert.True(status.Ok);
        Assert.Equal("src-b510", status.Version);
        Assert.Equal("tools/llama/main.exe", status.Path);

        // the binary's folder was copied as the tool dir, symbols dropped, subdirectories kept
        Assert.True(File.Exists(Path.Combine(dir.Path, "tools/llama/main.exe")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "tools/llama/main.pdb")));
        Assert.True(File.Exists(Path.Combine(dir.Path, "tools/llama/lib/ggml.dll")));
        // the toolchain runtime DLLs ship next to the binary
        Assert.True(File.Exists(Path.Combine(dir.Path, "tools/llama/libstdc++-6.dll")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "tools/llama/stale.txt")));
        Assert.False(File.Exists(stalePack));
        var manifest = File.ReadAllText(Path.Combine(dir.Path, "tools/llama/manifest.json"));
        Assert.Contains("\"source\": \"build:cuda\"", manifest);
        Assert.Contains("\"sha256\": null", manifest);

        // no git involved; configure (Ninja generator, CUDA flag) then build,
        // both run with the toolchain environment
        Assert.All(calls.Items, c => Assert.NotEqual("git", c.Command[0]));
        Assert.Equal(2, calls.Items.Count);
        var configure = calls.Items[0].Command;
        Assert.Equal(toolchain.Cmake, configure[0]);
        Assert.Equal("-S", configure[1]);
        Assert.Equal("Ninja", configure[Array.IndexOf(configure, "-G") + 1]);
        Assert.Contains("-DGGML_CUDA=ON", configure);
        Assert.All(calls.Items, c => Assert.Equal(toolchain.Environment, c.Environment));

        Assert.Contains("preparing build toolchain for llama", string.Join("\n", milestones));
        Assert.Contains("downloading ggerganov/llama.cpp source (b510)", string.Join("\n", milestones));
        Assert.Contains("configuring llama (cuda)", string.Join("\n", milestones));
        Assert.Contains("building llama (this can take a while)", string.Join("\n", milestones));
        Assert.Contains("llama b510 built from source.", string.Join("\n", milestones));
    }

    [Fact]
    public async Task EnsureAsync_BuildsTheLlamaServerFromSourceNextToTheCli()
    {
        using var dir = new TempDir();
        using var area = new TempDir("area");
        var toolchain = FakeToolchain(area.Path);
        var calls = new CMakeCalls();

        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(NoAssetReleaseJson()),
            downloadFile: FakeTarballDownload("llama.cpp", "b510"),
            runner: (cmd, env, _) => calls.Run(cmd, env),
            milestone: _ => { },
            toolchain: _ => Task.FromResult(toolchain));

        var status = await provisioner.EnsureAsync(Tools.Llama, "cpu", "windows", "x86_64");

        Assert.True(status.Ok);
        // the build compiles the server Transcribe 2 runs through as well
        var build = calls.Items[1].Command;
        Assert.Equal(["--target", "llama-cli", "llama-server", "-j"], build[3..]);
        // and it ships in the tool directory, where the Transcribe 2 engine looks for it
        var server = Transcribe2.LlamaServerPath(Path.Combine(dir.Path, "tools", "llama"));
        Assert.Equal(Path.Combine(dir.Path, "tools", "llama", "llama-server.exe"), server);
        Assert.True(File.Exists(server));
    }

    [Theory]
    [InlineData("vulkan", "-DGGML_VULKAN=ON")]
    [InlineData("cpu", null)]
    public async Task EnsureAsync_SourceConfigureFlagsPerBackend(string backend, string? expectedFlag)
    {
        using var dir = new TempDir();
        using var area = new TempDir("area");
        VulkanToolchain? vulkan = null;
        if (backend == "vulkan")
        {
            using var vk = new TempDir("vk");
            vulkan = new VulkanToolchain(
                IncludeDir: Path.Combine(vk.Path, "include"),
                Library: vk.CreateFile("vulkan-1.lib"),
                Glslc: vk.CreateFile("glslc.exe"),
                LoaderDll: vk.CreateFile("vulkan-1.dll"),
                SpirvConfigDir: Path.Combine(vk.Path, "spirv-cmake"));
        }

        var calls = new CMakeCalls();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(NoAssetReleaseJson()),
            downloadFile: FakeTarballDownload("llama.cpp", "b510"),
            runner: (cmd, env, _) => calls.Run(cmd, env),
            toolchain: _ => Task.FromResult(FakeToolchain(area.Path, vulkan)));
        var status = await provisioner.EnsureAsync(Tools.Llama, backend, "windows", "riscv64");
        Assert.True(status.Ok);
        var configure = calls.Items[0].Command;
        Assert.Equal(expectedFlag, configure.FirstOrDefault(a => a.StartsWith("-DGGML_", StringComparison.Ordinal)));
        if (vulkan is not null)
        {
            Assert.Contains($"-DVulkan_INCLUDE_DIR={vulkan.IncludeDir}", configure);
            Assert.Contains($"-DVulkan_LIBRARY={vulkan.Library}", configure);
            Assert.Contains($"-DVulkan_GLSLC_EXECUTABLE={vulkan.Glslc}", configure);
            Assert.Contains($"-DSPIRV-Headers_DIR={vulkan.SpirvConfigDir}", configure);
        }
    }

    [Fact]
    public async Task EnsureAsync_SourceToolchainFailureSurfaces()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(NoAssetReleaseJson()),
            milestone: milestones.Add,
            toolchain: _ => throw new ProvisionException("toolchain boom"));
        var status = await provisioner.EnsureAsync(Tools.Llama, "cuda", "windows", "riscv64");
        Assert.False(status.Ok);
        Assert.Equal("toolchain boom", status.Detail);
        Assert.Contains(milestones, m => m.StartsWith("ERROR llama: toolchain boom", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureAsync_SourceTarballDownloadFailureSurfaces()
    {
        using var dir = new TempDir();
        using var area = new TempDir("area");
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(NoAssetReleaseJson()),
            downloadFile: (_, _, _, _) => throw new HttpRequestException("offline"),
            toolchain: _ => Task.FromResult(FakeToolchain(area.Path)));
        var status = await provisioner.EnsureAsync(Tools.Llama, "cuda", "windows", "riscv64");
        Assert.False(status.Ok);
        Assert.Contains("could not download ggerganov/llama.cpp source (b510): offline", status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_BuildFailureSurfacesTruncatedTail()
    {
        using var dir = new TempDir();
        using var area = new TempDir("area");
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
            cmd.Length >= 2 && cmd[1] == "-S" ? (0, "ok") : (1, new string('x', 600)));
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(NoAssetReleaseJson()),
            downloadFile: FakeTarballDownload("llama.cpp", "b510"),
            runner: runner,
            toolchain: _ => Task.FromResult(FakeToolchain(area.Path)));
        var status = await provisioner.EnsureAsync(Tools.Llama, "cpu", "windows", "riscv64");
        Assert.False(status.Ok);
        Assert.StartsWith("build failed: ", status.Detail);
        Assert.Equal(500, status.Detail.Length - "build failed: ".Length);
    }

    [Fact]
    public async Task EnsureAsync_CMakeConfigureFailureSurfacesShortOutput()
    {
        using var dir = new TempDir();
        using var area = new TempDir("area");
        var runner = (SystemDetector.Runner)((cmd, _, _) => cmd.Length >= 2 && cmd[1] == "-S"
            ? (1, "short cmake error") // under the 500-char truncation threshold
            : (0, "ok"));
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(NoAssetReleaseJson()),
            downloadFile: FakeTarballDownload("llama.cpp", "b510"),
            runner: runner,
            toolchain: _ => Task.FromResult(FakeToolchain(area.Path)));
        var status = await provisioner.EnsureAsync(Tools.Llama, "cpu", "windows", "riscv64");
        Assert.False(status.Ok);
        Assert.Equal("cmake configure failed: short cmake error", status.Detail);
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
        using var area = new TempDir("area");
        var calls = new CMakeCalls(produceBinary: false);
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: FakeFetch(NoAssetReleaseJson()),
            downloadFile: FakeTarballDownload("llama.cpp", "b510"),
            runner: (cmd, env, _) => calls.Run(cmd, env),
            toolchain: _ => Task.FromResult(FakeToolchain(area.Path)));
        var status = await provisioner.EnsureAsync(Tools.Llama, "cpu", "windows", "riscv64");
        Assert.False(status.Ok);
        Assert.Contains("not found in build output", status.Detail);
    }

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
    public void ExtractArchive_ZipWithDirectoryEntriesExtracts()
    {
        using var dir = new TempDir();
        var archive = Path.Combine(dir.Path, "x.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            // explicit directory entries, as the Khronos release zips ship them
            zip.CreateEntry("include/glslang/Include/").Open().Close();
            zip.CreateEntryFromFile(dir.CreateFile("file.h", "ok"), "include/glslang/Include/file.h");
        }

        Provisioner.ExtractArchive(archive, dir.Path);
        Assert.True(File.Exists(Path.Combine(dir.Path, "include", "glslang", "Include", "file.h")));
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
    public void FindBinary_PrefersTheFirstListedNameOverLaterOnes()
    {
        using var dir = new TempDir();
        // whisper.cpp ships the deprecated "main" stub next to "whisper-cli";
        // "main.exe" sorts first, so a plain directory walk would pick the stub
        var preferred = dir.CreateFile("whisper-cli.exe");
        var stub = dir.CreateFile("main.exe");
        Assert.Equal(preferred, Provisioner.FindBinary(dir.Path, ["whisper-cli", "main"]));
        Assert.Equal(stub, Provisioner.FindBinary(dir.Path, ["main", "whisper-cli"]));
        Assert.Equal(stub, Provisioner.FindBinary(dir.Path, ["main", "main", "whisper-cli"])); // duplicates
    }

    [Fact]
    public void FindBinary_FallsBackToLaterNamesInSubdirectories()
    {
        using var dir = new TempDir();
        var stub = dir.CreateFile("main.exe");
        var nested = dir.CreateFile(Path.Combine("build", "whisper-cli.exe"));
        Assert.Equal(nested, Provisioner.FindBinary(dir.Path, ["whisper-cli", "main"]));
        Assert.Equal(stub, Provisioner.FindBinary(dir.Path, ["main"]));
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

    // -- resume decisions -----------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.PartialContent, Provisioner.ResumeDecision.Append)]
    [InlineData(HttpStatusCode.OK, Provisioner.ResumeDecision.Restart)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, Provisioner.ResumeDecision.Retry)]
    [InlineData(HttpStatusCode.NotFound, Provisioner.ResumeDecision.Fail)]
    [InlineData(HttpStatusCode.InternalServerError, Provisioner.ResumeDecision.Fail)]
    public void DecideResume_MapsStatusToDecision(HttpStatusCode status, Provisioner.ResumeDecision expected)
    {
        Assert.Equal(expected, Provisioner.DecideResume(status));
    }

    private static HttpResponseMessage PartialResponse(long from, long to, long length, params byte[] body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(body),
        };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, length);
        return response;
    }

    [Fact]
    public void ValidateResumeResponse_AllowsOtherStatusesAndAMatchingRange()
    {
        using var ok = new HttpResponseMessage(HttpStatusCode.OK);
        Provisioner.ValidateResumeResponse(ok, resumed: false, existing: 0); // no partial response to validate

        using var partial = PartialResponse(from: 2, to: 3, length: 4, 1, 2);
        Provisioner.ValidateResumeResponse(partial, resumed: true, existing: 2);
        partial.Content.Headers.ContentLength = null; // chunked response: no body-length consistency check
        Assert.Null(Record.Exception(() => Provisioner.ValidateResumeResponse(partial, resumed: true, existing: 2)));
    }

    [Fact]
    public void ValidateResumeResponse_RejectsAnUnsolicitedPartialResponse()
    {
        using var response = PartialResponse(from: 0, to: 1, length: 4, 1, 2);

        var exc = Assert.Throws<HttpRequestException>(() =>
            Provisioner.ValidateResumeResponse(response, resumed: false, existing: 0));

        Assert.Contains("without requesting a range", exc.Message);
    }

    [Fact]
    public void ValidateResumeResponse_RejectsMissingRangeMetadata()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent([1, 2]),
        };

        var exc = Assert.Throws<HttpRequestException>(() =>
            Provisioner.ValidateResumeResponse(response, resumed: true, existing: 2));

        Assert.Contains("invalid resume offset; expected 2", exc.Message);
    }

    [Fact]
    public void ValidateResumeResponse_RejectsAWrongResumeOffset()
    {
        using var response = PartialResponse(from: 4, to: 5, length: 6, 1, 2);

        var exc = Assert.Throws<HttpRequestException>(() =>
            Provisioner.ValidateResumeResponse(response, resumed: true, existing: 2));

        Assert.Contains("invalid resume offset; expected 2", exc.Message);
    }

    [Fact]
    public void ValidateResumeResponse_RejectsInconsistentRangeAndBodyLengths()
    {
        using var response = PartialResponse(from: 2, to: 3, length: 6, 1);

        var exc = Assert.Throws<HttpRequestException>(() =>
            Provisioner.ValidateResumeResponse(response, resumed: true, existing: 2));

        Assert.Contains("Content-Range and Content-Length disagree", exc.Message);
    }

    [Fact]
    public async Task AppendAsync_WhenARangeIsIgnoredTruncatesInsteadOfAppending()
    {
        using var dir = new TempDir();
        var dest = dir.CreateFile("model.part", "old partial bytes");
        using var response = new HttpResponseMessage
        {
            Content = new ByteArrayContent([1, 2, 3]),
        };
        using var digest = SHA256.Create();
        var updates = new List<(long Done, long? Total)>();

        await Provisioner.AppendAsync(
            response, dest, digest, existing: 0,
            (done, total) => updates.Add((done, total)), TestContext.Current.CancellationToken);

        Assert.Equal([1, 2, 3], File.ReadAllBytes(dest));
        Assert.Equal([(0L, (long?)3), (3L, 3L)], updates);
    }

    [Fact]
    public async Task AppendAsync_AppendsAResumedBodyWhenTheTotalIsUnknown()
    {
        using var dir = new TempDir();
        var dest = dir.CreateFile("model.part");
        File.WriteAllBytes(dest, [1, 2]);
        using var response = new HttpResponseMessage
        {
            Content = new ByteArrayContent([3, 4]),
        };
        response.Content.Headers.ContentLength = null;
        using var digest = SHA256.Create();
        var updates = new List<(long Done, long? Total)>();

        await Provisioner.AppendAsync(
            response, dest, digest, existing: 2,
            (done, total) => updates.Add((done, total)), TestContext.Current.CancellationToken);

        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(dest));
        Assert.Equal(2, updates.Count);
        Assert.Equal((2L, (long?)null), updates[0]);
        Assert.Equal((4L, (long?)null), updates[1]);
    }

    [Fact]
    public async Task AppendAsync_UsesTheInclusiveRangeEndWhenNoBodyLengthIsKnown()
    {
        using var dir = new TempDir();
        var dest = dir.CreateFile("model.part");
        File.WriteAllBytes(dest, [1]);
        using var response = new HttpResponseMessage
        {
            Content = new ByteArrayContent([2]),
        };
        response.Content.Headers.ContentLength = null;
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from: 1, to: 1); // bytes 1-1/*
        using var digest = SHA256.Create();

        await Provisioner.AppendAsync(
            response, dest, digest, existing: 1, progress: null, TestContext.Current.CancellationToken);

        Assert.Equal([1, 2], File.ReadAllBytes(dest));
    }

    [Fact]
    public async Task AppendAsync_AShortBodyIsAnErrorAndKeepsThePartialFile()
    {
        using var dir = new TempDir();
        var dest = dir.CreateFile("model.part");
        File.WriteAllBytes(dest, [1]);
        using var response = new HttpResponseMessage
        {
            Content = new ByteArrayContent([2]),
        };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from: 1, to: 1, length: 3);
        using var digest = SHA256.Create();

        var exc = await Assert.ThrowsAsync<HttpRequestException>(() => Provisioner.AppendAsync(
            response, dest, digest, existing: 1, progress: null, TestContext.Current.CancellationToken));

        Assert.Contains("download ended after 2 bytes", exc.Message);
        Assert.Contains("announced 3", exc.Message);
        Assert.Equal([1, 2], File.ReadAllBytes(dest));
    }

    // -- percent --------------------------------------------------------------

    [Fact]
    public void Percent_NullTotalIsNull()
    {
        Assert.Null(Provisioner.Percent(50, null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Percent_NonPositiveTotalIsNull(long total)
    {
        Assert.Null(Provisioner.Percent(50, total));
    }

    [Fact]
    public void Percent_NonPositiveDoneIsZero()
    {
        Assert.Equal(0, Provisioner.Percent(0, 100));
        Assert.Equal(0, Provisioner.Percent(-5, 100));
    }

    [Fact]
    public void Percent_DoneAtOrPastTotalIsHundred()
    {
        Assert.Equal(100, Provisioner.Percent(100, 100));
        Assert.Equal(100, Provisioner.Percent(150, 100));
    }

    [Theory]
    [InlineData(25, 100, 25)]
    [InlineData(1, 3, 33)]
    [InlineData(2, 3, 66)]
    [InlineData(50, 200, 25)]
    public void Percent_MidValueIsIntegerPercent(long done, long total, int expected)
    {
        Assert.Equal(expected, Provisioner.Percent(done, total));
    }
}
