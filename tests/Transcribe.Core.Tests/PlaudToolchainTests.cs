using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class PlaudToolchainTests
{
    private const string BluerFile = "crates/plaud-transport-ble/src/bootstrap/bluer_peripheral.rs";

    private const string OriginalBluer = """
        use bluer::{adv::Advertisement, gatt::local::Application};

        pub async fn run_bluer_bootstrap() {
            todo!()
        }
        """;

    private const string BleManifestFile = "crates/plaud-transport-ble/Cargo.toml";

    private const string GatedMarker = "[target.'cfg(target_os = \"linux\")'.dependencies]";

    private const string BluerDependencyLine = "bluer = { workspace = true, optional = true }";

    private const string OriginalBleManifest = """
        [dependencies]
        btleplug = { workspace = true, optional = true }
        bluer = { workspace = true, optional = true }
        uuid = { workspace = true, optional = true }

        [features]
        btleplug-backend = ["btleplug", "bluer", "uuid", "futures"]
        """;

    private static Provisioner.DownloadFile DefaultDownload() => (uri, dest, _, _) =>
    {
        var text = uri.ToString();
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (text.Contains("rustup-init", StringComparison.Ordinal))
        {
            File.WriteAllBytes(dest, [0x4D, 0x5A]);
        }
        else if (text.Contains("codeload.github.com", StringComparison.Ordinal))
        {
            Tarball.Create(
                dest,
                "plaude-cli-master",
                ("Cargo.toml", "[workspace]"),
                (BluerFile, OriginalBluer),
                (BleManifestFile, OriginalBleManifest));
        }
        else
        {
            throw new HttpRequestException($"unexpected download {uri}");
        }

        return Task.FromResult("deadbeef");
    };

    /// <summary>Emulates rustup-init and cargo: creates the expected outputs when successful.</summary>
    private sealed class FakeRunner
    {
        public List<string[]> Commands { get; } = [];
        public List<int> Timeouts { get; } = [];

        public int RustupExit { get; set; }
        public string RustupOutput { get; set; } = "";
        public bool RustupCreatesCargo { get; set; } = true;

        public int BuildExit { get; set; }
        public string BuildOutput { get; set; } = "";
        public bool BuildCreatesBinary { get; set; } = true;

        public (int, string) Run(string[] command, IDictionary<string, string>? environment, int timeoutMs)
        {
            Commands.Add(command);
            Timeouts.Add(timeoutMs);
            var name = Path.GetFileNameWithoutExtension(command[0]);
            if (name == "rustup-init")
            {
                if (RustupExit == 0 && RustupCreatesCargo && environment is not null)
                {
                    var cargo = Path.Combine(environment["CARGO_HOME"], "bin", "cargo.exe");
                    Directory.CreateDirectory(Path.GetDirectoryName(cargo)!);
                    File.WriteAllText(cargo, "cargo");
                }

                return (RustupExit, RustupOutput);
            }

            if (name == "cargo")
            {
                if (BuildExit == 0 && BuildCreatesBinary)
                {
                    var manifest = command[Array.IndexOf(command, "--manifest-path") + 1];
                    var binary = Path.Combine(Path.GetDirectoryName(manifest)!, "target", "release", "plaude.exe");
                    Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
                    File.WriteAllText(binary, "plaude");
                }

                return (BuildExit, BuildOutput);
            }

            throw new InvalidOperationException($"unexpected command {string.Join(' ', command)}");
        }
    }

    private static (PlaudToolchain Chain, FakeRunner Runner, List<string> Milestones) Create(
        TempDir baseDir, TempDir area,
        Provisioner.DownloadFile? download = null)
    {
        var runner = new FakeRunner();
        var milestones = new List<string>();
        var chain = new PlaudToolchain(baseDir.Path, area.Path, download ?? DefaultDownload(), runner.Run, milestones.Add);
        return (chain, runner, milestones);
    }

    private static void InstallFake(TempDir baseDir)
    {
        var toolDir = Path.Combine(baseDir.Path, "tools", "plaud");
        Directory.CreateDirectory(toolDir);
        File.WriteAllText(Path.Combine(toolDir, "plaude.exe"), "plaude");
        File.WriteAllText(Path.Combine(toolDir, "manifest.json"), """{"tool": "plaud", "version": "master"}""");
    }

    // -- check / find -------------------------------------------------------------

    [Fact]
    public void Check_NotInstalled()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("not installed", status.Detail);
    }

    [Fact]
    public void Check_Installed()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        var status = Create(baseDir, area).Chain.Check();
        Assert.True(status.Ok);
        Assert.Equal("tools/plaud/plaude.exe", status.Path);
        Assert.Equal("master", status.Version);
    }

    [Fact]
    public void Check_UnreadableManifest()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        Directory.CreateDirectory(Path.Combine(baseDir.Path, "tools", "plaud"));
        File.WriteAllText(Path.Combine(baseDir.Path, "tools", "plaud", "manifest.json"), "{broken");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("manifest unreadable", status.Detail);
    }

    [Fact]
    public void Check_BinaryMissing()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var toolDir = Path.Combine(baseDir.Path, "tools", "plaud");
        Directory.CreateDirectory(toolDir);
        File.WriteAllText(Path.Combine(toolDir, "manifest.json"), """{"version": "master"}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("binary missing", status.Detail);
    }

    [Fact]
    public void FindInstalled_FoundOrNull()
    {
        using var baseDir = new TempDir();
        Assert.Null(PlaudToolchain.FindInstalled(baseDir.Path));
        InstallFake(baseDir);
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "plaud", "plaude.exe"), PlaudToolchain.FindInstalled(baseDir.Path));
    }

    [Fact]
    public void Constructor_DefaultsPointAtTheBuildArea()
    {
        using var baseDir = new TempDir();
        var chain = new PlaudToolchain(baseDir.Path);
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "plaud"), chain.ToolDir);
        Assert.EndsWith(Path.Combine("transcribe", "plaud"), chain.BuildArea);
    }

    [Fact]
    public void Check_MissingVersionShowsQuestionMark()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var toolDir = Path.Combine(baseDir.Path, "tools", "plaud");
        Directory.CreateDirectory(toolDir);
        File.WriteAllText(Path.Combine(toolDir, "plaude.exe"), "plaude");
        File.WriteAllText(Path.Combine(toolDir, "manifest.json"), """{"tool": "plaud"}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.True(status.Ok);
        Assert.Equal("?", status.Version);
    }

    [Fact]
    public void RustEnvironment_WhenPathVariableIsNull()
    {
        var original = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", null);
        try
        {
            var env = PlaudToolchain.RustEnvironment("rust");
            Assert.Equal(Path.Combine("rust", "cargo", "bin"), env["PATH"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    [Fact]
    public void RustEnvironment_PointsHomesIntoTheRustDir()
    {
        var original = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", "a;b");
        try
        {
            var env = PlaudToolchain.RustEnvironment("rust");
            Assert.Equal(Path.Combine("rust", "rustup"), env["RUSTUP_HOME"]);
            Assert.Equal(Path.Combine("rust", "cargo"), env["CARGO_HOME"]);
            Assert.StartsWith(Path.Combine("rust", "cargo", "bin") + Path.PathSeparator, env["PATH"]);
            Assert.EndsWith(Path.PathSeparator + "a;b", env["PATH"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    [Fact]
    public void RustEnvironment_WithoutExistingPath()
    {
        var original = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", "");
        try
        {
            var env = PlaudToolchain.RustEnvironment("rust");
            Assert.Equal(Path.Combine("rust", "cargo", "bin"), env["PATH"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    // -- ensure -------------------------------------------------------------------

    [Fact]
    public async Task EnsureAsync_HappyPath_InstallsAndPatches()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, milestones) = Create(baseDir, area);
        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.True(File.Exists(Path.Combine(baseDir.Path, "tools", "plaud", "plaude.exe")));
        Assert.True(File.Exists(Path.Combine(baseDir.Path, "tools", "plaud", "manifest.json")));
        // the bluer file is replaced by the Windows stub
        var patched = Path.Combine(area.Path, "plaud", "plaude-cli-master", BluerFile);
        var stub = File.ReadAllText(patched);
        Assert.Contains("Transcribe stub", stub);
        Assert.DoesNotContain("use bluer::", stub);
        // the bluer dependency is moved behind the Linux-only target gate
        var manifest = Path.Combine(area.Path, "plaud", "plaude-cli-master", BleManifestFile);
        var patchedManifest = File.ReadAllText(manifest);
        Assert.Contains(GatedMarker, patchedManifest);
        Assert.Contains("btleplug-backend = [\"btleplug\", \"bluer\", \"uuid\", \"futures\"]", patchedManifest);
        var markerIndex = patchedManifest.IndexOf(GatedMarker, StringComparison.Ordinal);
        Assert.True(
            patchedManifest.IndexOf(BluerDependencyLine, StringComparison.Ordinal) > markerIndex,
            "the bluer dependency line must sit below the target gate");
        // rustup install and the cargo build ran with the long timeouts
        Assert.Equal(2, runner.Commands.Count);
        Assert.Equal("rustup-init.exe", Path.GetFileName(runner.Commands[0][0]));
        Assert.Equal(PlaudToolchain.RustTimeoutMs, runner.Timeouts[0]);
        Assert.Equal("cargo", Path.GetFileNameWithoutExtension(runner.Commands[1][0]));
        Assert.Equal(PlaudToolchain.BuildTimeoutMs, runner.Timeouts[1]);
        var build = string.Join(' ', runner.Commands[1]);
        Assert.Contains("--no-default-features", build);
        Assert.Contains("-p plaude-cli", build);
        var log = string.Join('\n', milestones);
        Assert.Contains("downloading rustup-init.exe ...", log);
        Assert.Contains("installing the Rust toolchain", log);
        Assert.Contains("downloading plaude source (master) ...", log);
        Assert.Contains("building plaude", log);
        Assert.Contains("plaude installed.", log);
    }

    [Fact]
    public async Task EnsureAsync_IdempotentWhenInstalled()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        var (chain, runner, _) = Create(
            baseDir, area,
            download: (_, _, _, _) => throw new HttpRequestException("must not download"));
        var status = await chain.EnsureAsync();
        Assert.True(status.Ok);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task EnsureAsync_ReusesCachedRustSourceAndBuild()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var rust = Path.Combine(area.Path, "plaud", "rust");
        var cargo = Path.Combine(rust, "cargo", "bin", "cargo.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(cargo)!);
        File.WriteAllText(cargo, "cargo");
        var src = Path.Combine(area.Path, "plaud", "plaude-cli-master");
        var bluer = Path.Combine(src, BluerFile);
        Directory.CreateDirectory(Path.GetDirectoryName(bluer)!);
        File.WriteAllText(bluer, "Transcribe stub (pre-patched)");
        var manifest = Path.Combine(src, BleManifestFile);
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
        File.WriteAllText(manifest, $"{GatedMarker}\n{BluerDependencyLine}\n");
        var binary = Path.Combine(src, "target", "release", "plaude.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
        File.WriteAllText(binary, "plaude");

        var (chain, runner, milestones) = Create(
            baseDir, area,
            download: (_, _, _, _) => throw new HttpRequestException("must not download"));
        var status = await chain.EnsureAsync();
        Assert.True(status.Ok);
        Assert.Empty(runner.Commands);
        Assert.Contains("plaude build found (reusing) ...", milestones);
        Assert.True(File.Exists(Path.Combine(baseDir.Path, "tools", "plaud", "plaude.exe")));
    }

    [Fact]
    public async Task EnsureAsync_RustupDownloadFailure()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _, milestones) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                if (uri.ToString().Contains("rustup-init", StringComparison.Ordinal))
                {
                    throw new HttpRequestException("offline");
                }

                return DefaultDownload()(uri, dest, null, CancellationToken.None);
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("could not download rustup-init.exe: offline", status.Detail);
        Assert.Contains("ERROR plaud:", string.Join('\n', milestones));
    }

    [Theory]
    [InlineData(1, "boom", true, "rustup install failed: boom")]
    [InlineData(0, "", false, "rustup install failed:")]
    public async Task EnsureAsync_RustupFailure(int exit, string output, bool createsCargo, string message)
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, _) = Create(baseDir, area);
        runner.RustupExit = exit;
        runner.RustupOutput = output;
        runner.RustupCreatesCargo = createsCargo;
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains(message, status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_RustupFailureTruncatesLongOutput()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, _) = Create(baseDir, area);
        runner.RustupExit = 1;
        runner.RustupOutput = new string('z', 600);
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.StartsWith("rustup install failed: ...", status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_SourceDirWithoutPatchIsRedownloaded()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        // cached rust toolchain ...
        var cargo = Path.Combine(area.Path, "plaud", "rust", "cargo", "bin", "cargo.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(cargo)!);
        File.WriteAllText(cargo, "cargo");
        // ... and a source dir that lost its patched file (interrupted patch): re-download
        Directory.CreateDirectory(Path.Combine(area.Path, "plaud", "plaude-cli-master"));

        var (chain, runner, milestones) = Create(baseDir, area);
        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        // rustup is skipped (cached cargo); only the cargo build runs
        Assert.Single(runner.Commands);
        Assert.Equal("cargo", Path.GetFileNameWithoutExtension(runner.Commands[0][0]));
        Assert.Contains("downloading plaude source (master) ...", milestones);
    }

    [Fact]
    public async Task EnsureAsync_SourceWithoutBluerGateIsRedownloaded()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var cargo = Path.Combine(area.Path, "plaud", "rust", "cargo", "bin", "cargo.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(cargo)!);
        File.WriteAllText(cargo, "cargo");
        // the stub is in place but the manifest gate is not (an older patch
        // version): the source must be re-fetched and both patches applied
        var src = Path.Combine(area.Path, "plaud", "plaude-cli-master");
        var bluer = Path.Combine(src, BluerFile);
        Directory.CreateDirectory(Path.GetDirectoryName(bluer)!);
        File.WriteAllText(bluer, "Transcribe stub (pre-patched)");

        var (chain, runner, milestones) = Create(baseDir, area);
        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.Single(runner.Commands);
        Assert.Equal("cargo", Path.GetFileNameWithoutExtension(runner.Commands[0][0]));
        Assert.Contains("downloading plaude source (master) ...", milestones);
        var manifest = File.ReadAllText(Path.Combine(src, BleManifestFile));
        Assert.Contains(GatedMarker, manifest);
    }

    [Fact]
    public async Task EnsureAsync_SourceDownloadFailure()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _, _) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                if (uri.ToString().Contains("codeload.github.com", StringComparison.Ordinal))
                {
                    throw new HttpRequestException("offline");
                }

                return DefaultDownload()(uri, dest, null, CancellationToken.None);
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("could not download the plaude source: offline", status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_UnexpectedTarballLayout()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _, _) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                if (uri.ToString().Contains("codeload.github.com", StringComparison.Ordinal))
                {
                    Tarball.CreateFlat(dest, "Cargo.toml", "[workspace]");
                    return Task.FromResult("sha");
                }

                return DefaultDownload()(uri, dest, null, CancellationToken.None);
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("unexpected tarball layout for the plaude source", status.Detail);
    }

    [Theory]
    [InlineData(1, "builderr", true, "the plaude build failed: builderr")]
    [InlineData(0, "", false, "the plaude build failed:")]
    public async Task EnsureAsync_BuildFailure(int exit, string output, bool createsBinary, string message)
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, _) = Create(baseDir, area);
        runner.BuildExit = exit;
        runner.BuildOutput = output;
        runner.BuildCreatesBinary = createsBinary;
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains(message, status.Detail);
    }

    // -- windows patches ----------------------------------------------------------------

    private static void CreateSourceDir(TempDir dir, string bluerContent, string? manifestContent)
    {
        var file = Path.Combine(dir.Path, BluerFile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, bluerContent);
        if (manifestContent is not null)
        {
            var manifest = Path.Combine(dir.Path, BleManifestFile);
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            File.WriteAllText(manifest, manifestContent);
        }
    }

    [Fact]
    public void ApplyWindowsPatches_ReplacesTheOriginals()
    {
        using var dir = new TempDir();
        CreateSourceDir(dir, OriginalBluer, OriginalBleManifest);

        PlaudToolchain.ApplyWindowsPatches(dir.Path);

        var stub = File.ReadAllText(Path.Combine(dir.Path, BluerFile));
        Assert.Contains("Transcribe stub", stub);
        Assert.DoesNotContain("use bluer::", stub);
        var lines = File.ReadAllLines(Path.Combine(dir.Path, BleManifestFile));
        var markerIndex = Array.IndexOf(lines, GatedMarker);
        Assert.True(markerIndex >= 0, "the target gate section is present");
        Assert.Equal(BluerDependencyLine, lines[^1]); // the dependency line moved to the gate section
        Assert.DoesNotContain(lines.Take(markerIndex), line => line.Trim() == BluerDependencyLine);
        Assert.Contains("btleplug = { workspace = true, optional = true }", string.Join('\n', lines));
    }

    [Fact]
    public void ApplyWindowsPatches_AlreadyPatchedIsLeftAlone()
    {
        using var dir = new TempDir();
        var stub = "Transcribe stub (pre-patched)";
        var manifest = $"{GatedMarker}\n{BluerDependencyLine}\n";
        CreateSourceDir(dir, stub, manifest);

        PlaudToolchain.ApplyWindowsPatches(dir.Path);

        Assert.Equal(stub, File.ReadAllText(Path.Combine(dir.Path, BluerFile)));
        Assert.Equal(manifest, File.ReadAllText(Path.Combine(dir.Path, BleManifestFile)));
    }

    [Fact]
    public void ApplyWindowsPatches_ChangedBluerUpstreamThrows()
    {
        using var dir = new TempDir();
        CreateSourceDir(dir, "entirely different code", OriginalBleManifest);
        var exc = Assert.Throws<ProvisionException>(() => PlaudToolchain.ApplyWindowsPatches(dir.Path));
        Assert.Contains("no longer applies", exc.Message);
    }

    [Fact]
    public void ApplyWindowsPatches_MissingBluerFileThrows()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProvisionException>(() => PlaudToolchain.ApplyWindowsPatches(dir.Path));
        Assert.Contains("layout changed", exc.Message);
    }

    [Fact]
    public void ApplyWindowsPatches_MissingManifestThrows()
    {
        using var dir = new TempDir();
        CreateSourceDir(dir, "Transcribe stub (pre-patched)", manifestContent: null);
        var exc = Assert.Throws<ProvisionException>(() => PlaudToolchain.ApplyWindowsPatches(dir.Path));
        Assert.Contains("layout changed", exc.Message);
        Assert.Contains("Cargo.toml", exc.Message);
    }

    [Fact]
    public void ApplyWindowsPatches_ChangedManifestUpstreamThrows()
    {
        using var dir = new TempDir();
        CreateSourceDir(dir, OriginalBluer, "[dependencies]\nsomething-else = { workspace = true }\n");
        var exc = Assert.Throws<ProvisionException>(() => PlaudToolchain.ApplyWindowsPatches(dir.Path));
        Assert.Contains("no longer applies", exc.Message);
    }
}
