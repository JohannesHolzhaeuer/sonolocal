using System.Globalization;
using System.Text.Json;

namespace Transcribe.Core;

/// <summary>
/// Self-provisions the official Plaud cloud CLI into
/// <c>&lt;base&gt;/tools/plaud-cloud/</c>: a pinned Node.js distribution
/// (nodejs.org) plus the pinned @plaud-ai/cli npm package (npmjs.org), so no
/// system-wide Node installation is needed. When the CLI runs,
/// <see cref="Environment"/> points <c>USERPROFILE</c> at
/// <c>tools/plaud-cloud/home</c>, which redirects the CLI's token store
/// (<c>~/.plaud</c>) into the base directory; the PostHog telemetry is
/// disabled at the same time. All I/O dependencies (download, npm) are
/// injectable, so the whole flow is unit-testable offline.
/// </summary>
public sealed class PlaudCloudToolchain
{
    /// <summary>Pinned Node.js distribution (the LTS line at the time of the pin).</summary>
    public const string NodeVersion = "v26.13.1";

    /// <summary>Pinned @plaud-ai/cli version.</summary>
    public const string CliVersion = "0.3.15";

    /// <summary>Timeout for the npm install (one small package; the registry is the variable).</summary>
    public const int NpmTimeoutMs = 10 * 60 * 1000;

    /// <summary>SHA-256 of the pinned Node.js distribution (from nodejs.org SHASUMS256.txt).</summary>
    public const string NodeSha256 = "e2edda75bfb089654705cf65a13b58933bfd5f57148e8ebda916f58a2474f1f7";

    private static readonly Uri NodeUrl =
        new($"https://nodejs.org/dist/{NodeVersion}/node-{NodeVersion}-win-x64.zip");

    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly SystemDetector.Runner _runner;
    private readonly Action<string> _milestone;

    /// <summary>Base directory for the install (e.g. <c>%APPDATA%\transcribe</c>).</summary>
    public string BaseDir { get; }

    /// <summary>Scratch area for the downloads (default: <c>%TEMP%\transcribe\plaud-cloud</c>).</summary>
    public string BuildArea { get; }

    /// <summary>Directory the CLI installs into (<c>&lt;base&gt;/tools/plaud-cloud</c>).</summary>
    public string ToolDir => Path.Combine(BaseDir, "tools", Tools.PlaudCloud.Name);

    /// <summary>The Node.js distribution folder.</summary>
    public string NodeDir => Path.Combine(ToolDir, "node");

    /// <summary>Directory the npm package installs into (--prefix).</summary>
    public string CliDir => Path.Combine(ToolDir, "cli");

    /// <summary>The node.exe binary.</summary>
    public string NodeExe => Path.Combine(NodeDir, "node.exe");

    /// <summary>The CLI entry point (the file the commands are built from).</summary>
    public string CliEntry => Path.Combine(CliDir, "node_modules", "@plaud-ai", "cli", "dist", "index.js");

    public PlaudCloudToolchain(
        string baseDir,
        string? buildArea = null,
        Provisioner.DownloadFile? downloadFile = null,
        SystemDetector.Runner? runner = null,
        Action<string>? milestone = null)
    {
        BaseDir = baseDir;
        BuildArea = Path.Combine(buildArea ?? Provisioner.DefaultBuildArea(), "plaud-cloud");
        _downloadFile = downloadFile ?? Provisioner.DefaultDownloadFile;
        _runner = runner ?? SystemDetector.DefaultRunner;
        _milestone = milestone ?? (_ => { });
    }

    /// <summary>The installed <c>(node, cli entry)</c> pair, or <see langword="null"/> when not installed.</summary>
    public static (string Node, string Cli)? FindInstalled(string baseDir)
    {
        var node = Path.Combine(baseDir, "tools", Tools.PlaudCloud.Name, "node", "node.exe");
        var cli = Path.Combine(baseDir, "tools", Tools.PlaudCloud.Name, "cli",
            "node_modules", "@plaud-ai", "cli", "dist", "index.js");
        return File.Exists(node) && File.Exists(cli) ? (node, cli) : null;
    }

    /// <summary>Where the CLI's token store lands (inside the tool directory; see <see cref="Environment"/>).</summary>
    public static string TokenFile(string baseDir) =>
        Path.Combine(baseDir, "tools", Tools.PlaudCloud.Name, "home", ".plaud", "tokens.json");

    /// <summary>
    /// Environment for CLI runs: the token store (<c>~/.plaud</c>) is
    /// redirected into the tool directory and the PostHog telemetry is
    /// disabled. The dictionary is merged into the inherited environment by
    /// the runner, so everything else (PATH, ...) is inherited unchanged.
    /// </summary>
    public static IDictionary<string, string> Environment(string baseDir) => new Dictionary<string, string>
    {
        ["USERPROFILE"] = Path.Combine(baseDir, "tools", Tools.PlaudCloud.Name, "home"),
        ["PLAUD_TELEMETRY_DISABLED"] = "1",
    };

    /// <summary>Checks whether the cloud CLI is already installed in the base directory.</summary>
    public ToolStatus Check()
    {
        var manifestPath = Path.Combine(ToolDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return new ToolStatus(Tools.PlaudCloud, false, Detail: "not installed");
        }

        string? version;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            version = document.RootElement.TryGetProperty("version", out var v) ? v.GetString() : "?";
        }
        catch (Exception)
        {
            return new ToolStatus(Tools.PlaudCloud, false, Detail: "manifest unreadable");
        }

        if (FindInstalled(BaseDir) is null)
        {
            return new ToolStatus(Tools.PlaudCloud, false, Detail: "files missing");
        }

        var relative = Path.GetRelativePath(BaseDir, NodeExe).Replace('\\', '/');
        return new ToolStatus(Tools.PlaudCloud, true, Path: relative, Version: version);
    }

    /// <summary>
    /// Makes sure the cloud CLI is installed: the Node.js distribution (when
    /// missing), the npm package (when missing), and the manifest. Never fails
    /// the flow: errors are reported through the milestone stream and a
    /// non-OK <see cref="ToolStatus"/>.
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
            // The downloads are long-running; keep them off the caller's thread.
            await Task.Run(async () =>
            {
                await EnsureNodeAsync().ConfigureAwait(false);
                InstallCli();
                WriteManifest();
            }).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            _milestone($"ERROR plaud-cloud: {exc.Message}");
            return new ToolStatus(Tools.PlaudCloud, false, Detail: exc.Message);
        }

        return Check();
    }

    // -- components ---------------------------------------------------------------

    private async Task EnsureNodeAsync()
    {
        if (File.Exists(NodeExe))
        {
            _milestone("node found (reusing) ...");
            return;
        }

        _milestone($"downloading Node.js {NodeVersion} (~40 MB) ...");
        var archive = Path.Combine(BuildArea, "node.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        Provisioner.TryDelete(archive); // a leftover of an interrupted download
        string sha256;
        try
        {
            sha256 = await _downloadFile(NodeUrl, archive, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download Node.js: {exc.Message}");
        }

        Provisioner.VerifySha256(archive, sha256, NodeSha256, $"node-{NodeVersion}-win-x64.zip");
        Provisioner.DeleteDirectoryTree(NodeDir); // a partial extract from a failed attempt
        Directory.CreateDirectory(ToolDir);
        var extractDir = Path.Combine(BuildArea, "node-extract");
        Provisioner.DeleteDirectoryTree(extractDir);
        Directory.CreateDirectory(extractDir);
        Provisioner.ExtractArchive(archive, extractDir);
        var top = Directory.EnumerateDirectories(extractDir).SingleOrDefault();
        if (top is null)
        {
            throw new ProvisionException("unexpected archive layout for the Node.js distribution");
        }

        Directory.Move(top, NodeDir);
        Provisioner.TryDelete(archive);
        Provisioner.DeleteDirectoryTree(extractDir);
        if (!File.Exists(NodeExe))
        {
            throw new ProvisionException("node.exe not found in the Node.js distribution");
        }

        _milestone("node installed.");
    }

    private void InstallCli()
    {
        if (File.Exists(CliEntry))
        {
            _milestone("plaud cloud CLI found (reusing) ...");
            return;
        }

        // npm ships inside the Node distribution; invoke it through node.exe
        // (npm.cmd cannot be started by CreateProcess without a shell).
        var npmCli = Path.Combine(NodeDir, "node_modules", "npm", "bin", "npm-cli.js");
        if (!File.Exists(npmCli))
        {
            throw new ProvisionException("npm is missing from the Node.js distribution");
        }

        _milestone($"installing the Plaud cloud CLI ({PlaudCloud.NpmPackage}@{CliVersion}) ...");
        Provisioner.DeleteDirectoryTree(CliDir); // a partial install from a failed attempt
        var (rc, output) = _runner(
            [NodeExe, npmCli, "install", "--prefix", CliDir,
             "--no-audit", "--no-fund", "--loglevel", "error",
             $"{PlaudCloud.NpmPackage}@{CliVersion}"],
            Environment(BaseDir),
            NpmTimeoutMs);
        if (rc != 0 || !File.Exists(CliEntry))
        {
            throw new ProvisionException($"the Plaud cloud CLI install failed: {Tail(output)}");
        }

        _milestone("plaud cloud CLI installed.");
    }

    private void WriteManifest()
    {
        var manifest = new Dictionary<string, object?>
        {
            ["tool"] = Tools.PlaudCloud.Name,
            ["version"] = CliVersion,
            ["source"] = $"npm:{PlaudCloud.NpmPackage}@{CliVersion} + nodejs:{NodeVersion}",
            ["installed_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        File.WriteAllText(
            Path.Combine(ToolDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, Provisioner.IndentedJsonOptions) + "\n");
        _milestone("plaud cloud CLI ready.");
    }

    private static string Tail(string output, int maxChars = 500)
    {
        var text = output.Trim();
        return text.Length <= maxChars ? text : "..." + text[^maxChars..];
    }
}
