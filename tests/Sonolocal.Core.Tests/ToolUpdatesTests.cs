using System.Net;
using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

public class ToolUpdatesTests
{
    private static void Install(TempDir dir, string tool, string version)
    {
        var binary = tool == "whisper" ? "whisper-cli.exe" : "llama-cli.exe";
        dir.CreateFile($"tools/{tool}/{binary}");
        dir.CreateFile($"tools/{tool}/manifest.json", $"{{\"version\": \"{version}\"}}");
    }

    private static string Release(string tag) =>
        $"[{{\"tag_name\": \"{tag}\", \"draft\": false, \"assets\": []}}]";

    private static readonly SystemInfo Machine = new("windows", "x86_64", 8, 16L << 30, []);

    private static void InstallPyannote(TempDir dir, string python)
    {
        dir.CreateFile("tools/pyannote/venv/Scripts/python.exe");
        dir.CreateFile("tools/pyannote/diarize.py");
        dir.CreateFile("tools/pyannote/manifest.json",
            $$"""{"version": "{{PyannoteToolchain.PyannoteVersion}}", "engine": "{{PyannoteToolchain.Engine}}", "python": "{{python}}"}""");
    }

    /// <summary>Python feeds that offer the given release: every package has a cp314 wheel, ONNX Runtime's newest release is the pinned one.</summary>
    private static Func<string, Task<string>> PythonFeeds(string python) => url => Task.FromResult(url switch
    {
        _ when url.StartsWith("https://pypi.org/", StringComparison.Ordinal) =>
            """{"info": {"version": "1.24.4"}, "urls": [{"filename": "pkg-1.24.4-cp314-cp314-win_amd64.whl"}]}""",
        PythonReleaseResolver.PythonListingUrl => $"<a href=\"{python}/\">{python}/</a>",
        _ => $"<a href=\"python-{python}-amd64.exe\">installer</a>",
    });

    [Fact]
    public async Task CheckAsync_ReportsANewerPythonForTheInstalledPipeline()
    {
        using var dir = new TempDir();
        InstallPyannote(dir, PyannoteToolchain.ModernPythonVersion);
        var provisioner = new Provisioner(dir.Path, fetchJson: _ => throw new HttpRequestException("offline"));

        var updates = await new ToolUpdateChecker(provisioner, Machine, PythonFeeds("3.14.11")).CheckAsync([Tools.Pyannote]);

        var update = Assert.Single(updates);
        Assert.Equal(Tools.Pyannote, update.Spec);
        Assert.Equal(PyannoteToolchain.ModernPythonVersion, update.InstalledVersion);
        Assert.Equal("3.14.11", update.LatestVersion);
        Assert.Equal("Python", update.Component);
        Assert.Equal("pyannote (Python): 3.14.7 → 3.14.11", update.Describe());
    }

    [Fact]
    public async Task CheckAsync_SkipsAMissingUpToDateOrOfflinePipeline()
    {
        using var dir = new TempDir();
        var urls = new List<string>();
        Task<string> Offline(string url)
        {
            urls.Add(url);
            throw new HttpRequestException("offline");
        }

        var provisioner = new Provisioner(dir.Path, fetchJson: _ => throw new HttpRequestException("offline"));

        // not installed: the Python feeds are not read at all
        Assert.Empty(await new ToolUpdateChecker(provisioner, Machine, Offline).CheckAsync([Tools.Pyannote]));
        Assert.Empty(urls);

        // installed at the newest release the feeds offer
        InstallPyannote(dir, "3.14.11");
        Assert.Empty(await new ToolUpdateChecker(provisioner, Machine, PythonFeeds("3.14.11")).CheckAsync([Tools.Pyannote]));

        // installed at the baseline while offline: the baseline is never an update
        InstallPyannote(dir, PyannoteToolchain.ModernPythonVersion);
        Assert.Empty(await new ToolUpdateChecker(provisioner, Machine, Offline).CheckAsync([Tools.Pyannote]));
    }

    [Fact]
    public void Describe_NamesTheToolAndItsComponent()
    {
        Assert.Equal("whisper: b520 → b521", new ToolUpdate(Tools.Whisper, "b520", "b521").Describe());
        Assert.Equal("pyannote (Python): 3.14.7 → 3.14.11", new ToolUpdate(Tools.Pyannote, "3.14.7", "3.14.11", "Python").Describe());
    }

    [Fact]
    public async Task CheckAsync_ReportsUpdatesForInstalledDefaultTools()
    {
        using var dir = new TempDir();
        Install(dir, "whisper", "b520");
        Install(dir, "llama", "b100");
        var provisioner = new Provisioner(dir.Path, fetchJson: url =>
            Task.FromResult(Release(url.Contains("whisper.cpp", StringComparison.Ordinal) ? "b521" : "b101")));

        var updates = await new ToolUpdateChecker(provisioner).CheckAsync();

        Assert.Equal(2, updates.Count);
        Assert.Equal(Tools.Whisper, updates[0].Spec);
        Assert.Equal("b520", updates[0].InstalledVersion);
        Assert.Equal("b521", updates[0].LatestVersion);
        Assert.Equal(Tools.Llama, updates[1].Spec);
        Assert.Equal("b100", updates[1].InstalledVersion);
        Assert.Equal("b101", updates[1].LatestVersion);
    }

    [Fact]
    public async Task CheckAsync_SkipsMissingToolsAndUpToDateVersions()
    {
        using var dir = new TempDir();
        Install(dir, "whisper", "src-b521");
        var urls = new List<string>();
        var provisioner = new Provisioner(dir.Path, fetchJson: url =>
        {
            urls.Add(url);
            return Task.FromResult(Release("b520"));
        });

        var updates = await new ToolUpdateChecker(provisioner).CheckAsync();

        Assert.Empty(updates);
        var url = Assert.Single(urls);
        Assert.Contains("whisper.cpp", url);
    }

    [Fact]
    public async Task CheckAsync_UsesAPlaceholderForAnUnknownInstalledVersion()
    {
        using var dir = new TempDir();
        Install(dir, "whisper", "b1");
        dir.CreateFile("tools/whisper/manifest.json", "{\"version\": null}");
        var provisioner = new Provisioner(dir.Path, fetchJson: _ => Task.FromResult(Release("b2")));

        var update = Assert.Single(await new ToolUpdateChecker(provisioner).CheckAsync([Tools.Whisper]));

        Assert.Equal("?", update.InstalledVersion);
    }

    [Fact]
    public async Task CheckAsync_IgnoresPrereleases()
    {
        using var dir = new TempDir();
        Install(dir, "whisper", "b1");
        const string json = """
            [
              {"tag_name": "b2", "draft": false, "prerelease": true, "assets": []},
              {"tag_name": "b1", "draft": false, "prerelease": false, "assets": []}
            ]
            """;
        var provisioner = new Provisioner(dir.Path, fetchJson: _ => Task.FromResult(json));

        Assert.Empty(await new ToolUpdateChecker(provisioner).CheckAsync());
    }

    [Fact]
    public async Task CheckAsync_AFailingFeedDoesNotStopTheOtherTools()
    {
        using var dir = new TempDir();
        Install(dir, "whisper", "b1");
        Install(dir, "llama", "b1");
        var provisioner = new Provisioner(dir.Path, fetchJson: url =>
            url.Contains("whisper.cpp", StringComparison.Ordinal)
                ? throw new HttpRequestException("offline")
                : Task.FromResult(Release("b2")));

        var updates = await new ToolUpdateChecker(provisioner).CheckAsync([Tools.Whisper, Tools.Llama]);

        var update = Assert.Single(updates);
        Assert.Equal(Tools.Llama, update.Spec);
        Assert.Equal("b2", update.LatestVersion);
    }

    [Theory]
    [InlineData("b521", "b520", true)]
    [InlineData("b519", "b520", false)]
    [InlineData("b520", "src-b520", false)]
    [InlineData("B520", "b520", false)]
    [InlineData("v1.10.0", "v1.9.0", true)]
    [InlineData("v1.9.0", "1.10.0", false)]
    [InlineData("1.0.0", "v1.0.0", false)]
    [InlineData("b1", "", true)]
    [InlineData("other", "src-custom", false)]
    [InlineData("v1.9.5", "b520", false)]
    [InlineData("b521", "v1.9.5", false)]
    public void IsNewerVersion_ComparesBuildAndSemverTags(string latest, string installed, bool expected)
    {
        Assert.Equal(expected, ToolUpdateChecker.IsNewerVersion(latest, installed));
    }
}
