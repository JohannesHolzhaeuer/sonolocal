using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class SetupServiceTests
{
    private static SystemInfo Machine(bool gpu = false, bool vulkan = false, long ramGb = 16) =>
        new("windows", "x86_64", 8, ramGb * 1024 * 1024 * 1024,
            gpu ? [new Gpu("NVIDIA T4000", 8L << 30, "551")] : [],
            VulkanAvailable: vulkan);

    [Fact]
    public void Ctor_DefaultsToAppDataBaseDir()
    {
        Assert.Equal(AppPaths.BaseDir, new SetupService().BaseDir);
        Assert.Equal(@"C:\custom", new SetupService(@"C:\custom").BaseDir);
    }

    [Fact]
    public void DetectSystem_UsesInjectedRunner()
    {
        var system = SetupService.DetectSystem((_, _, _) => (1, ""));
        Assert.Equal("windows", system.OsName);
        Assert.False(system.HasGpu);
    }

    [Theory]
    [InlineData(true, false, null, "cuda")]
    [InlineData(false, true, null, "vulkan")]
    [InlineData(false, false, null, "cpu")]
    [InlineData(true, false, "cpu", "cpu")]
    [InlineData(false, false, "cuda", "cuda")]
    public void PickBackend(bool gpu, bool vulkan, string? override_, string expected)
    {
        Assert.Equal(expected, SetupService.PickBackend(Machine(gpu, vulkan), override_));
    }

    [Fact]
    public void PickToolBackend_WhisperNeverGetsSycl()
    {
        var intel = new SystemInfo("windows", "x86_64", 8, 16L << 30, [], VulkanAvailable: false, IntelGpu: "Intel Arc");
        Assert.Equal("cpu", SetupService.PickToolBackend(intel, "whisper"));
    }

    [Fact]
    public void PickToolBackend_LlamaGetsSyclOnIntel()
    {
        var intel = new SystemInfo("windows", "x86_64", 8, 16L << 30, [], VulkanAvailable: false, IntelGpu: "Intel Arc");
        Assert.Equal("sycl", SetupService.PickToolBackend(intel, "llama"));
        Assert.Equal("vulkan", SetupService.PickToolBackend(intel, "llama", "vulkan"));
        Assert.Throws<ArgumentException>(() => SetupService.PickToolBackend(intel, "llama", "metal"));
    }

    [Fact]
    public void PickToolBackend_NvidiaWinsOverIntel()
    {
        var both = new SystemInfo("windows", "x86_64", 8, 16L << 30,
            [new Gpu("NVIDIA T4000", 8L << 30, "551")], VulkanAvailable: false, IntelGpu: "Intel Arc");
        Assert.Equal("cuda", SetupService.PickToolBackend(both, "whisper"));
        Assert.Equal("cuda", SetupService.PickToolBackend(both, "llama"));
    }

    [Fact]
    public void RecommendModels_DelegatesToCatalog()
    {
        var recommendation = SetupService.RecommendModels(Machine(ramGb: 24), "cpu");
        Assert.Equal("large-v3", recommendation.Whisper.Name);
        Assert.Equal("Qwen4 35B-A3B IQ2_XS", recommendation.Llama.Name);
    }

    [Fact]
    public void IsConfigured_FalseOnFreshBaseDir()
    {
        using var dir = new TempDir();
        Assert.False(new SetupService(dir.Path).IsConfigured());
    }

    [Fact]
    public void IsConfigured_RequiresRecordingsDirAndCompleteTools()
    {
        using var dir = new TempDir();
        var service = new SetupService(dir.Path);

        // recordings dir alone is not enough
        var recordingsDir = Path.Combine(dir.Path, "recordings");
        Directory.CreateDirectory(recordingsDir);
        AppState.SaveRecordingsDir(recordingsDir, dir.Path);
        Assert.False(service.IsConfigured());

        // ... and tools alone are not enough
        var provisioner = new Provisioner(dir.Path);
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "1", "backend": "cpu"}""");
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "2", "backend": "cpu"}""");
        provisioner.RecordEnvironment("cpu",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "1"),
            new ToolStatus(Tools.Llama, true, Path: "tools/llama/bin/llama-cli.exe", Version: "2"),
        ]);
        Assert.True(service.EnvironmentReady());
        // (recordings dir was saved above, so now it is fully configured)
        Assert.True(service.IsConfigured());
    }

    // -- workbench readiness ---------------------------------------------------------

    /// <summary>A base dir where the environment is fully configured (whisper + llama + recordings dir).</summary>
    private static SetupService ConfiguredService(TempDir dir)
    {
        var service = new SetupService(dir.Path);
        var recordingsDir = Path.Combine(dir.Path, "recordings");
        Directory.CreateDirectory(recordingsDir);
        AppState.SaveRecordingsDir(recordingsDir, dir.Path);
        var provisioner = new Provisioner(dir.Path);
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "1", "backend": "cpu"}""");
        dir.CreateFile("tools/llama/bin/llama-cli.exe");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "2", "backend": "cpu"}""");
        provisioner.RecordEnvironment("cpu",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "1"),
            new ToolStatus(Tools.Llama, true, Path: "tools/llama/bin/llama-cli.exe", Version: "2"),
        ]);
        return service;
    }

    [Fact]
    public void WorkbenchReady_FalseWhileTheEnvironmentIsIncomplete()
    {
        using var dir = new TempDir();
        var service = new SetupService(dir.Path);
        Assert.False(service.IsConfigured());
        Assert.False(service.WorkbenchReady());
    }

    [Fact]
    public void WorkbenchReady_TrueWithLocalModelsAndARecordingsDirectory()
    {
        using var dir = new TempDir();
        var service = ConfiguredService(dir);
        Assert.True(service.WorkbenchReady());
    }

    [Fact]
    public async Task EnsureToolsAsync_InstallsBothToolsWithMilestones()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var service = new SetupService(dir.Path);
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: _ => Task.FromResult(ReleaseJson),
            downloadFile: (uri, dest, progress, _) =>
            {
                using var zip = System.IO.Compression.ZipFile.Open(dest, System.IO.Compression.ZipArchiveMode.Create);
                zip.CreateEntry("bin/main.exe").Open().Close();
                zip.CreateEntry("bin/whisper-cli.exe").Open().Close();
                return Task.FromResult("sha");
            });
        var statuses = await service.EnsureToolsAsync(
            new Dictionary<string, string> { ["whisper"] = "cpu", ["llama"] = "cpu" },
            Machine(), milestone: milestones.Add, provisioner: provisioner);

        Assert.Equal(Tools.All.Count, statuses.Count);
        Assert.All(statuses, s => Assert.True(s.Ok));
        Assert.Contains("checking whisper (cpu) ...", milestones);
        Assert.Contains("checking llama (cpu) ...", milestones);
    }

    private const string CpuAndCudaReleaseJson = """
        [
          {"tag_name": "b520", "draft": false, "assets": [
             {"name": "whisper-bin-win-cpu-x64.zip", "browser_download_url": "https://example.org/w-cpu.zip", "size": 1000},
             {"name": "whisper-bin-win-cuda-x64.zip", "browser_download_url": "https://example.org/w-cuda.zip", "size": 1000},
             {"name": "llama-b520-bin-win-cpu-x64.zip", "browser_download_url": "https://example.org/l-cpu.zip", "size": 1000},
             {"name": "llama-b520-bin-win-cuda-x64.zip", "browser_download_url": "https://example.org/l-cuda.zip", "size": 1000}
          ]}
        ]
        """;

    [Fact]
    public async Task EnsureToolsAsync_InstallsEachToolForItsOwnBackend()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: _ => Task.FromResult(CpuAndCudaReleaseJson),
            downloadFile: (uri, dest, progress, _) =>
            {
                using var zip = System.IO.Compression.ZipFile.Open(dest, System.IO.Compression.ZipArchiveMode.Create);
                zip.CreateEntry("bin/main.exe").Open().Close();
                zip.CreateEntry("bin/whisper-cli.exe").Open().Close();
                zip.CreateEntry("llama-cli.exe").Open().Close();
                return Task.FromResult("sha");
            },
            milestone: milestones.Add);
        var service = new SetupService(dir.Path);
        await service.EnsureToolsAsync(
            new Dictionary<string, string> { ["whisper"] = "cpu", ["llama"] = "cuda" },
            Machine(), milestone: milestones.Add, provisioner: provisioner);

        Assert.Contains("checking whisper (cpu) ...", milestones);
        Assert.Contains("checking llama (cuda) ...", milestones);
        Assert.Contains(
            "\"backend\": \"cpu\"", File.ReadAllText(Path.Combine(dir.Path, "tools/whisper/manifest.json")));
        Assert.Contains(
            "\"backend\": \"cuda\"", File.ReadAllText(Path.Combine(dir.Path, "tools/llama/manifest.json")));
    }

    [Theory]
    [InlineData("whisper", "https://example.org/w-cpu.zip")]
    [InlineData("llama", "https://example.org/l-cpu.zip")]
    public async Task EnsureToolsAsync_ForcesOnlyRequestedUpdates(string tool, string expectedUrl)
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b1", "backend": "cpu"}""");
        dir.CreateFile("tools/llama/llama-cli.exe");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "b1", "backend": "cpu"}""");
        var urls = new List<Uri>();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: _ => Task.FromResult(CpuAndCudaReleaseJson),
            downloadFile: (uri, dest, _, _) =>
            {
                urls.Add(uri);
                using var zip = System.IO.Compression.ZipFile.Open(dest, System.IO.Compression.ZipArchiveMode.Create);
                zip.CreateEntry("whisper-cli.exe").Open().Close();
                zip.CreateEntry("llama-cli.exe").Open().Close();
                return Task.FromResult("sha");
            });
        var service = new SetupService(dir.Path);

        var statuses = await service.EnsureToolsAsync(
            new Dictionary<string, string> { ["whisper"] = "cpu", ["llama"] = "cpu" },
            Machine(), provisioner: provisioner, forceToolUpdates: [tool]);

        Assert.All(statuses, s => Assert.True(s.Ok));
        Assert.Equal(expectedUrl, Assert.Single(urls).ToString());
        Assert.Equal(tool == "whisper" ? "b520" : "b1", statuses.Single(s => s.Spec.Name == "whisper").Version);
        Assert.Equal(tool == "llama" ? "b520" : "b1", statuses.Single(s => s.Spec.Name == "llama").Version);
    }

    [Fact]
    public async Task EnsureToolAsync_InstallsOnlyTheNamedTool()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: _ => Task.FromResult(CpuAndCudaReleaseJson),
            downloadFile: (uri, dest, _, _) =>
            {
                using var zip = System.IO.Compression.ZipFile.Open(dest, System.IO.Compression.ZipArchiveMode.Create);
                zip.CreateEntry("whisper-cli.exe").Open().Close();
                zip.CreateEntry("llama-cli.exe").Open().Close();
                return Task.FromResult("sha");
            },
            milestone: milestones.Add);
        var service = new SetupService(dir.Path);

        var status = await service.EnsureToolAsync("llama", "cuda", Machine(), milestone: milestones.Add, provisioner: provisioner);

        Assert.Equal("llama", status.Spec.Name);
        Assert.True(status.Ok);
        Assert.Equal("b520", status.Version);
        Assert.Contains("checking llama (cuda) ...", milestones);
        Assert.DoesNotContain(milestones, m => m.Contains("whisper"));
        Assert.False(File.Exists(Path.Combine(dir.Path, "tools/whisper/manifest.json")));
        Assert.Contains(
            "\"backend\": \"cuda\"", File.ReadAllText(Path.Combine(dir.Path, "tools/llama/manifest.json")));
    }

    [Fact]
    public async Task EnsureToolAsync_ForcesTheNamedToolsUpdate()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/bin/whisper-cli.exe");
        dir.CreateFile("tools/whisper/manifest.json", """{"version": "b1", "backend": "cpu"}""");
        var urls = new List<Uri>();
        var provisioner = new Provisioner(
            dir.Path,
            buildArea: new TempDir("build").Path,
            fetchJson: _ => Task.FromResult(CpuAndCudaReleaseJson),
            downloadFile: (uri, dest, _, _) =>
            {
                urls.Add(uri);
                using var zip = System.IO.Compression.ZipFile.Open(dest, System.IO.Compression.ZipArchiveMode.Create);
                zip.CreateEntry("whisper-cli.exe").Open().Close();
                return Task.FromResult("sha");
            });
        var service = new SetupService(dir.Path);

        var status = await service.EnsureToolAsync("whisper", "cpu", Machine(), provisioner: provisioner, force: true);

        Assert.True(status.Ok);
        Assert.Equal("b520", status.Version);
        Assert.Equal("https://example.org/w-cpu.zip", Assert.Single(urls).ToString());
    }

    // No injected Provisioner: the default wiring is created, and the already
    // installed tools short-circuit before any network access.
    [Fact]
    public async Task EnsureToolsAsync_WithoutInjectedProvisioner_UsesDefaultWiring()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/manifest.json", "{\"version\": \"1\"}");
        dir.CreateFile("tools/whisper/main.exe");
        dir.CreateFile("tools/llama/manifest.json", "{\"version\": \"2\"}");
        dir.CreateFile("tools/llama/main.exe");
        var service = new SetupService(dir.Path);
        var statuses = await service.EnsureToolsAsync(new Dictionary<string, string>(), Machine());
        Assert.All(statuses, s => Assert.True(s.Ok));
    }

    [Fact]
    public async Task EnsureToolAsync_WithoutInjectedProvisioner_UsesDefaultWiring()
    {
        using var dir = new TempDir();
        dir.CreateFile("tools/whisper/manifest.json", "{\"version\": \"1\"}");
        dir.CreateFile("tools/whisper/main.exe");
        var service = new SetupService(dir.Path);

        var status = await service.EnsureToolAsync("whisper", "cpu", Machine());

        Assert.True(status.Ok);
        Assert.Equal("whisper", status.Spec.Name);
    }

    [Fact]
    public async Task EnsureToolsAsync_DryRunPlansBothTools()
    {
        using var dir = new TempDir();
        var service = new SetupService(dir.Path);
        var provisioner = new Provisioner(dir.Path, fetchJson: _ => Task.FromResult(ReleaseJson));
        var statuses = await service.EnsureToolsAsync(
            new Dictionary<string, string>(), Machine(), dryRun: true, provisioner: provisioner);
        Assert.All(statuses, s =>
        {
            Assert.False(s.Ok);
            Assert.Equal("planned", s.Detail);
            Assert.NotNull(s.Planned);
        });
    }

    [Fact]
    public async Task EnsureToolsAsync_MissingToolYieldsFailedStatus()
    {
        using var dir = new TempDir();
        var service = new SetupService(dir.Path);
        var provisioner = new Provisioner(dir.Path, fetchJson: _ => Task.FromResult("not json"));
        var statuses = await service.EnsureToolsAsync(
            new Dictionary<string, string>(), Machine(), provisioner: provisioner);
        Assert.All(statuses, s =>
        {
            Assert.False(s.Ok);
            Assert.Contains("unexpected releases payload", s.Detail);
        });
    }

    [Fact]
    public void RecordEnvironment_PersistsState()
    {
        using var dir = new TempDir();
        var service = new SetupService(dir.Path);
        var document = service.RecordEnvironment("vulkan",
        [
            new ToolStatus(Tools.Whisper, true, Path: "tools/whisper/bin/whisper-cli.exe", Version: "b1"),
        ]);
        Assert.Equal("vulkan", (string)document["backend"]!);
        Assert.True(File.Exists(EnvironmentState.StateFile(dir.Path)));
    }

    private const string ReleaseJson = """
        [
          {"tag_name": "b520", "draft": false, "assets": [
             {"name": "whisper-bin-win-cpu-x64.zip", "browser_download_url": "https://example.org/w.zip", "size": 1000},
             {"name": "llama-b520-bin-win-cpu-x64.zip", "browser_download_url": "https://example.org/l.zip", "size": 2000}
          ]}
        ]
        """;
}
