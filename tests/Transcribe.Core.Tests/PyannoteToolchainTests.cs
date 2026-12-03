using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class PyannoteToolchainTests
{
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

    private static Provisioner.DownloadFile InstallerDownload() => (uri, dest, _, _) =>
    {
        var url = uri.ToString();
        var modern = url.Contains(PyannoteToolchain.ModernPythonVersion, StringComparison.Ordinal);
        if (url.Contains("python.org", StringComparison.Ordinal) is false
            || (!modern && !url.Contains(PyannoteToolchain.PythonVersion, StringComparison.Ordinal)))
        {
            throw new HttpRequestException($"unexpected download {uri}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllText(dest, "installer");
        return Task.FromResult(modern
            ? PyannoteToolchain.ModernPythonInstallerSha256
            : PyannoteToolchain.PythonInstallerSha256);
    };

    private static (PyannoteToolchain Chain, FakeRunner Runner, List<string> Milestones) Create(
        TempDir baseDir, TempDir area, string device = "cpu")
    {
        var runner = new FakeRunner();
        var milestones = new List<string>();
        var chain = new PyannoteToolchain(
            baseDir.Path, area.Path, InstallerDownload(), runner.Run, milestones.Add, device);
        return (chain, runner, milestones);
    }

    private static void InstallFake(TempDir baseDir)
    {
        var toolDir = Path.Combine(baseDir.Path, "tools", "pyannote");
        Directory.CreateDirectory(Path.Combine(toolDir, "venv", "Scripts"));
        File.WriteAllText(Path.Combine(toolDir, "venv", "Scripts", "python.exe"), "python");
        File.WriteAllText(Path.Combine(toolDir, "diarize.py"), "script");
        File.WriteAllText(
            Path.Combine(toolDir, "manifest.json"),
            $$"""{"tool": "pyannote", "version": "{{PyannoteToolchain.PyannoteVersion}}", "engine": "{{PyannoteToolchain.Engine}}", "python": "{{PyannoteToolchain.ModernPythonVersion}}"}""");
    }

    // -- check / find -----------------------------------------------------------------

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
        Assert.Equal("tools/pyannote/venv/Scripts/python.exe", status.Path);
        Assert.Equal(PyannoteToolchain.PyannoteVersion, status.Version);
    }

    [Fact]
    public void Check_UnreadableManifest()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        Directory.CreateDirectory(Path.Combine(baseDir.Path, "tools", "pyannote"));
        File.WriteAllText(Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json"), "{broken");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("manifest unreadable", status.Detail);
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
            Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json"),
            $$"""{"tool": "pyannote", "version": "4.1.1", "device": "cpu", "engine": "{{PyannoteToolchain.Engine}}"}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal(
            $"Python {PyannoteToolchain.PythonVersion} installed, {PyannoteToolchain.ModernPythonVersion} required",
            status.Detail);
    }

    [Fact]
    public void Check_NullPythonIsReportedAsUnknown()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json"),
            $$"""{"tool": "pyannote", "version": "4.1.1", "device": "cpu", "engine": "{{PyannoteToolchain.Engine}}", "python": null}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal($"Python unknown installed, {PyannoteToolchain.ModernPythonVersion} required", status.Detail);
    }

    [Fact]
    public void Check_LegacyTorchRuntimeRequiresOnnxReinstall()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json"),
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
            Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json"),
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
            Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json"),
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
            Path.Combine(toolDir, "manifest.json"),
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
        // 1: the pinned installer, quiet, into the tool directory
        Assert.EndsWith($"python-{PyannoteToolchain.RequiredPythonVersion}-amd64.exe", runner.Commands[0][0]);
        Assert.Equal(PyannoteToolchain.ModernPythonVersion, PyannoteToolchain.RequiredPythonVersion);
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
        Assert.Contains("pyannote-onnx-community", File.ReadAllText(Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json")));
        Assert.Contains("installing pyannote-onnx-community", string.Join("\n", milestones));
        Assert.Contains("pyannote ready.", milestones);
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
        Assert.Equal(PyannoteToolchain.ModernPythonVersion, PyannoteToolchain.RequiredPythonVersion);
        Assert.Equal(PyannoteToolchain.PyannoteVersion, status.Version);
        Assert.Contains(expectedPackage, runner.Commands[2]);
        Assert.Contains(PyannoteToolchain.PyannoteSourceUrl, runner.Commands[3]);
        Assert.Contains("--no-deps", runner.Commands[3]);
        var manifest = File.ReadAllText(Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json"));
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
        Assert.Contains("\"device\": \"cuda\"",
            File.ReadAllText(Path.Combine(baseDir.Path, "tools", "pyannote", "manifest.json")));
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
    public async Task Ensure_ReusesAnExistingPython()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, milestones) = Create(baseDir, area);
        // a previous run already installed the base Python
        var pythonDir = Path.Combine(baseDir.Path, "tools", "pyannote", "python");
        Directory.CreateDirectory(pythonDir);
        File.WriteAllText(Path.Combine(pythonDir, "python.exe"), "python");

        await chain.EnsureAsync();

        // no installer run; straight to the venv
        Assert.Equal(3, runner.Commands.Count);
        Assert.Contains(milestones, m => m.StartsWith($"python {PyannoteToolchain.RequiredPythonVersion} found (reusing)", StringComparison.Ordinal));
        Assert.Equal("venv", runner.Commands[0][2]);
    }

    [Fact]
    public async Task Ensure_RecreatesAnExistingVenvToAvoidProviderConflicts()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, _) = Create(baseDir, area);
        // the base Python and a (partial) venv from an interrupted run
        var pythonDir = Path.Combine(baseDir.Path, "tools", "pyannote", "python");
        var venvDir = Path.Combine(baseDir.Path, "tools", "pyannote", "venv");
        Directory.CreateDirectory(pythonDir);
        Directory.CreateDirectory(Path.Combine(venvDir, "Scripts"));
        File.WriteAllText(Path.Combine(pythonDir, "python.exe"), "python");
        File.WriteAllText(Path.Combine(venvDir, "Scripts", "python.exe"), "python");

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
            runner.Run, milestones.Add);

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
            runner.Run, milestones.Add);

        var status = await chain.EnsureAsync();

        Assert.False(status.Ok);
        Assert.Contains("checksum mismatch for", status.Detail);
        Assert.Empty(runner.Commands);
    }
}
