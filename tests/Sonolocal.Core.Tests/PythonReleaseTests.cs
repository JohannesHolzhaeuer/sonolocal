using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

public class PythonReleaseTests
{
    /// <summary>
    /// A fake network: the pages the resolver fetches, keyed by URL; an
    /// unknown URL fails like an offline machine.
    /// </summary>
    private sealed class Feeds
    {
        private readonly Dictionary<string, string> _pages = [];

        public List<string> Urls { get; } = [];

        public Task<string> Fetch(string url)
        {
            Urls.Add(url);
            return _pages.TryGetValue(url, out var page)
                ? Task.FromResult(page)
                : throw new HttpRequestException($"no page for {url}");
        }

        public Feeds Page(string url, string body)
        {
            _pages[url] = body;
            return this;
        }

        /// <summary>PyPI's JSON description of one pinned release.</summary>
        public Feeds Release(string package, string version, params string[] files) =>
            Page(PythonReleaseResolver.PyPiUrl(package, version), Json(version, files));

        /// <summary>PyPI's JSON description of the newest release (its "urls" are that release's files).</summary>
        public Feeds Latest(string package, string version, params string[] files) =>
            Page(PythonReleaseResolver.PyPiUrl(package), Json(version, files));

        private static string Json(string version, string[] files) =>
            $$"""{"info": {"version": "{{version}}"}, "urls": [{{string.Join(",", files.Select(f => $$"""{"filename": "{{f}}"}"""))}}]}""";
    }

    private static string Wheel(string name, string version, string python, string abi, string platform = "win_amd64") =>
        $"{name}-{version}-{python}-{abi}-{platform}.whl";

    private static string Cp(int minor, string abi = "", string platform = "win_amd64") =>
        Wheel("pkg", "1.0", $"cp3{minor}", abi.Length == 0 ? $"cp3{minor}" : abi, platform);

    /// <summary>The Windows x64 wheels of a package for the given minors, plus its other platforms and its source.</summary>
    private static string[] CpWheels(params int[] minors) =>
        [
            .. minors.Select(m => Cp(m)),
            Cp(14, platform: "manylinux_2_28_x86_64"),
            Cp(14, platform: "macosx_14_0_arm64"),
            "pkg-1.0.tar.gz",
        ];

    /// <summary>python.org's listing with the given release directories.</summary>
    private static string Listing(params string[] versions) =>
        "<html><head><title>Index of /ftp/python/</title></head><body><hr><pre>" + Environment.NewLine
        + string.Join(Environment.NewLine, versions.Select(v => $"<a href=\"{v}/\">{v}/</a>"))
        + Environment.NewLine + "<a href=\"?C=N;O=D\">sorted by name</a></pre></body></html>";

    private static string Directory(string version, bool installer = true) =>
        installer
            ? $"<a href=\"python-{version}-amd64.exe\">python-{version}-amd64.exe</a><a href=\"python-{version}-embed-amd64.zip\">zip</a>"
            : $"<a href=\"Python-{version}.tgz\">source</a>";

    /// <summary>The wheels of a dependency as published today: numpy, scipy and kaldi-native-fbank ship cp314 and cp315 wheels, PyAV a stable-ABI wheel, the rest is pure.</summary>
    private static string[] Wheels(string name, string version) => name switch
    {
        "av" => [Wheel(name, version, "cp312", "abi3"), Wheel(name, version, "cp314", "cp314t"), $"{name}-{version}.tar.gz"],
        "huggingface_hub" or "pyannote.core" => [Wheel(name, version, "py3", "none", "any")],
        _ => CpWheels(14, 15),
    };

    /// <summary>
    /// The feeds as they look at the time of writing: the newest ONNX
    /// Runtime (1.32.0) ships cp311 to cp314 wheels, the pinned 1.24.4 as
    /// well; python.org lists 3.14.0 to 3.14.11 and 3.15.0 to 3.15.3 with
    /// Windows installers.
    /// </summary>
    private static Feeds Today(string runtime = "onnxruntime")
    {
        var feeds = new Feeds();
        foreach (var (name, version) in PyannoteToolchain.PipelineDependencies)
        {
            feeds.Release(name, version, Wheels(name, version));
        }

        feeds.Latest(runtime, "1.32.0", CpWheels(11, 12, 13, 14));
        feeds.Release(runtime, PyannoteToolchain.OnnxRuntimeVersion, CpWheels(11, 12, 13, 14));
        feeds.Page(PythonReleaseResolver.PythonListingUrl,
            Listing("2.7.18", "3.13.0", "3.13.9", "3.14.0", "3.14.7", "3.14.10", "3.14.11", "3.15.0", "3.15.0rc1", "3.15.3"));
        foreach (var version in new[] { "3.13.0", "3.13.9", "3.14.0", "3.14.7", "3.14.10", "3.14.11", "3.15.0", "3.15.3" })
        {
            feeds.Page(PythonReleaseResolver.PythonFilesUrl(version), Directory(version));
        }

        return feeds;
    }

    // -- wheel support -------------------------------------------------------------------

    [Theory]
    [InlineData(3, 13, false)]
    [InlineData(3, 14, true)]
    [InlineData(3, 15, false)]
    public void WheelSupport_AnOrdinaryWheelSupportsExactlyItsMinor(int major, int minor, bool expected)
    {
        var support = WheelSupport.Of([Cp(14)]);
        Assert.Equal(expected, support.Supports((major, minor)));
    }

    [Theory]
    [InlineData("cp310-cp310", 3, 10, true)]
    [InlineData("cp310-cp310", 3, 1, false)]
    [InlineData("cp27-cp27", 2, 7, true)]
    [InlineData("cp314-cp314", 3, 14, true)]
    [InlineData("cp314-cp314", 3, 1, false)]
    public void WheelSupport_ATagsMinorIsTheDigitsAfterTheMajorDigit(string tags, int major, int minor, bool expected)
    {
        var support = WheelSupport.Of([$"pkg-1.0-{tags}-win_amd64.whl"]);
        Assert.Equal(expected, support.Supports((major, minor)));
    }

    [Theory]
    [InlineData(3, 11, false)]
    [InlineData(3, 12, true)]
    [InlineData(3, 14, true)]
    [InlineData(3, 15, true)]
    public void WheelSupport_AStableAbiWheelSupportsItsMinorAndNewer(int major, int minor, bool expected)
    {
        var support = WheelSupport.Of([Wheel("av", "19.0.2", "cp312", "abi3")]);
        Assert.Equal(expected, support.Supports((major, minor)));
    }

    [Fact]
    public void WheelSupport_APureWheelSupportsEveryMinor()
    {
        var support = WheelSupport.Of([Wheel("pyannote.core", "6.1.0", "py3", "none", "any")]);
        Assert.All(new[] { (3, 9), (3, 14), (4, 0) }, minor => Assert.True(support.Supports(minor)));
        Assert.Empty(support.Minors);
    }

    [Fact]
    public void WheelSupport_IgnoresWhatDoesNotRunOnWindowsX64()
    {
        // the free-threaded interpreter, other platforms, a pure wheel with an ABI, other tags, non-wheels and malformed names
        var support = WheelSupport.Of([
            Cp(14, "cp314t"),
            Cp(14, platform: "manylinux_2_28_x86_64"),
            Wheel("pkg", "1.0", "py3", "cp314", "any"),
            Wheel("pkg", "1.0", "pp3", "none", "any"),
            Wheel("pkg", "1.0", "cp", "cp", "win_amd64"),
            Wheel("pkg", "1.0", "py2", "none", "any"),
            "pkg-1.0.tar.gz",
            "a-b.whl",
            "a-b-c-d-e-f-g-h.whl",
        ]);
        Assert.False(support.Supports((3, 14)));
        Assert.False(support.Supports((0, 3)));
        Assert.Empty(support.Minors);
    }

    [Fact]
    public void WheelSupport_AFreeThreadedWheelDoesNotSupportTheOrdinaryInterpreter()
    {
        Assert.False(WheelSupport.Of([Wheel("av", "19.1.0", "cp314", "cp314t")]).Supports((3, 14)));
    }

    [Fact]
    public void WheelSupport_CompoundTagsCountForEachPart()
    {
        // "cp313.cp314-cp313.cp314-win_amd64" installs on both minors
        var support = WheelSupport.Of([
            Wheel("pkg", "1.0", "cp313.cp314", "cp313.cp314"),
            Wheel("pkg", "1.0", "cp312.abi3", "abi3"),
        ]);
        Assert.True(support.Supports((3, 13)));
        Assert.True(support.Supports((3, 14)));
        Assert.True(support.Supports((3, 15)));
        Assert.Equal([(3, 12), (3, 13), (3, 14)], support.Minors.OrderBy(m => m.Minor));
    }

    [Fact]
    public void WheelSupport_ABuildTagDoesNotChangeTheTags()
    {
        var support = WheelSupport.Of(["pkg-1.0-1-cp314-cp314-win_amd64.whl"]);
        Assert.True(support.Supports((3, 14)));
        Assert.Equal([(3, 14)], support.Minors);
    }

    [Fact]
    public void WheelSupport_TheSmallestStableAbiMinorWins()
    {
        var support = WheelSupport.Of([Wheel("pkg", "1.0", "cp314", "abi3"), Wheel("pkg", "1.0", "cp312", "abi3")]);
        Assert.True(support.Supports((3, 12)));
        Assert.Equal([(3, 12)], support.Minors);
    }

    [Theory]
    [InlineData(4, 0, 3, 14, true)]
    [InlineData(2, 9, 3, 14, false)]
    [InlineData(3, 15, 3, 14, true)]
    [InlineData(3, 14, 3, 14, true)]
    [InlineData(3, 13, 3, 14, false)]
    public void AtLeast_ComparesMajorThenMinor(int major, int minor, int otherMajor, int otherMinor, bool expected)
    {
        Assert.Equal(expected, WheelSupport.AtLeast((major, minor), (otherMajor, otherMinor)));
    }

    // -- static helpers ------------------------------------------------------------------

    [Theory]
    [InlineData("onnxruntime", "cpu")]
    [InlineData("onnxruntime-gpu", "cuda")]
    [InlineData("onnxruntime-directml", "directml")]
    public void OnnxRuntimePackage_FollowsTheDevice(string expected, string device)
    {
        Assert.Equal(expected, PythonReleaseResolver.OnnxRuntimePackage(device));
    }

    [Fact]
    public void Urls_AreTheFeedsAddresses()
    {
        Assert.Equal("https://pypi.org/pypi/numpy/json", PythonReleaseResolver.PyPiUrl("numpy"));
        Assert.Equal("https://pypi.org/pypi/numpy/2.5.5/json", PythonReleaseResolver.PyPiUrl("numpy", "2.5.5"));
        Assert.Equal("https://www.python.org/ftp/python/3.14.11/", PythonReleaseResolver.PythonFilesUrl("3.14.11"));
        Assert.Equal(
            "https://www.python.org/ftp/python/3.14.11/python-3.14.11-amd64.exe",
            new PythonRelease("3.14.11", "1.24.4").InstallerUrl.ToString());
    }

    [Fact]
    public void ListedVersions_ReadsTheFinalReleaseDirectories()
    {
        var versions = PythonReleaseResolver.ListedVersions(
            "<a href=\"../\">../</a><a href=\"3.14.11/\">3.14.11/</a><a href=\"3.15.0rc1/\">3.15.0rc1/</a><a href=\"3.15.3/\">3.15.3/</a><a href=\"3.14.11/python-3.14.11-amd64.exe\">exe</a>");
        Assert.Equal(["3.14.11", "3.15.3"], versions);
    }

    [Fact]
    public void HasWindowsInstaller_MatchesTheExactVersionOnly()
    {
        var html = Directory("3.14.1");
        Assert.True(PythonReleaseResolver.HasWindowsInstaller(html, "3.14.1"));
        Assert.False(PythonReleaseResolver.HasWindowsInstaller(html, "3.14.11"));
        Assert.False(PythonReleaseResolver.HasWindowsInstaller(Directory("3.14.1", installer: false), "3.14.1"));
    }

    [Theory]
    [InlineData("1.24.4", true, "1.33.0", true, "1.24.4")]
    [InlineData("1.24.4", false, "1.33.0", true, "1.33.0")]
    [InlineData("1.24.4", false, "1.33.0", false, null)]
    [InlineData("1.24.4", false, null, false, null)]
    public void OnnxRuntimeFor_PrefersThePinnedRelease(string pinned, bool pinnedSupports, string? newest, bool newestSupports, string? expected)
    {
        var minor = (3, 15);
        var pinnedWheels = WheelSupport.Of(pinnedSupports ? [Cp(15)] : [Cp(14)]);
        var newestWheels = WheelSupport.Of(newestSupports ? [Cp(15)] : [Cp(14)]);
        Assert.Equal(expected, PythonReleaseResolver.OnnxRuntimeFor(pinned, newest, pinnedWheels, newestWheels, minor));
    }

    [Fact]
    public void Authenticode_ThePythonSoftwareFoundationIsNamedInTheSigner()
    {
        Assert.True(Authenticode.IsPythonSoftwareFoundation("CN=Python Software Foundation, O=Python Software Foundation, L=Beaverton, S=Oregon, C=US"));
        Assert.True(Authenticode.IsPythonSoftwareFoundation("Python Software Foundation"));
        Assert.False(Authenticode.IsPythonSoftwareFoundation("CN=Someone Else, O=Python Software Foundation Fans"));
        Assert.False(Authenticode.IsPythonSoftwareFoundation("CN=Python Software Foundation Fans"));
        Assert.False(Authenticode.IsPythonSoftwareFoundation(""));
        Assert.False(Authenticode.IsPythonSoftwareFoundation(null));
    }

    // -- resolution -----------------------------------------------------------------------

    [Fact]
    public async Task Resolve_Today_TakesTheNewestPatchOfTheSharedMinorAndThePinnedRuntime()
    {
        var feeds = Today();

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(new PythonRelease("3.14.11", PyannoteToolchain.OnnxRuntimeVersion), release);
        // the runtime's newest and pinned releases, the pinned dependencies, the listing and the chosen release's directory
        Assert.Equal([
            PythonReleaseResolver.PyPiUrl("onnxruntime"),
            PythonReleaseResolver.PyPiUrl("onnxruntime", PyannoteToolchain.OnnxRuntimeVersion),
            .. PyannoteToolchain.PipelineDependencies.Select(d => PythonReleaseResolver.PyPiUrl(d.Name, d.Version)),
            PythonReleaseResolver.PythonListingUrl,
            PythonReleaseResolver.PythonFilesUrl("3.14.11"),
        ], feeds.Urls);
    }

    [Theory]
    [InlineData("cuda", "onnxruntime-gpu")]
    [InlineData("directml", "onnxruntime-directml")]
    public async Task Resolve_UsesTheDevicesRuntimeFeed(string device, string package)
    {
        var feeds = Today(package);

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync(device);

        Assert.Equal(new PythonRelease("3.14.11", PyannoteToolchain.OnnxRuntimeVersion), release);
        Assert.Contains(PythonReleaseResolver.PyPiUrl(package), feeds.Urls);
        Assert.DoesNotContain(PythonReleaseResolver.PyPiUrl("onnxruntime"), feeds.Urls);
    }

    [Fact]
    public async Task Resolve_OnlyThePinnedRuntimeIsFetchedWhenItIsTheNewest()
    {
        var feeds = Today();
        feeds.Latest("onnxruntime", PyannoteToolchain.OnnxRuntimeVersion, CpWheels(14));

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(new PythonRelease("3.14.11", PyannoteToolchain.OnnxRuntimeVersion), release);
        Assert.Single(feeds.Urls, u => u == PythonReleaseResolver.PyPiUrl("onnxruntime"));
    }

    [Fact]
    public async Task Resolve_AMinorANewerRuntimeOpens_MovesThePipelineWithIt()
    {
        var feeds = Today();
        // ONNX Runtime 1.33.0 ships cp315 wheels beside the cp314 ones
        feeds.Latest("onnxruntime", "1.33.0", CpWheels(11, 12, 13, 14, 15));

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(new PythonRelease("3.15.3", "1.33.0"), release);
        Assert.Contains(PythonReleaseResolver.PythonFilesUrl("3.15.3"), feeds.Urls);
    }

    [Fact]
    public async Task Resolve_AMinorADependencyLacks_StaysWithTheOlderMinor()
    {
        var feeds = Today();
        feeds.Latest("onnxruntime", "1.33.0", CpWheels(14, 15, 16));
        feeds.Release("numpy", "2.5.5", CpWheels(14, 15)); // no cp316

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(new PythonRelease("3.15.3", "1.33.0"), release);
    }

    [Fact]
    public async Task Resolve_ANewMajorIsNotTaken()
    {
        var feeds = Today();
        feeds.Latest("onnxruntime", "2.0.0", [Cp(14), Wheel("pkg", "1.0", "cp40", "cp40"), "pkg-1.0.tar.gz"]);
        foreach (var (name, version) in PyannoteToolchain.PipelineDependencies)
        {
            feeds.Release(name, version, name switch
            {
                "av" => [Wheel(name, version, "cp312", "abi3")],
                "huggingface_hub" or "pyannote.core" => [Wheel(name, version, "py3", "none", "any")],
                _ => [Cp(14), Wheel(name, version, "cp40", "cp40"), $"{name}-{version}.tar.gz"],
            });
        }

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(new PythonRelease("3.14.11", PyannoteToolchain.OnnxRuntimeVersion), release);
    }

    [Fact]
    public async Task Resolve_ASourceOnlyNewestRelease_FallsBackToTheNewestOneWithAnInstaller()
    {
        var feeds = Today();
        feeds.Page(PythonReleaseResolver.PythonFilesUrl("3.14.11"), Directory("3.14.11", installer: false));

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(new PythonRelease("3.14.10", PyannoteToolchain.OnnxRuntimeVersion), release);
        Assert.Equal(PythonReleaseResolver.PythonFilesUrl("3.14.10"), feeds.Urls[^1]);
    }

    [Fact]
    public async Task Resolve_NoInstallerInTheNewestReleases_UsesTheBaseline()
    {
        var feeds = Today();
        feeds.Page(PythonReleaseResolver.PythonListingUrl, Listing("3.14.11", "3.14.10", "3.14.7", "3.14.0", "3.13.9"));
        foreach (var version in new[] { "3.14.11", "3.14.10", "3.14.7", "3.14.0" })
        {
            feeds.Page(PythonReleaseResolver.PythonFilesUrl(version), Directory(version, installer: false));
        }

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(PyannoteToolchain.BaselineRelease, release);
        // only the four newest releases are looked at
        var directories = feeds.Urls.Where(u => u.StartsWith(PythonReleaseResolver.PythonListingUrl, StringComparison.Ordinal) && u != PythonReleaseResolver.PythonListingUrl).ToList();
        Assert.Equal(
            ["3.14.11/", "3.14.10/", "3.14.7/", "3.14.0/"],
            directories.Select(u => u[PythonReleaseResolver.PythonListingUrl.Length..]));
    }

    [Fact]
    public async Task Resolve_Offline_UsesTheBaseline()
    {
        var resolver = new PythonReleaseResolver(_ => throw new HttpRequestException("offline"));

        var release = await resolver.ResolveAsync("cpu");

        Assert.Equal(PyannoteToolchain.BaselineRelease, release);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("""{"info": {"version": "1.0"}}""")]
    [InlineData("""{"info": {"version": "1.0"}, "urls": {}}""")]
    [InlineData("""{"info": {"version": "1.0"}, "urls": [{"filename": 5}]}""")]
    public async Task Resolve_UnexpectedPyPiPayload_UsesTheBaseline(string json)
    {
        var feeds = new Feeds().Page(PythonReleaseResolver.PyPiUrl("onnxruntime"), json);

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(PyannoteToolchain.BaselineRelease, release);
    }

    [Fact]
    public async Task Resolve_ANullFileNameIsIgnored()
    {
        var feeds = Today();
        feeds.Page(PythonReleaseResolver.PyPiUrl("numpy", "2.5.5"),
            $$"""{"info": {"version": "2.5.5"}, "urls": [{"filename": null}, {"filename": "{{Cp(14)}}"}, {"filename": "{{Cp(15)}}"}]}""");

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(new PythonRelease("3.14.11", PyannoteToolchain.OnnxRuntimeVersion), release);
    }

    [Fact]
    public async Task Resolve_AReleaseWithoutAVersionIsNoNewestRuntime()
    {
        var feeds = Today();
        // the newest-release page carries no version: the pinned release is consulted as well
        feeds.Page(PythonReleaseResolver.PyPiUrl("onnxruntime"), """{"info": {"version": null}, "urls": [{"filename": "pkg-1.24.4-cp314-cp314-win_amd64.whl"}]}""");

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(new PythonRelease("3.14.11", PyannoteToolchain.OnnxRuntimeVersion), release);
        Assert.Single(feeds.Urls, u => u == PythonReleaseResolver.PyPiUrl("onnxruntime", PyannoteToolchain.OnnxRuntimeVersion));
    }

    [Fact]
    public async Task Resolve_NoSharedMinor_UsesTheBaseline()
    {
        // ONNX Runtime has no wheels for the minor the dependencies support and vice versa
        var feeds = new Feeds()
            .Latest("onnxruntime", "1.32.0", CpWheels(13))
            .Release("onnxruntime", PyannoteToolchain.OnnxRuntimeVersion, CpWheels(13));
        foreach (var (name, version) in PyannoteToolchain.PipelineDependencies)
        {
            feeds.Release(name, version, CpWheels(14));
        }

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(PyannoteToolchain.BaselineRelease, release);
        Assert.DoesNotContain(feeds.Urls, u => u == PythonReleaseResolver.PythonListingUrl);
    }

    [Fact]
    public async Task Resolve_OnlyTheNewestRuntimeSupportsTheMinor()
    {
        // the pinned release has no wheels for the dependencies' newest minor; only the newest runtime has them
        var feeds = new Feeds()
            .Latest("onnxruntime", "1.33.0", CpWheels(15))
            .Release("onnxruntime", PyannoteToolchain.OnnxRuntimeVersion, CpWheels(14));
        foreach (var (name, version) in PyannoteToolchain.PipelineDependencies)
        {
            feeds.Release(name, version, Wheels(name, version));
        }

        feeds.Page(PythonReleaseResolver.PythonListingUrl, Listing("3.14.11", "3.15.3"));
        feeds.Page(PythonReleaseResolver.PythonFilesUrl("3.15.3"), Directory("3.15.3"));

        var release = await new PythonReleaseResolver(feeds.Fetch).ResolveAsync("cpu");

        Assert.Equal(new PythonRelease("3.15.3", "1.33.0"), release);
    }
}
