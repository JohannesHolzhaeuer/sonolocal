using System.Globalization;
using System.Text.Json;

namespace Sonolocal.Core;

/// <summary>
/// Self-provisions the speaker-attribution pipeline into
/// <c>&lt;base&gt;/tools/pyannote/</c>: a Python (python.org installer,
/// quiet, per-user, into the tool directory), a virtual environment with a
/// device-matched ONNX Runtime and the torch-free pyannote ONNX community
/// pipeline (<see cref="Diarization.DriverScript"/>). The Python is not
/// pinned to one version: <see cref="PythonReleaseResolver"/> picks the
/// newest one the pipeline's packages support (security patches included),
/// the installer is verified against the Python Software Foundation's
/// signature (<see cref="Authenticode"/>) and <see cref="EnsureAsync"/>
/// replaces an older installation with it - so the update check of the app
/// (<see cref="ToolUpdateChecker"/>) offers it like a tool update. The
/// pinned baseline (<see cref="BaselineRelease"/>) is the fallback when the
/// feeds are unreachable. The Hugging Face models (gated) are downloaded on
/// first use into the tool directory's <c>hf-cache</c> by the driver itself.
/// All I/O dependencies are injectable, so the whole flow is unit-testable
/// offline.
/// </summary>
public sealed class PyannoteToolchain
{
    /// <summary>Python used by the legacy PyTorch installation (for manifest migration).</summary>
    public const string PythonVersion = "3.12.10";

    /// <summary>
    /// The baseline Python: the one this version of the app was built with,
    /// used when the feeds (<see cref="PythonReleaseResolver"/>) are
    /// unreachable. Its installer's hash is pinned as well
    /// (<see cref="ModernPythonInstallerSha256"/>); an installation with an
    /// older minor than its minor needs the modern runtime.
    /// </summary>
    public const string ModernPythonVersion = "3.14.7";

    /// <summary>Pinned torch-free community-1 pipeline and its exact source commit.</summary>
    public const string PyannoteVersion = "0.1.0";
    public const string PyannoteSourceCommit = "86a95ebb6792c90cf2f29a76ed8743f635ebadcf";
    public const string PyannoteSourceUrl =
        "https://codeload.github.com/ben91lin/pyannote-onnx-community/zip/" + PyannoteSourceCommit;

    /// <summary>
    /// The baseline ONNX Runtime: the release the pinned packages were
    /// verified with (<see cref="PythonReleaseResolver"/> may pick a newer
    /// one for a newer Python minor).
    /// </summary>
    public const string OnnxRuntimeVersion = "1.24.4";
    public const string Engine = "pyannote-onnx-community-v2";

    /// <summary>
    /// The pipeline's dependencies pinned to exact versions: the native
    /// ones (numpy, scipy, kaldi-native-fbank, av) decide which Python
    /// minors the pipeline supports (<see cref="PythonReleaseResolver"/>).
    /// </summary>
    public static readonly IReadOnlyList<(string Name, string Version)> PipelineDependencies =
    [
        ("numpy", "2.5.5"), ("scipy", "1.18.1"), ("kaldi-native-fbank", "1.23.3"),
        ("huggingface_hub", "2.5.0"), ("pyannote.core", "6.1.0"), ("av", "19.0.2"),
    ];

    /// <summary>The Python and ONNX Runtime used when the feeds are unreachable.</summary>
    public static PythonRelease BaselineRelease => new(ModernPythonVersion, OnnxRuntimeVersion);

    /// <summary>The minor of the baseline Python ("3.14"): the oldest an installation may have.</summary>
    public static string BaselineMinor { get; } = string.Join(".", ModernPythonVersion.Split('.')[..2]);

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
    private readonly PythonReleaseResolver _resolver;
    private readonly Authenticode.SignerOf _signerOf;

    /// <summary>Base directory for the install (e.g. <c>%APPDATA%\sonolocal</c>).</summary>
    public string BaseDir { get; }

    /// <summary>Scratch area for the downloads (default: <c>%TEMP%\sonolocal\pyannote</c>).</summary>
    public string BuildArea { get; }

    /// <summary>Compute device this installation is built for.</summary>
    public string Device { get; }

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

    /// <summary>The Python recorded in the installed manifest, or <see langword="null"/> (not installed or not recorded).</summary>
    public string? InstalledPython
    {
        get
        {
            var manifestPath = Path.Combine(ToolDir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                return null;
            }

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                return document.RootElement.TryGetProperty("python", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <param name="fetchJson">Fetches a URL's text (the release feeds); defaults to <see cref="Provisioner.DefaultFetchJson"/>.</param>
    /// <param name="signerOf">Reads a file's Authenticode signer; defaults to <see cref="Authenticode.WindowsSignerOf"/>.</param>
    public PyannoteToolchain(
        string baseDir,
        string? buildArea = null,
        Provisioner.DownloadFile? downloadFile = null,
        SystemDetector.Runner? runner = null,
        Action<string>? milestone = null,
        string device = "cpu",
        Func<string, Task<string>>? fetchJson = null,
        Authenticode.SignerOf? signerOf = null)
    {
        BaseDir = baseDir;
        BuildArea = Path.Combine(buildArea ?? Provisioner.DefaultBuildArea(), "pyannote");
        Device = Diarization.ValidateDevice(device);
        _downloadFile = downloadFile ?? Provisioner.DefaultDownloadFile;
        _runner = runner ?? SystemDetector.DefaultRunner;
        _milestone = milestone ?? (_ => { });
        _resolver = new PythonReleaseResolver(fetchJson);
        _signerOf = signerOf ?? Authenticode.WindowsSignerOf;
    }

    /// <summary>
    /// Whether an installed Python is usable for the pipeline: at least the
    /// baseline's minor (<see cref="ModernPythonVersion"/>); a newer minor
    /// installed by a resolution is fine.
    /// </summary>
    public static bool IsSupportedPython(string? python)
    {
        if (python is null || !Version.TryParse(python, out var installed))
        {
            return false;
        }

        var baseline = Version.Parse(ModernPythonVersion);
        return installed.Major == baseline.Major && installed.Minor >= baseline.Minor;
    }

    /// <summary>
    /// Resolves the Python (and ONNX Runtime) the pipeline should run on now:
    /// the newest one the feeds allow, or the baseline when they are
    /// unreachable (<see cref="PythonReleaseResolver.ResolveAsync"/>).
    /// </summary>
    public Task<PythonRelease> ResolveReleaseAsync() => _resolver.ResolveAsync(Device);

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

        if (!IsSupportedPython(installedPython))
        {
            return new ToolStatus(
                Tools.Pyannote, false,
                Detail: $"Python {installedPython ?? "unknown"} installed, {BaselineMinor} or newer required");
        }

        if (FindInstalled(BaseDir) is null)
        {
            return new ToolStatus(Tools.Pyannote, false, Detail: "files missing");
        }

        var relative = Path.GetRelativePath(BaseDir, VenvPython).Replace('\\', '/');
        return new ToolStatus(Tools.Pyannote, true, Path: relative, Version: version);
    }

    /// <summary>
    /// Makes sure the tool is installed and current: the Python distribution
    /// (when missing or older than the resolved one), the virtual
    /// environment, the pinned packages, the driver script, and the
    /// manifest. Never fails the flow: errors are reported through the
    /// milestone stream and a non-OK <see cref="ToolStatus"/>.
    /// </summary>
    public async Task<ToolStatus> EnsureAsync()
    {
        var status = Check();
        var installed = InstalledPython;
        var release = await ResolveReleaseAsync().ConfigureAwait(false);
        if (status.Ok && !ToolUpdateChecker.IsNewerVersion(release.Python, installed!))
        {
            // up to date (or the feeds only offered the baseline while offline)
            return status;
        }

        try
        {
            // The downloads and installs are long-running; keep them off the caller's thread.
            await Task.Run(async () =>
            {
                await EnsurePythonAsync(release, installed).ConfigureAwait(false);
                EnsureVenv();
                InstallPyannote(release);
                WriteScript();
                WriteManifest(release);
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

    private async Task EnsurePythonAsync(PythonRelease release, string? installed)
    {
        if (File.Exists(PythonExe) && installed == release.Python)
        {
            _milestone($"python {release.Python} found (reusing) ...");
            return;
        }

        _milestone($"downloading Python {release.Python} ...");
        var installer = Path.Combine(BuildArea, $"python-{release.Python}-amd64.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(installer)!);
        Provisioner.TryDelete(installer); // a leftover of an interrupted download
        string sha256;
        try
        {
            sha256 = await _downloadFile(release.InstallerUrl, installer, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download Python: {exc.Message}");
        }

        // The installer is trusted by its signature (python.org's publisher), so a
        // version this app has never seen is verified as well; the baseline's hash is
        // pinned on top of that.
        var signer = _signerOf(installer);
        if (!Authenticode.IsPythonSoftwareFoundation(signer))
        {
            Provisioner.TryDelete(installer);
            throw new ProvisionException(
                $"the Python installer is not signed by the {Authenticode.PythonSoftwareFoundation} (signer: {signer ?? "none"})");
        }

        if (release.Python == ModernPythonVersion)
        {
            Provisioner.VerifySha256(installer, sha256, ModernPythonInstallerSha256, $"python-{release.Python}-amd64.exe");
        }

        Provisioner.DeleteDirectoryTree(PythonDir); // a partial install or an older Python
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

    private void InstallPyannote(PythonRelease release)
    {
        var runtime = OnnxRuntimeRequirement(release);
        _milestone($"installing pyannote-onnx-community {PyannoteRelease} + ONNX Runtime {release.OnnxRuntime} ({Device}) ...");
        // The source pipeline depends on the *CPU-named* "onnxruntime" package.
        // Install only its other dependencies in this phase; otherwise pip puts
        // a second, conflicting runtime beside the selected GPU provider.
        var dependencies = new[] { runtime }
            .Concat(PipelineDependencies.Select(d => $"{d.Name}=={d.Version}"))
            .ToArray();
        PipInstall(dependencies);
        PipInstall(["--no-deps", PyannoteSourceUrl]);
        _milestone("ONNX pyannote installed.");
    }

    /// <summary>The pip requirement of the device's ONNX Runtime release.</summary>
    private string OnnxRuntimeRequirement(PythonRelease release) => Device switch
    {
        "cuda" => $"onnxruntime-gpu[cuda,cudnn]=={release.OnnxRuntime}",
        "directml" => $"onnxruntime-directml=={release.OnnxRuntime}",
        _ => $"onnxruntime=={release.OnnxRuntime}",
    };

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

    private void WriteManifest(PythonRelease release)
    {
        var runtime = OnnxRuntimeRequirement(release);
        var manifest = new Dictionary<string, object?>
        {
            ["tool"] = Tools.Pyannote.Name,
            ["version"] = PyannoteRelease,
            ["engine"] = Engine,
            ["device"] = Device,
            ["python"] = release.Python,
            ["onnxruntime"] = release.OnnxRuntime,
            ["model"] = ModelId,
            ["source"] =
                $"python:{release.Python} + github:ben91lin/pyannote-onnx-community@{PyannoteSourceCommit} + {runtime}",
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
