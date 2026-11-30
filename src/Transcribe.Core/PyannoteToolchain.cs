using System.Globalization;
using System.Text.Json;

namespace Transcribe.Core;

/// <summary>
/// Self-provisions the speaker-attribution pipeline into
/// <c>&lt;base&gt;/tools/pyannote/</c>: a pinned Python (python.org installer,
/// quiet, per-user, into the tool directory), a virtual environment with the
/// pinned pyannote.audio + CPU-only torch/torchaudio/torchcodec + soundfile, and the
/// driver script (<see cref="Diarization.DriverScript"/>). The Hugging Face
/// models (gated) are downloaded on first use into the tool directory's
/// <c>hf-cache</c> by the driver itself. All I/O dependencies are injectable,
/// so the whole flow is unit-testable offline.
/// </summary>
public sealed class PyannoteToolchain
{
    /// <summary>Pinned Python (the installer is immutable per version).</summary>
    public const string PythonVersion = "3.12.10";

    /// <summary>
    /// Pinned torch + torchaudio (CPU wheels from the PyTorch index; the
    /// latest version with Windows CPU wheels for both packages).
    /// </summary>
    public const string TorchVersion = "2.9.1";
    public const string TorchaudioVersion = "2.9.1";

    /// <summary>Pinned torchcodec (the release matching torch 2.9; pins it so pip never pulls a newer codec demanding a newer torch).</summary>
    public const string TorchcodecVersion = "0.9.0";

    /// <summary>
    /// Pinned soundfile (bundles libsndfile; the driver decodes the audio with it
    /// because the torchcodec path needs FFmpeg DLLs of one exact major version).
    /// </summary>
    public const string SoundfileVersion = "0.14.0";

    /// <summary>Pinned pyannote.audio.</summary>
    public const string PyannoteVersion = "4.1.1";

    /// <summary>Timeout for the Python installer (quiet, per-user).</summary>
    public const int InstallerTimeoutMs = 10 * 60 * 1000;

    /// <summary>Timeout for <c>python -m venv</c>.</summary>
    public const int VenvTimeoutMs = 5 * 60 * 1000;

    /// <summary>Timeout for the torch install (~200 MB download).</summary>
    public const int TorchTimeoutMs = 30 * 60 * 1000;

    /// <summary>Timeout for the pyannote install.</summary>
    public const int PyannoteTimeoutMs = 20 * 60 * 1000;

    /// <summary>SHA-256 of the pinned Python installer (computed from the python.org download).</summary>
    public const string PythonInstallerSha256 = "67b5635e80ea51072b87941312d00ec8927c4db9ba18938f7ad2d27b328b95fb";

    private static readonly Uri PythonInstallerUrl =
        new($"https://www.python.org/ftp/python/{PythonVersion}/python-{PythonVersion}-amd64.exe");

    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly SystemDetector.Runner _runner;
    private readonly Action<string> _milestone;

    /// <summary>Base directory for the install (e.g. <c>%APPDATA%\transcribe</c>).</summary>
    public string BaseDir { get; }

    /// <summary>Scratch area for the downloads (default: <c>%TEMP%\transcribe\pyannote</c>).</summary>
    public string BuildArea { get; }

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
        Action<string>? milestone = null)
    {
        BaseDir = baseDir;
        BuildArea = Path.Combine(buildArea ?? Provisioner.DefaultBuildArea(), "pyannote");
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
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            version = document.RootElement.TryGetProperty("version", out var v) ? v.GetString() : "?";
        }
        catch (Exception)
        {
            return new ToolStatus(Tools.Pyannote, false, Detail: "manifest unreadable");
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
                InstallTorch();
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
            _milestone($"python {PythonVersion} found (reusing) ...");
            return;
        }

        _milestone($"downloading Python {PythonVersion} (~26 MB) ...");
        var installer = Path.Combine(BuildArea, $"python-{PythonVersion}-amd64.exe");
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

        Provisioner.VerifySha256(installer, sha256, PythonInstallerSha256, $"python-{PythonVersion}-amd64.exe");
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
        if (File.Exists(VenvPython))
        {
            _milestone("virtual environment found (reusing) ...");
            return;
        }

        _milestone("creating the virtual environment ...");
        Provisioner.DeleteDirectoryTree(VenvDir); // a partial venv from a failed attempt
        var (rc, output) = _runner([PythonExe, "-m", "venv", VenvDir], null, VenvTimeoutMs);
        if (rc != 0 || !File.Exists(VenvPython))
        {
            throw new ProvisionException($"the virtual environment creation failed (exit code {rc}): {Tail(output)}");
        }
    }

    private void InstallTorch()
    {
        _milestone($"installing torch {TorchVersion} (CPU, ~200 MB) ...");
        // The PyTorch CPU index (not PyPI): the default index serves the
        // CUDA-bundled Windows wheel (~2.5 GB, useless without an NVIDIA GPU).
        var (rc, output) = _runner(
        [
            VenvPython, "-m", "pip", "install", "--no-cache-dir",
            $"torch=={TorchVersion}", $"torchaudio=={TorchaudioVersion}",
            "--index-url", "https://download.pytorch.org/whl/cpu",
        ],
            null,
            TorchTimeoutMs);
        if (rc != 0)
        {
            throw new ProvisionException($"the torch install failed: {Tail(output)}");
        }
    }

    private void InstallPyannote()
    {
        _milestone($"installing pyannote.audio {PyannoteVersion} ...");
        var (rc, output) = _runner(
        [
            VenvPython, "-m", "pip", "install", "--no-cache-dir",
            $"pyannote.audio=={PyannoteVersion}", $"torchcodec=={TorchcodecVersion}",
            $"soundfile=={SoundfileVersion}",
        ],
            null,
            PyannoteTimeoutMs);
        if (rc != 0)
        {
            throw new ProvisionException($"the pyannote install failed: {Tail(output)}");
        }

        _milestone("pyannote installed.");
    }

    private void WriteScript()
    {
        File.WriteAllText(ScriptPath, Diarization.DriverScript);
    }

    private void WriteManifest()
    {
        var manifest = new Dictionary<string, object?>
        {
            ["tool"] = Tools.Pyannote.Name,
            ["version"] = PyannoteVersion,
            ["source"] =
                $"python:{PythonVersion} + pypi:pyannote.audio=={PyannoteVersion},torchcodec=={TorchcodecVersion},soundfile=={SoundfileVersion}"
                + $" + pytorch-cpu:torch=={TorchVersion},torchaudio=={TorchaudioVersion}",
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
