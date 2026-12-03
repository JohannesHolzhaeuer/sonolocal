using System.Globalization;
using System.Text.Json;

namespace Transcribe.Core;

/// <summary>
/// Self-provisions the speaker-attribution pipeline into
/// <c>&lt;base&gt;/tools/pyannote/</c>: a pinned Python (python.org installer,
/// quiet, per-user, into the tool directory), a virtual environment with a
/// device-matched ONNX Runtime and the torch-free pyannote ONNX community
/// pipeline (<see cref="Diarization.DriverScript"/>). The Hugging Face
/// models (gated) are downloaded on first use into the tool directory's
/// <c>hf-cache</c> by the driver itself. All I/O dependencies are injectable,
/// so the whole flow is unit-testable offline.
/// </summary>
public sealed class PyannoteToolchain
{
    /// <summary>Python used by the legacy PyTorch installation (for manifest migration).</summary>
    public const string PythonVersion = "3.12.10";

    /// <summary>Pinned CPython; ONNX Runtime and all other native packages have cp314 wheels.</summary>
    public const string ModernPythonVersion = "3.14.7";

    /// <summary>Pinned torch-free community-1 pipeline and its exact source commit.</summary>
    public const string PyannoteVersion = "0.1.0";
    public const string PyannoteSourceCommit = "86a95ebb6792c90cf2f29a76ed8743f635ebadcf";
    public const string PyannoteSourceUrl =
        "https://codeload.github.com/ben91lin/pyannote-onnx-community/zip/" + PyannoteSourceCommit;
    public const string OnnxRuntimeVersion = "1.24.4";
    public const string Engine = "pyannote-onnx-community-v2";

    private static readonly string[] PipelineDependencies =
    [
        "numpy==2.5.5", "scipy==1.18.1", "kaldi-native-fbank==1.23.3",
        "huggingface_hub==2.5.0", "pyannote.core==6.1.0", "av==19.0.2",
    ];

    /// <summary>Timeout for the Python installer (quiet, per-user).</summary>
    public const int InstallerTimeoutMs = 10 * 60 * 1000;

    /// <summary>Timeout for <c>python -m venv</c>.</summary>
    public const int VenvTimeoutMs = 5 * 60 * 1000;

    /// <summary>Timeout for the ONNX pipeline/runtime install.</summary>
    public const int PyannoteTimeoutMs = 20 * 60 * 1000;

    /// <summary>SHA-256 of the pinned Python 3.12 installer (computed from the python.org download).</summary>
    public const string PythonInstallerSha256 = "67b5635e80ea51072b87941312d00ec8927c4db9ba18938f7ad2d27b328b95fb";

    /// <summary>SHA-256 of the python.org Windows x64 installer for Python 3.14.7.</summary>
    public const string ModernPythonInstallerSha256 = "9d9eb2709ef81bf5cd30db3c2096bdbc4ea10087c22e62f27d356b36f6ae9649";

    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly SystemDetector.Runner _runner;
    private readonly Action<string> _milestone;

    /// <summary>Base directory for the install (e.g. <c>%APPDATA%\transcribe</c>).</summary>
    public string BaseDir { get; }

    /// <summary>Scratch area for the downloads (default: <c>%TEMP%\transcribe\pyannote</c>).</summary>
    public string BuildArea { get; }

    /// <summary>Compute device this installation is built for.</summary>
    public string Device { get; }

    /// <summary>CPython version compatible with all native packages for this device.</summary>
    public static string RequiredPythonVersion => ModernPythonVersion;

    /// <summary>SHA-256 for <see cref="RequiredPythonVersion"/>'s installer.</summary>
    private static string RequiredPythonInstallerSha256 => ModernPythonInstallerSha256;

    private static Uri PythonInstallerUrl =>
        new($"https://www.python.org/ftp/python/{RequiredPythonVersion}/python-{RequiredPythonVersion}-amd64.exe");

    /// <summary>Pyannote version compatible with <see cref="Device"/>.</summary>
    public static string PyannoteRelease => PyannoteVersion;

    /// <summary>Model compatible with <see cref="Device"/>.</summary>
    public string ModelId => Diarization.ModelIdFor(Device);

    /// <summary>Directory the tool installs into (<c>&lt;base&gt;/tools/pyannote</c>).</summary>
    public string ToolDir => Path.Combine(BaseDir, "tools", Tools.Pyannote.Name);

    /// <summary>The Python installation directory.</summary>
    public string PythonDir => Path.Combine(ToolDir, "python");

    /// <summary>The virtual environment directory.</summary>
    public string VenvDir => Path.Combine(ToolDir, "venv");

    /// <summary>The driver script.</summary>
    public string ScriptPath => Path.Combine(ToolDir, "diarize.py");

    /// <summary>The base Python binary.</summary>
    public string PythonExe => Path.Combine(PythonDir, "python.exe");

    /// <summary>The venv Python (what the runs use).</summary>
    public string VenvPython => Path.Combine(VenvDir, "Scripts", "python.exe");

    public PyannoteToolchain(
        string baseDir,
        string? buildArea = null,
        Provisioner.DownloadFile? downloadFile = null,
        SystemDetector.Runner? runner = null,
        Action<string>? milestone = null,
        string device = "cpu")
    {
        BaseDir = baseDir;
        BuildArea = Path.Combine(buildArea ?? Provisioner.DefaultBuildArea(), "pyannote");
        Device = Diarization.ValidateDevice(device);
        _downloadFile = downloadFile ?? Provisioner.DefaultDownloadFile;
        _runner = runner ?? SystemDetector.DefaultRunner;
        _milestone = milestone ?? (_ => { });
    }

    /// <summary>The installed <c>(venv python, driver script)</c> pair, or <see langword="null"/> when not installed.</summary>
    public static (string Python, string Script)? FindInstalled(string baseDir)
    {
        var python = Path.Combine(baseDir, "tools", Tools.Pyannote.Name, "venv", "Scripts", "python.exe");
        var script = Path.Combine(baseDir, "tools", Tools.Pyannote.Name, "diarize.py");
        return File.Exists(python) && File.Exists(script) ? (python, script) : null;
    }

    /// <summary>Checks whether the tool is already installed in the base directory.</summary>
    public ToolStatus Check()
    {
        var manifestPath = Path.Combine(ToolDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return new ToolStatus(Tools.Pyannote, false, Detail: "not installed");
        }

        string? version;
        string? installedDevice;
        string? installedPython;
        string? installedEngine;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = document.RootElement;
            version = root.TryGetProperty("version", out var v) ? v.GetString() : "?";
            // Legacy manifests were CPU-only, so their missing key migrates cleanly.
            installedDevice = root.TryGetProperty("device", out var d) ? d.GetString() : "cpu";
            installedPython = root.TryGetProperty("python", out var p) ? p.GetString() : PythonVersion;
            installedEngine = root.TryGetProperty("engine", out var e) ? e.GetString() : null;
        }
        catch (Exception)
        {
            return new ToolStatus(Tools.Pyannote, false, Detail: "manifest unreadable");
        }

        if (installedDevice != Device)
        {
            return new ToolStatus(
                Tools.Pyannote, false, Detail: $"installed for {installedDevice ?? "unknown"}, {Device} requested");
        }

        if (installedEngine != Engine)
        {
            return new ToolStatus(
                Tools.Pyannote, false,
                Detail: $"runtime '{installedEngine ?? "legacy torch"}' installed, '{Engine}' required");
        }

        if (installedPython != RequiredPythonVersion)
        {
            return new ToolStatus(
                Tools.Pyannote, false,
                Detail: $"Python {installedPython ?? "unknown"} installed, {RequiredPythonVersion} required");
        }

        if (FindInstalled(BaseDir) is null)
        {
            return new ToolStatus(Tools.Pyannote, false, Detail: "files missing");
        }

        var relative = Path.GetRelativePath(BaseDir, VenvPython).Replace('\\', '/');
        return new ToolStatus(Tools.Pyannote, true, Path: relative, Version: version);
    }

    /// <summary>
    /// Makes sure the tool is installed: the Python distribution (when
    /// missing), the virtual environment, the pinned packages, the driver
    /// script, and the manifest. Never fails the flow: errors are reported
    /// through the milestone stream and a non-OK <see cref="ToolStatus"/>.
    /// </summary>
    public async Task<ToolStatus> EnsureAsync()
    {
        var status = Check();
        if (status.Ok)
        {
            return status;
        }

        try
        {
            // The downloads and installs are long-running; keep them off the caller's thread.
            await Task.Run(async () =>
            {
                await EnsurePythonAsync().ConfigureAwait(false);
                EnsureVenv();
                InstallPyannote();
                WriteScript();
                WriteManifest();
            }).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            _milestone($"ERROR pyannote: {exc.Message}");
            return new ToolStatus(Tools.Pyannote, false, Detail: exc.Message);
        }

        return Check();
    }

    // -- components ---------------------------------------------------------------

    private async Task EnsurePythonAsync()
    {
        if (File.Exists(PythonExe))
        {
            _milestone($"python {RequiredPythonVersion} found (reusing) ...");
            return;
        }

        _milestone($"downloading Python {RequiredPythonVersion} ...");
        var installer = Path.Combine(BuildArea, $"python-{RequiredPythonVersion}-amd64.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(installer)!);
        Provisioner.TryDelete(installer); // a leftover of an interrupted download
        string sha256;
        try
        {
            sha256 = await _downloadFile(PythonInstallerUrl, installer, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download Python: {exc.Message}");
        }

        Provisioner.VerifySha256(
            installer, sha256, RequiredPythonInstallerSha256, $"python-{RequiredPythonVersion}-amd64.exe");
        Provisioner.DeleteDirectoryTree(PythonDir); // a partial install from a failed attempt
        _milestone("installing Python ...");
        var (rc, output) = _runner(
            [
                installer,
                "/quiet",
                "InstallAllUsers=0",
                $"TargetDir={PythonDir}",
                "Include_launcher=0",
                "Include_test=0",
                "Include_doc=0",
                "Include_tcltk=0",
                "AssociateFiles=0",
                "Shortcuts=0",
            ],
            null,
            InstallerTimeoutMs);
        Provisioner.TryDelete(installer);
        if (rc != 0 || !File.Exists(PythonExe))
        {
            throw new ProvisionException($"the Python install failed (exit code {rc}): {Tail(output)}");
        }

        _milestone("python installed.");
    }

    private void EnsureVenv()
    {
        _milestone("creating a clean ONNX virtual environment ...");
        // Replacing a CPU/GPU provider or a legacy torch install in place can
        // leave conflicting native packages behind, so every migration is clean.
        Provisioner.DeleteDirectoryTree(VenvDir);
        var (rc, output) = _runner([PythonExe, "-m", "venv", VenvDir], null, VenvTimeoutMs);
        if (rc != 0 || !File.Exists(VenvPython))
        {
            throw new ProvisionException($"the virtual environment creation failed (exit code {rc}): {Tail(output)}");
        }
    }

    private void InstallPyannote()
    {
        var runtime = Device switch
        {
            "cuda" => $"onnxruntime-gpu[cuda,cudnn]=={OnnxRuntimeVersion}",
            "directml" => $"onnxruntime-directml=={OnnxRuntimeVersion}",
            _ => $"onnxruntime=={OnnxRuntimeVersion}",
        };
        _milestone($"installing pyannote-onnx-community {PyannoteRelease} + ONNX Runtime {OnnxRuntimeVersion} ({Device}) ...");
        // The source pipeline depends on the *CPU-named* "onnxruntime" package.
        // Install only its other dependencies in this phase; otherwise pip puts
        // a second, conflicting runtime beside the selected GPU provider.
        var dependencies = new[] { runtime }.Concat(PipelineDependencies).ToArray();
        PipInstall(dependencies);
        PipInstall(["--no-deps", PyannoteSourceUrl]);
        _milestone("ONNX pyannote installed.");
    }

    private void PipInstall(IReadOnlyList<string> arguments)
    {
        var command = new[] { VenvPython, "-m", "pip", "install", "--no-cache-dir" }
            .Concat(arguments)
            .ToArray();
        var (rc, output) = _runner(command, null, PyannoteTimeoutMs);
        if (rc != 0)
        {
            throw new ProvisionException($"the ONNX pipeline install failed: {Tail(output)}");
        }
    }

    private void WriteScript()
    {
        File.WriteAllText(ScriptPath, Diarization.DriverScript);
    }

    private void WriteManifest()
    {
        var runtime = Device switch
        {
            "cuda" => $"onnxruntime-gpu[cuda,cudnn]=={OnnxRuntimeVersion}",
            "directml" => $"onnxruntime-directml=={OnnxRuntimeVersion}",
            _ => $"onnxruntime=={OnnxRuntimeVersion}",
        };
        var manifest = new Dictionary<string, object?>
        {
            ["tool"] = Tools.Pyannote.Name,
            ["version"] = PyannoteRelease,
            ["engine"] = Engine,
            ["device"] = Device,
            ["python"] = RequiredPythonVersion,
            ["model"] = ModelId,
            ["source"] =
                $"python:{RequiredPythonVersion} + github:ben91lin/pyannote-onnx-community@{PyannoteSourceCommit} + {runtime}",
            ["installed_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        File.WriteAllText(
            Path.Combine(ToolDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, Provisioner.IndentedJsonOptions) + "\n");
        _milestone("pyannote ready.");
    }

    private static string Tail(string output, int maxChars = 500)
    {
        var text = output.Trim();
        return text.Length <= maxChars ? text : "..." + text[^maxChars..];
    }
}
