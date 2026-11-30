using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class PlaudCloudToolchainTests
{
    private const string NodeTop = "node-v26.13.1-win-x64";

    /// <summary>The node zip carries the distribution in one top-level folder.</summary>
    private static void WriteNodeZip(string dest) => Zip.Create(dest, NodeTop,
        ("node.exe", "node"),
        ("node_modules/npm/bin/npm-cli.js", "npm"),
        ("LICENSE", "MIT"));

    /// <summary>Emulates npm: creates the CLI entry point under the --prefix.</summary>
    private sealed class FakeRunner
    {
        public List<string[]> Commands { get; } = [];
        public List<IDictionary<string, string>?> Environments { get; } = [];
        public List<int> Timeouts { get; } = [];

        public int NpmExit { get; set; }
        public string NpmOutput { get; set; } = "";
        public bool NpmCreatesEntry { get; set; } = true;

        public (int, string) Run(string[] command, IDictionary<string, string>? environment, int timeoutMs)
        {
            Commands.Add(command);
            Environments.Add(environment);
            Timeouts.Add(timeoutMs);
            var name = Path.GetFileNameWithoutExtension(command[0]);
            if (name is not "node")
            {
                throw new InvalidOperationException($"unexpected command {name}");
            }

            if (NpmExit == 0 && NpmCreatesEntry)
            {
                var prefix = command[Array.IndexOf(command, "--prefix") + 1];
                var entry = Path.Combine(prefix, "node_modules", "@plaud-ai", "cli", "dist", "index.js");
                Directory.CreateDirectory(Path.GetDirectoryName(entry)!);
                File.WriteAllText(entry, "cli");
            }

            return (NpmExit, NpmOutput);
        }
    }

    private static (PlaudCloudToolchain Chain, FakeRunner Runner, List<string> Milestones) Create(
        TempDir baseDir, TempDir area,
        Provisioner.DownloadFile? download = null)
    {
        var runner = new FakeRunner();
        var milestones = new List<string>();
        var chain = new PlaudCloudToolchain(baseDir.Path, area.Path, download ?? NodeDownload(), runner.Run, milestones.Add);
        return (chain, runner, milestones);
    }

    private static Provisioner.DownloadFile NodeDownload() => (uri, dest, _, _) =>
    {
        if (uri.ToString().Contains("nodejs.org", StringComparison.Ordinal) is false)
        {
            throw new HttpRequestException($"unexpected download {uri}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        WriteNodeZip(dest);
        return Task.FromResult(PlaudCloudToolchain.NodeSha256);
    };

    private static void InstallFake(TempDir baseDir)
    {
        var toolDir = Path.Combine(baseDir.Path, "tools", "plaud-cloud");
        Directory.CreateDirectory(Path.Combine(toolDir, "node"));
        File.WriteAllText(Path.Combine(toolDir, "node", "node.exe"), "node");
        var entry = Path.Combine(toolDir, "cli", "node_modules", "@plaud-ai", "cli", "dist", "index.js");
        Directory.CreateDirectory(Path.GetDirectoryName(entry)!);
        File.WriteAllText(entry, "cli");
        File.WriteAllText(Path.Combine(toolDir, "manifest.json"), """{"tool": "plaud-cloud", "version": "0.3.15"}""");
    }

    // -- check / find / environment ------------------------------------------------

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
        Assert.Equal("tools/plaud-cloud/node/node.exe", status.Path);
        Assert.Equal("0.3.15", status.Version);
    }

    [Fact]
    public void Check_UnreadableManifest()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        Directory.CreateDirectory(Path.Combine(baseDir.Path, "tools", "plaud-cloud"));
        File.WriteAllText(Path.Combine(baseDir.Path, "tools", "plaud-cloud", "manifest.json"), "{broken");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("manifest unreadable", status.Detail);
    }

    [Fact]
    public void Check_MissingFiles()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var toolDir = Path.Combine(baseDir.Path, "tools", "plaud-cloud");
        Directory.CreateDirectory(toolDir);
        File.WriteAllText(Path.Combine(toolDir, "manifest.json"), """{"version": "0.3.15"}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.False(status.Ok);
        Assert.Equal("files missing", status.Detail);
    }

    [Fact]
    public void Check_MissingVersionShowsQuestionMark()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        File.WriteAllText(
            Path.Combine(baseDir.Path, "tools", "plaud-cloud", "manifest.json"),
            """{"tool": "plaud-cloud"}""");
        var status = Create(baseDir, area).Chain.Check();
        Assert.True(status.Ok);
        Assert.Equal("?", status.Version);
    }

    [Fact]
    public void FindInstalled_FoundOrNull()
    {
        using var baseDir = new TempDir();
        Assert.Null(PlaudCloudToolchain.FindInstalled(baseDir.Path));
        InstallFake(baseDir);
        var installed = PlaudCloudToolchain.FindInstalled(baseDir.Path);
        Assert.NotNull(installed);
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "plaud-cloud", "node", "node.exe"), installed!.Value.Node);
        Assert.Equal(
            Path.Combine(baseDir.Path, "tools", "plaud-cloud", "cli", "node_modules", "@plaud-ai", "cli", "dist", "index.js"),
            installed.Value.Cli);
    }

    [Fact]
    public void FindInstalled_NodeWithoutTheCliPackageIsNull()
    {
        using var baseDir = new TempDir();
        var nodeDir = Path.Combine(baseDir.Path, "tools", "plaud-cloud", "node");
        Directory.CreateDirectory(nodeDir);
        File.WriteAllText(Path.Combine(nodeDir, "node.exe"), "node");
        Assert.Null(PlaudCloudToolchain.FindInstalled(baseDir.Path));
    }

    [Fact]
    public void Environment_RedirectsTheTokenStoreAndDisablesTelemetry()
    {
        using var baseDir = new TempDir();
        var environment = PlaudCloudToolchain.Environment(baseDir.Path);
        Assert.Equal(
            Path.Combine(baseDir.Path, "tools", "plaud-cloud", "home"),
            environment["USERPROFILE"]);
        Assert.Equal("1", environment["PLAUD_TELEMETRY_DISABLED"]);
        Assert.Equal(
            Path.Combine(environment["USERPROFILE"], ".plaud", "tokens.json"),
            PlaudCloudToolchain.TokenFile(baseDir.Path));
    }

    [Fact]
    public void Constructor_DefaultsPointAtTheBuildArea()
    {
        using var baseDir = new TempDir();
        var chain = new PlaudCloudToolchain(baseDir.Path);
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "plaud-cloud"), chain.ToolDir);
        Assert.EndsWith(Path.Combine("transcribe", "plaud-cloud"), chain.BuildArea);
    }

    // -- ensure ---------------------------------------------------------------------

    [Fact]
    public async Task EnsureAsync_HappyPath_InstallsNodeAndCli()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, milestones) = Create(baseDir, area);
        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.True(File.Exists(chain.NodeExe));
        Assert.True(File.Exists(chain.CliEntry));
        Assert.True(File.Exists(Path.Combine(chain.ToolDir, "manifest.json")));
        // the npm install ran through node.exe with the pinned package and the CLI environment
        Assert.Single(runner.Commands);
        var command = runner.Commands[0];
        Assert.Equal(chain.NodeExe, command[0]);
        Assert.EndsWith(Path.Combine("node_modules", "npm", "bin", "npm-cli.js"), command[1]);
        Assert.Equal("install", command[2]);
        Assert.Contains("--no-audit", command);
        Assert.Contains($"{PlaudCloud.NpmPackage}@{PlaudCloudToolchain.CliVersion}", command);
        Assert.Equal(PlaudCloudToolchain.NpmTimeoutMs, runner.Timeouts[0]);
        var environment = runner.Environments[0]!;
        Assert.Equal(Path.Combine(baseDir.Path, "tools", "plaud-cloud", "home"), environment["USERPROFILE"]);
        Assert.Equal("1", environment["PLAUD_TELEMETRY_DISABLED"]);
        var manifest = File.ReadAllText(Path.Combine(chain.ToolDir, "manifest.json"));
        Assert.Contains(PlaudCloudToolchain.CliVersion, manifest);
        Assert.Contains(PlaudCloudToolchain.NodeVersion, manifest);
        var log = string.Join('\n', milestones);
        Assert.Contains("downloading Node.js", log);
        Assert.Contains("node installed.", log);
        Assert.Contains("installing the Plaud cloud CLI", log);
        Assert.Contains("plaud cloud CLI installed.", log);
        // the download archive is cleaned up
        Assert.False(File.Exists(Path.Combine(area.Path, "plaud-cloud", "node.zip")));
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
    public async Task EnsureAsync_ReusesTheCachedNodeDistribution()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        // node is already there (e.g. from an interrupted run); only the npm install runs
        var nodeDir = Path.Combine(baseDir.Path, "tools", "plaud-cloud", "node");
        Directory.CreateDirectory(Path.Combine(nodeDir, "node_modules", "npm", "bin"));
        File.WriteAllText(Path.Combine(nodeDir, "node.exe"), "node");
        File.WriteAllText(Path.Combine(nodeDir, "node_modules", "npm", "bin", "npm-cli.js"), "npm");

        var (chain, runner, milestones) = Create(
            baseDir, area,
            download: (_, _, _, _) => throw new HttpRequestException("must not download"));
        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.Single(runner.Commands);
        Assert.Contains("node found (reusing) ...", milestones);
    }

    [Fact]
    public async Task EnsureAsync_ReusesTheCachedCliPackage()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        InstallFake(baseDir);
        Provisioner.TryDelete(Path.Combine(baseDir.Path, "tools", "plaud-cloud", "manifest.json"));

        var (chain, runner, milestones) = Create(
            baseDir, area,
            download: (_, _, _, _) => throw new HttpRequestException("must not download"));
        var status = await chain.EnsureAsync();

        Assert.True(status.Ok);
        Assert.Empty(runner.Commands);
        Assert.Contains("plaud cloud CLI found (reusing) ...", milestones);
        Assert.Contains("plaud cloud CLI ready.", milestones);
        Assert.True(File.Exists(Path.Combine(chain.ToolDir, "manifest.json")));
    }

    [Fact]
    public async Task EnsureAsync_NodeDownloadFailure()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _, milestones) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                throw new HttpRequestException("offline");
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("could not download Node.js: offline", status.Detail);
        Assert.Contains("ERROR plaud-cloud:", string.Join('\n', milestones));
    }

    [Fact]
    public async Task EnsureAsync_UnexpectedNodeLayout()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _, _) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                Zip.CreateFlat(dest, ("node.exe", "node"));
                return Task.FromResult(PlaudCloudToolchain.NodeSha256);
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("unexpected archive layout for the Node.js distribution", status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_NodeZipWithoutNodeExe()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _, _) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                Zip.Create(dest, NodeTop, ("LICENSE", "MIT")); // the right layout, but no node.exe
                return Task.FromResult(PlaudCloudToolchain.NodeSha256);
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("node.exe not found in the Node.js distribution", status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_MissingNpm()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _, _) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                Zip.Create(dest, NodeTop, ("node.exe", "node")); // no npm
                return Task.FromResult(PlaudCloudToolchain.NodeSha256);
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("npm is missing from the Node.js distribution", status.Detail);
    }

    [Theory]
    [InlineData(1, "npmerr", true, "the Plaud cloud CLI install failed: npmerr")]
    [InlineData(0, "", false, "the Plaud cloud CLI install failed:")]
    public async Task EnsureAsync_NpmFailure(int exit, string output, bool createsEntry, string message)
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, _) = Create(baseDir, area);
        runner.NpmExit = exit;
        runner.NpmOutput = output;
        runner.NpmCreatesEntry = createsEntry;
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains(message, status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_NpmFailureTruncatesLongOutput()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, runner, _) = Create(baseDir, area);
        runner.NpmExit = 1;
        runner.NpmOutput = new string('z', 600);
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.StartsWith("the Plaud cloud CLI install failed: ...", status.Detail);
    }

    [Fact]
    public async Task EnsureAsync_ChecksumMismatchFails()
    {
        using var baseDir = new TempDir();
        using var area = new TempDir();
        var (chain, _, milestones) = Create(
            baseDir, area,
            download: (uri, dest, _, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                WriteNodeZip(dest);
                return Task.FromResult("deadbeef");
            });
        var status = await chain.EnsureAsync();
        Assert.False(status.Ok);
        Assert.Contains("checksum mismatch for", status.Detail);
        Assert.Contains("ERROR plaud-cloud:", string.Join('\n', milestones));
    }
}
