using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

public class PyannoteToolchainTests
{
    private const string Psf = "CN=Python Software Foundation, O=Python Software Foundation, L=Beaverton, S=Oregon, C=US";

    /// <summary>An offline machine: every feed is unreachable (the resolver then offers the baseline).</summary>
    private static Func<string, Task<string>> Offline => _ => throw new HttpRequestException("offline");

    /// <summary>
    /// A fake network: the pages the resolver fetches, keyed by URL; an
    /// unknown URL fails like an offline machine.
    /// </summary>
    private sealed class Feeds
    {
        private readonly Dictionary<string, string> _pages = [];

        public Feeds Page(string url, string body)
        {
            _pages[url] = body;
            return this;
        }

        /// <summary>
        /// The pipeline's packages publish the given wheels; the newest
        /// ONNX Runtime release is <paramref name="latestRuntime"/> with
        /// <paramref name="latestWheels"/>, the pinned one has
        /// <paramref name="pinnedWheels"/>.
        /// </summary>
        public Feeds Wheels(string latestRuntime, string[] latestWheels, string[] pinnedWheels)
        {
            foreach (var (name, version) in PyannoteToolchain.PipelineDependencies)
            {
                Page(PythonReleaseResolver.PyPiUrl(name, version), Json(version, latestWheels));
            }

            Page(PythonReleaseResolver.PyPiUrl("onnxruntime"), Json(latestRuntime, latestWheels));
            Page(PythonReleaseResolver.PyPiUrl("onnxruntime", PyannoteToolchain.OnnxRuntimeVersion), Json(PyannoteToolchain.OnnxRuntimeVersion, pinnedWheels));
            return this;
        }

        private static string Json(string version, string[] wheels) =>
            $$"""{"info": {"version": "{{version}}"}, "urls": [{{string.Join(",", wheels.Select(w => $$"""{"filename": "{{w}}"}"""))}}]}""";

        /// <summary>python.org lists the given releases, each with a Windows installer.</summary>
        public Feeds PythonOrg(params string[] versions)
        {
            Page(PythonReleaseResolver.PythonListingUrl, string.Join("", versions.Select(v => $"<a href=\"{v}/\">{v}/</a>")));
            foreach (var version in versions)
            {
                Page(PythonReleaseResolver.PythonFilesUrl(version), $"<a href=\"python-{version}-amd64.exe\">installer</a>");
            }

            return this;
        }

        public Task<string> Fetch(string url) =>
            _pages.TryGetValue(url, out var page) ? Task.FromResult(page) : throw new HttpRequestException($"no page for {url}");
    }

    private const string Cp314 = "pkg-1.24.4-cp314-cp314-win_amd64.whl";
    private const string Cp315 = "pkg-1.33.0-cp315-cp315-win_amd64.whl";

    /// <summary>
    /// Emulates the provisioning steps: the Python installer (creates
    /// python.exe in its TargetDir), <c>python -m venv</c> (creates the venv
    /// python), and the pip installs (side-effect free).
    /// </summary>
    private sealed class FakeRunner
    {
        public List<string[]> Commands { get; } = [];
        public List<(int Exit, string Output)> Results { get; } = [];

        public (int, string) Run(string[] command, IDictionary<string, string>? environment, int timeoutMs)
        {
            Commands.Add(command);
            var exe = Path.GetFileNameWithoutExtension(command[0]);
            var (exit, output) = Results.Count > 0 ? Results[0] : (0, "");
            if (Results.Count > 0)
            {
                Results.RemoveAt(0);
            }

            if (exit == 0)
            {
                if (exe.StartsWith("python-", StringComparison.Ordinal) && exe.EndsWith("-amd64", StringComparison.Ordinal))
                {
                    var target = command.Single(a => a.StartsWith("TargetDir=", StringComparison.Ordinal))["TargetDir=".Length..];
                    Directory.CreateDirectory(target);
                    File.WriteAllText(Path.Combine(target, "python.exe"), "python");
                }
                else if (exe == "python" && command.Contains("venv"))
                {
                    var dir = command[Array.IndexOf(command, "venv") + 1];
                    Directory.CreateDirectory(Path.Combine(dir, "Scripts"));
                    File.WriteAllText(Path.Combine(dir, "Scripts", "python.exe"), "python");
                }
            }

            return (exit, output);
        }
    }

    /// <summary>
    /// Serves every python.org installer; the baseline's hash is the pinned
    /// one, any other version's is not (its signature alone vouches for it).
    /// </summary>
    private static Provisioner.DownloadFile InstallerDownload() => (uri, dest, _, _) =>
    {
        var url = uri.ToString();
        var baseline = url.Contains($"python-{PyannoteToolchain.ModernPythonVersion}-amd64.exe", StringComparison.Ordinal);
        if (!url.StartsWith("https://www.python.org/ftp/python/", StringComparison.Ordinal))
        {
            throw new HttpRequestException($"unexpected download {uri}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllText(dest, "installer");
        return Task.FromResult(baseline ? PyannoteToolchain.ModernPythonInstallerSha256 : "not-pinned");
    };

    private static (PyannoteToolchain Chain, FakeRunner Runner, List<string> Milestones) Create(
        TempDir baseDir,
        TempDir area,
        string device = "cpu",
        Func<string, Task<string>>? fetchJson = null,
        Authenticode.SignerOf? signerOf = null)
    {
        var runner = new FakeRunner();
        var milestones = new List<string>();
        var chain = new PyannoteToolchain(
            baseDir.Path, area.Path, InstallerDownload(), runner.Run, milestones.Add, device,
            fetchJson ?? Offline, signerOf ?? (_ => Psf));
        return (chain, runner, milestones);
    }

    private static string ManifestPath(TempDir baseDir) => Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json");

    private static void InstallFake(TempDir baseDir, string python = PyannoteToolchain.ModernPythonVersion)
    {
        var toolDir = Path.Combine(baseDir.Path, "tools", "pyannote");
        Directory.CreateDirectory(Path.Combine(toolDir, "python"));
        Directory.CreateDirectory(Path.Combine(toolDir, "venv", "Scripts"));
        File.WriteAllText(Path.Combine(toolDir, "python", "python.exe"), "python");
        File.WriteAllText(Path.Combine(toolDir, "venv", "Scripts", "python.exe"), "python");
        File.WriteAllText(Path.Combine(toolDir, "diarize.py"), "script");
        File.WriteAllText(
            Path.Combine(toolDir, "manifest.json"),
            $$"""{"tool": "pyannote", "version": "{{PyannoteToolchain.PyannoteVersion}}", "engine": "{{PyannoteToolchain.Engine}}", "python": "{{python}}"}""");
    }

    // -- check / find -----------------------------------------------------------------

    [Fact]
    public void Check_NotInstalled()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _, _) = Create(baseDir, area);
        var status = chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("not installed", status.Detail);
        Assert.Null(chain.InstalledPython);
    }

    [Fact]
    public void Check_Installed()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        var (chain, _, _) = Create(baseDir, area);
        var status = chain.Check();
        Assert.True(status.Ok);
        Assert.Equal("tools/pyannote/venv/Scripts/python.exe", status.Path);
        Assert.Equal(PyannoteToolchain.PyannoteVersion, status.Version);
        Assert.Equal(PyannoteToolchain.ModernPythonVersion, chain.InstalledPython);
    }

    [Fact]
    public void Check_ANewerMinorIsAccepted()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir, "3.15.3");
        var status = Create(baseDir, area).Chain.Check();
        Assert.True(status.Ok);
        Assert.Equal("3.15.3", Create(baseDir, area).Chain.InstalledPython);
    }

    [Fact]
    public void Check_UnreadableManifest()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        Directory.CreateDirectory(Path.Combine(baseDir.Path, "tools", "pyannote"));
        File.WriteAllText(ManifestPath(baseDir), "{broken");
        var (chain, _, _) = Create(baseDir, area);
        var status = chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("manifest unreadable", status.Detail);
        Assert.Null(chain.InstalledPython);
    }

    [Fact]
    public void Constructor_UsesTheSharedDefaultsWhenNothingIsInjected()
    {
        using var baseDir = new TempDir();
        var chain = new PyannoteToolchain(baseDir.Path);
        Assert.Equal(Path.Combine(Provisioner.DefaultBuildArea(), "pyannote"), chain.BuildArea);
        Assert.False(chain.Check().Ok); // the defaults are inert until EnsureAsync runs
    }

    [Fact]
    public void Check_DeviceMismatchRequiresReinstall()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        var status = Create(baseDir, area, "cuda").Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("installed for cpu, cuda requested", status.Detail);
    }

    [Fact]
    public void Check_LegacyCpuPythonRequiresModernRuntime()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            ManifestPath(baseDir),
            $$"""{"tool": "pyannote", "version": "4.1.1", "device": "cpu", "engine": "{{PyannoteToolchain.Engine}}"}""");
        var (chain, _, _) = Create(baseDir, area);
        var status = chain.Check();
        Assert.False(status.Ok);
        Assert.Equal($"Python {PyannoteToolchain.PythonVersion} installed, 3.14 or newer required", status.Detail);
    }

    [Fact]
    public void Check_AnUnparseablePythonIsReported()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir, "three");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("Python three installed, 3.14 or newer required", status.Detail);
    }

    [Fact]
    public void Check_NullPythonIsReportedAsUnknown()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            ManifestPath(baseDir),
            $$"""{"tool": "pyannote", "version": "4.1.1", "device": "cpu", "engine": "{{PyannoteToolchain.Engine}}", "python": null}""");
        var (chain, _, _) = Create(baseDir, area);
        var status = chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("Python unknown installed, 3.14 or newer required", status.Detail);
        Assert.Null(chain.InstalledPython);
    }

    [Fact]
    public void Check_ANonStringPythonIsNotRecorded()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            ManifestPath(baseDir),
            $$"""{"tool": "pyannote", "version": "4.1.1", "device": "cpu", "engine": "{{PyannoteToolchain.Engine}}", "python": 3.14}""");
        Assert.Null(Create(baseDir, area).Chain.InstalledPython);
    }

    [Fact]
    public void Check_LegacyTorchRuntimeRequiresOnnxReinstall()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            ManifestPath(baseDir),
            """{"tool": "pyannote", "version": "3.3.0", "device": "directml"}""");
        var status = Create(baseDir, area, "directml").Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal($"runtime 'legacy torch' installed, '{PyannoteToolchain.Engine}' required", status.Detail);
    }

    [Fact]
    public void Check_NullDeviceIsReportedAsUnknown()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            ManifestPath(baseDir),
            """{"tool": "pyannote", "version": "4.1.1", "device": null}""");
        var status = Create(baseDir, area, "cuda").Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("installed for unknown, cuda requested", status.Detail);
    }

    [Fact]
    public void Constructor_RejectsAnUnknownDevice()
    {
        using var baseDir = new TempDir();
        Assert.Throws<ArgumentException>(() => new PyannoteToolchain(baseDir.Path, device: "vulkan"));
    }

    [Fact]
    public void Check_MissingVersionYieldsAPlaceholder()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            ManifestPath(baseDir),
            $$"""{"tool": "pyannote", "engine": "{{PyannoteToolchain.Engine}}", "python": "{{PyannoteToolchain.ModernPythonVersion}}"}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.True(status.Ok);
        Assert.Equal("?", status.Version);
    }

    [Fact]
    public void Check_MissingFiles()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var toolDir = Path.Combine(baseDir.Path, "tools", "pyannote");
        Directory.CreateDirectory(toolDir);
        File.WriteAllText(
            ManifestPath(baseDir),
            $$"""{"tool": "pyannote", "version": "{{PyannoteToolchain.PyannoteVersion}}", "engine": "{{PyannoteToolchain.Engine}}", "python": "{{PyannoteToolchain.ModernPythonVersion}}"}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("files missing", status.Detail);
    }

    [Fact]
    public void FindInstalled_FindsTheVenvPythonAndScript()
    {
        using var baseDir = new TempDir();
        Assert.Null(PyannoteToolchain.FindInstalled(baseDir.Path));
        InstallFake(baseDir);
        var installed = PyannoteToolchain.FindInstalled(baseDir.Path)!.Value;
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "pyannote", "venv", "Scripts", "python.exe"), installed.Python);
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "pyannote", "diarize.py"), installed.Script);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("three", false)]
    [InlineData("2.7.0", false)]
    [InlineData("3.13.9", false)]
    [InlineData("3.14.0", true)]
    [InlineData("3.14.7", true)]
    [InlineData("3.15.3", true)]
    [InlineData("4.0.0", false)]
    public void IsSupportedPython_NeedsAtLeastTheBaselineMinor(string? python, bool expected)
    {
        Assert.Equal(expected, PyannoteToolchain.IsSupportedPython(python));
    }

    [Fact]
    public void Baseline_IsThePinnedPythonAndRuntime()
    {
        Assert.Equal("3.14", PyannoteToolchain.BaselineMinor);
        Assert.Equal(new PythonRelease(PyannoteToolchain.ModernPythonVersion, PyannoteToolchain.OnnxRuntimeVersion), PyannoteToolchain.BaselineRelease);
    }

    // -- ensure --------------------------------------------------------------------------

    [Fact]
    public async Task Ensure_InstallsEverythingWhenMissing()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, milestones) = Create(baseDir, area);

        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        var pythonDir = Path.Combine(baseDir.Path, "tools", "pyannote", "python");
        var venvDir = Path.Combine(baseDir.Path, "tools", "pyannote", "venv");
        Assert.Equal(4, runner.Commands.Count);
        // 1: the baseline installer (offline), quiet, into the tool directory
        Assert.EndsWith($"python-{PyannoteToolchain.ModernPythonVersion}-amd64.exe", runner.Commands[0][0]);
        Assert.Contains("/quiet", runner.Commands[0]);
        Assert.Contains($"TargetDir={pythonDir}", runner.Commands[0]);
        // 2: the clean venv
        Assert.Equal("venv", runner.Commands[1][2]);
        Assert.Equal(venvDir, runner.Commands[1][3]);
        // 3: the provider-specific runtime and non-pipeline dependencies
        Assert.Contains($"onnxruntime=={PyannoteToolchain.OnnxRuntimeVersion}", runner.Commands[2]);
        // 4: only the pinned source pipeline (its CPU-runtime dependency is deliberately blocked)
        Assert.Contains(PyannoteToolchain.PyannoteSourceUrl, runner.Commands[3]);
        Assert.Contains("--no-deps", runner.Commands[3]);
        // the driver script and the manifest land in the tool directory
        Assert.Equal(Diarization.DriverScript, File.ReadAllText(Path.Combine(baseDir.Path, "tools", "pyannote", "diarize.py")));
        var manifest = File.ReadAllText(ManifestPath(baseDir));
        Assert.Contains("pyannote-onnx-community", manifest);
        Assert.Contains($"\"python\": \"{PyannoteToolchain.ModernPythonVersion}\"", manifest);
        Assert.Contains($"\"onnxruntime\": \"{PyannoteToolchain.OnnxRuntimeVersion}\"", manifest);
        Assert.Contains("installing pyannote-onnx-community", string.Join("\n", milestones));
        Assert.Contains("pyannote ready.", milestones);
        // the installer is gone afterwards
        Assert.False(File.Exists(Path.Combine(area.Path, "pyannote", $"python-{PyannoteToolchain.ModernPythonVersion}-amd64.exe")));
    }

    [Theory]
    [InlineData("cuda", "onnxruntime-gpu[cuda,cudnn]==1.24.4")]
    [InlineData("directml", "onnxruntime-directml==1.24.4")]
    public async Task Ensure_InstallsTheMatchingGpuRuntime(string device, string expectedPackage)
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, _) = Create(baseDir, area, device);

        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.Equal(PyannoteToolchain.PyannoteVersion, status.Version);
        Assert.Contains(expectedPackage, runner.Commands[2]);
        Assert.Contains(PyannoteToolchain.PyannoteSourceUrl, runner.Commands[3]);
        Assert.Contains("--no-deps", runner.Commands[3]);
        var manifest = File.ReadAllText(ManifestPath(baseDir));
        Assert.Contains($"\"device\": \"{device}\"", manifest);
        Assert.Contains($"\"engine\": \"{PyannoteToolchain.Engine}\"", manifest);
        Assert.Contains(Diarization.ModelId, manifest);
    }

    [Fact]
    public async Task Ensure_ReinstallsWhenTheDeviceChanged()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        var (chain, runner, _) = Create(baseDir, area, "cuda");

        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.NotEmpty(runner.Commands);
        Assert.Contains("\"device\": \"cuda\"", File.ReadAllText(ManifestPath(baseDir)));
    }

    [Fact]
    public async Task Ensure_SkipsEverythingWhenInstalled()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        var (chain, runner, _) = Create(baseDir, area);

        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task Ensure_ReusesThePythonTheManifestRecords()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        // an installed pipeline whose venv was lost
        InstallFake(baseDir);
        Provisioner.DeleteDirectoryTree(Path.Combine(baseDir.Path, "tools", "pyannote", "venv"));
        var (chain, runner, milestones) = Create(baseDir, area);

        Assert.True((await chain.EnsureAsync()).Ok);

        // no installer run; straight to the venv
        Assert.Equal(3, runner.Commands.Count);
        Assert.Contains(milestones, m => m.StartsWith($"python {PyannoteToolchain.ModernPythonVersion} found (reusing)", StringComparison.Ordinal));
        Assert.Equal("venv", runner.Commands[0][2]);
    }

    [Fact]
    public async Task Ensure_ReinstallsAPythonNoManifestRecords()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, milestones) = Create(baseDir, area);
        // a python.exe of an unknown version (the manifest was lost)
        var pythonDir = Path.Combine(baseDir.Path, "tools", "pyannote", "python");
        Directory.CreateDirectory(pythonDir);
        File.WriteAllText(Path.Combine(pythonDir, "python.exe"), "python");

        Assert.True((await chain.EnsureAsync()).Ok);

        // its version is unknown, so the baseline is installed in its place
        Assert.Equal(4, runner.Commands.Count);
        Assert.EndsWith($"python-{PyannoteToolchain.ModernPythonVersion}-amd64.exe", runner.Commands[0][0]);
        Assert.Contains($"downloading Python {PyannoteToolchain.ModernPythonVersion} ...", milestones);
    }

    [Fact]
    public async Task Ensure_RecreatesAnExistingVenvToAvoidProviderConflicts()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        // an installed pipeline whose device changed
        InstallFake(baseDir);
        var (chain, runner, _) = Create(baseDir, area, "cuda");

        await chain.EnsureAsync();

        // no installer: the venv is recreated, then dependencies and source install separately
        Assert.Equal(3, runner.Commands.Count);
        Assert.Contains("venv", runner.Commands[0]);
        Assert.Contains("pip", runner.Commands[1]);
        Assert.Contains("pip", runner.Commands[2]);
    }

    [Theory]
    [InlineData(0)] // the installer
    [InlineData(1)] // the venv
    [InlineData(2)] // the provider/dependencies install
    [InlineData(3)] // the source pipeline install
    public async Task Ensure_AStepFailureYieldsANonOkStatus(int failingStep)
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, milestones) = Create(baseDir, area);
        runner.Results.Add((0, ""));
        runner.Results.Add((0, ""));
        runner.Results.Add((0, ""));
        runner.Results.Add((0, ""));
        runner.Results[failingStep] = (1, "boom");

        var status = await chain.EnsureAsync();

        Assert.False(status.Ok);
        Assert.Contains("boom", status.Detail);
        Assert.Contains("ERROR pyannote", string.Join("\n", milestones));
    }

    [Fact]
    public async Task Ensure_ALongFailureOutputIsTruncatedToItsTail()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, _) = Create(baseDir, area);
        runner.Results.Add((0, "")); // the installer
        runner.Results.Add((1, new string('x', 600))); // the venv

        var status = await chain.EnsureAsync();

        Assert.False(status.Ok);
        Assert.EndsWith("..." + new string('x', 500), status.Detail);
    }

    [Fact]
    public async Task Ensure_DownloadFailureYieldsANonOkStatus()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var runner = new FakeRunner();
        var milestones = new List<string>();
        var chain = new PyannoteToolchain(
            baseDir.Path, area.Path, (_, _, _, _) => throw new HttpRequestException("no network"),
            runner.Run, milestones.Add, fetchJson: Offline);

        var status = await chain.EnsureAsync();

        Assert.False(status.Ok);
        Assert.Contains("could not download Python", status.Detail);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task Ensure_ChecksumMismatchFails()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var runner = new FakeRunner();
        var milestones = new List<string>();
        var chain = new PyannoteToolchain(
            baseDir.Path, area.Path,
            (uri, dest, _, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.WriteAllText(dest, "installer");
                return Task.FromResult("deadbeef");
            },
            runner.Run, milestones.Add, fetchJson: Offline, signerOf: _ => Psf);

        var status = await chain.EnsureAsync();

        Assert.False(status.Ok);
        Assert.Contains("checksum mismatch for", status.Detail);
        Assert.Empty(runner.Commands);
    }

    [Theory]
    [InlineData(null, "none")]
    [InlineData("CN=Someone Else, O=Someone Else", "CN=Someone Else, O=Someone Else")]
    public async Task Ensure_AnInstallerWithoutThePublishersSignatureIsRejected(string? signer, string described)
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, milestones) = Create(baseDir, area, signerOf: _ => signer);

        var status = await chain.EnsureAsync();

        Assert.False(status.Ok);
        Assert.Equal($"the Python installer is not signed by the {Authenticode.PythonSoftwareFoundation} (signer: {described})", status.Detail);
        Assert.Empty(runner.Commands);
        Assert.Contains("ERROR pyannote", string.Join("\n", milestones));
        // the rejected installer is removed
        Assert.False(File.Exists(Path.Combine(area.Path, "pyannote", $"python-{PyannoteToolchain.ModernPythonVersion}-amd64.exe")));
    }

    [Fact]
    public async Task Ensure_ANewerPatchReplacesTheInstalledPython()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir, "3.14.7");
        var feeds = new Feeds().Wheels(PyannoteToolchain.OnnxRuntimeVersion, [Cp314], [Cp314]).PythonOrg("3.14.11", "3.14.7");
        var (chain, runner, milestones) = Create(baseDir, area, fetchJson: feeds.Fetch);

        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        // the pipeline is built again on the newer patch, vouched for by its signature alone
        Assert.Equal(4, runner.Commands.Count);
        Assert.EndsWith("python-3.14.11-amd64.exe", runner.Commands[0][0]);
        Assert.Contains($"downloading Python 3.14.11 ...", milestones);
        var manifest = File.ReadAllText(ManifestPath(baseDir));
        Assert.Contains("\"python\": \"3.14.11\"", manifest);
        Assert.Contains($"\"onnxruntime\": \"{PyannoteToolchain.OnnxRuntimeVersion}\"", manifest);
        Assert.Equal("3.14.11", chain.InstalledPython);
        // up to date afterwards: nothing runs again
        runner.Commands.Clear();
        Assert.True((await chain.EnsureAsync()).Ok);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task Ensure_ANewerMinorMovesThePipelineWithTheNewestRuntime()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        // ONNX Runtime 1.33.0 opens Python 3.15; its installer is vouched for by its signature alone
        var feeds = new Feeds().Wheels("1.33.0", [Cp314, Cp315], [Cp314]).PythonOrg("3.14.11", "3.15.3");
        var (chain, runner, milestones) = Create(baseDir, area, fetchJson: feeds.Fetch);

        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.Equal(4, runner.Commands.Count);
        Assert.EndsWith("python-3.15.3-amd64.exe", runner.Commands[0][0]);
        Assert.Contains("onnxruntime==1.33.0", runner.Commands[2]);
        Assert.Contains("installing pyannote-onnx-community", string.Join("\n", milestones));
        var manifest = File.ReadAllText(ManifestPath(baseDir));
        Assert.Contains("\"python\": \"3.15.3\"", manifest);
        Assert.Contains("\"onnxruntime\": \"1.33.0\"", manifest);
    }

    [Fact]
    public async Task Ensure_TheSameMinorWithAnOlderPatchIsKeptWhenOffline()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        // a resolution once installed 3.14.11; the baseline (offline) is not newer
        InstallFake(baseDir, "3.14.11");
        var (chain, runner, _) = Create(baseDir, area);

        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.Empty(runner.Commands);
    }
}
