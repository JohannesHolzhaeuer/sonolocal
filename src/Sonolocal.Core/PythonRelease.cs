using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sonolocal.Core;

/// <summary>
/// The CPython the speaker pipeline runs on and the ONNX Runtime release
/// installed with it (<see cref="PythonReleaseResolver"/>).
/// </summary>
/// <param name="Python">The CPython version ("3.14.11").</param>
/// <param name="OnnxRuntime">The ONNX Runtime version installed into the venv.</param>
public sealed record PythonRelease(string Python, string OnnxRuntime)
{
    /// <summary>The python.org Windows x64 installer of this CPython.</summary>
    public Uri InstallerUrl => new($"https://www.python.org/ftp/python/{Python}/python-{Python}-amd64.exe");
}

/// <summary>
/// The Python minors a package release supports on Windows x64, read from
/// its wheels' tags: a pure wheel (<c>py3-none-any</c>) supports every minor,
/// a stable-ABI wheel (<c>cp312-abi3-win_amd64</c>) every minor from its own
/// on, an ordinary wheel (<c>cp314-cp314-win_amd64</c>) exactly its own.
/// Free-threaded wheels (<c>cp314t</c>) and other platforms do not count.
/// </summary>
public sealed class WheelSupport
{
    private readonly HashSet<(int Major, int Minor)> _exact = [];
    private (int Major, int Minor)? _stableAbiFrom;
    private bool _pure;

    /// <summary>The minors named by the wheels (the stable-ABI wheel's own minor included).</summary>
    public IEnumerable<(int Major, int Minor)> Minors
    {
        get
        {
            foreach (var minor in _exact)
            {
                yield return minor;
            }

            if (_stableAbiFrom is { } from)
            {
                yield return from;
            }
        }
    }

    public bool Supports((int Major, int Minor) minor) =>
        _pure || _exact.Contains(minor) || (_stableAbiFrom is { } from && AtLeast(minor, from));

    /// <summary>Whether a minor is the same or newer than another one.</summary>
    public static bool AtLeast((int Major, int Minor) minor, (int Major, int Minor) other) =>
        minor.Major > other.Major || (minor.Major == other.Major && minor.Minor >= other.Minor);

    /// <summary>Reads the Windows x64 support of a release from its distribution file names.</summary>
    public static WheelSupport Of(IEnumerable<string> fileNames)
    {
        var support = new WheelSupport();
        foreach (var name in fileNames)
        {
            support.Add(name);
        }

        return support;
    }

    private void Add(string fileName)
    {
        if (!fileName.EndsWith(".whl", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // {distribution}-{version}[-{build}]-{python tag}-{abi tag}-{platform tag}.whl
        var parts = fileName[..^4].Split('-');
        if (parts.Length is not (5 or 6))
        {
            return;
        }

        var pythonTag = parts[^3];
        var abiTag = parts[^2];
        var platformTag = parts[^1];
        if (platformTag == "any")
        {
            // only a wheel without a compiled extension runs everywhere
            if (pythonTag == "py3" && abiTag == "none")
            {
                _pure = true;
            }

            return;
        }

        if (platformTag != "win_amd64")
        {
            return;
        }

        var abis = abiTag.Split('.');
        foreach (var tag in pythonTag.Split('.'))
        {
            if (Tag(tag) is not { } minor)
            {
                continue;
            }

            if (abiTag == "abi3")
            {
                if (_stableAbiFrom is not { } existing || AtLeast(existing, minor))
                {
                    _stableAbiFrom = minor;
                }
            }
            else if (abis.Contains(tag, StringComparer.Ordinal))
            {
                // "cp314-cp314" (the free-threading "cp314-cp314t" is a different interpreter)
                _exact.Add(minor);
            }
        }
    }

    /// <summary>The version of a "cpXY" tag ("cp314" is 3.14, "cp27" is 2.7), or <see langword="null"/> for any other tag.</summary>
    private static (int Major, int Minor)? Tag(string tag)
    {
        if (tag.Length >= 4 && tag.StartsWith("cp", StringComparison.Ordinal)
            && int.TryParse(tag[2].ToString(), out var major)
            && int.TryParse(tag[3..], out var minor))
        {
            return (major, minor);
        }

        return null;
    }
}

/// <summary>
/// Resolves the newest CPython the speaker pipeline can run on: the newest
/// minor for which every pinned native dependency and ONNX Runtime publish
/// Windows x64 wheels on PyPI, then the newest final patch of that minor for
/// which python.org ships a Windows installer. ONNX Runtime follows that
/// minor: its pinned release when it has the wheels, otherwise its newest
/// release. A failing feed or a missing installer never fails the flow: the
/// resolver then returns the pinned baseline (<see cref="PyannoteToolchain.ModernPythonVersion"/>).
/// All I/O goes through the injectable <see cref="Provisioner"/>-style fetch,
/// so the whole resolution is unit-testable offline.
/// </summary>
public sealed class PythonReleaseResolver
{
    /// <summary>The python.org download listing (one directory per final release).</summary>
    public const string PythonListingUrl = "https://www.python.org/ftp/python/";

    /// <summary>The directories of the python.org listing (their hrefs end with a slash); which are releases decides <see cref="ListedVersions"/>.</summary>
    private static readonly Regex ListedVersionPattern = new(@"href=""([^""]+)/""", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>How many releases of the chosen minor are checked for a Windows installer, newest first.</summary>
    public const int MaxInstallerLookups = 4;

    /// <summary>Only Python 3 minors are picked automatically (a new major needs a new pipeline).</summary>
    public const int MaxPythonMajor = 3;

    private readonly Func<string, Task<string>> _fetch;

    public PythonReleaseResolver(Func<string, Task<string>>? fetch = null)
    {
        _fetch = fetch ?? Provisioner.DefaultFetchJson;
    }

    /// <summary>PyPI's JSON description of a release, or of the newest release when <paramref name="version"/> is <see langword="null"/>.</summary>
    public static string PyPiUrl(string package, string? version = null) =>
        version is null ? $"https://pypi.org/pypi/{package}/json" : $"https://pypi.org/pypi/{package}/{version}/json";

    /// <summary>The python.org directory of one release.</summary>
    public static string PythonFilesUrl(string version) => $"{PythonListingUrl}{version}/";

    /// <summary>The ONNX Runtime package of the pipeline for a device.</summary>
    public static string OnnxRuntimePackage(string device) => device switch
    {
        "cuda" => "onnxruntime-gpu",
        "directml" => "onnxruntime-directml",
        _ => "onnxruntime",
    };

    /// <summary>
    /// The ONNX Runtime release for a device whose wheels support the
    /// Python minor: the pinned one when it has them, else the newest one
    /// when that has them, else <see langword="null"/>.
    /// </summary>
    public static string? OnnxRuntimeFor(string pinned, string? newest, WheelSupport pinnedWheels, WheelSupport newestWheels, (int Major, int Minor) minor) =>
        pinnedWheels.Supports(minor) ? pinned : newest is not null && newestWheels.Supports(minor) ? newest : null;

    /// <summary>
    /// The final releases of the python.org listing: the directories
    /// ("X.Y.Z/") whose names parse as versions. Pre-releases
    /// ("X.Y.Zrc1/"), the parent directory and the sort links do not appear.
    /// </summary>
    public static IReadOnlyList<string> ListedVersions(string listingHtml) =>
        ListedVersionPattern.Matches(listingHtml)
            .Select(match => match.Groups[1].Value)
            .Where(directory => Version.TryParse(directory, out _))
            .ToList();

    /// <summary>Whether a release directory lists the Windows x64 installer of <paramref name="version"/>.</summary>
    public static bool HasWindowsInstaller(string directoryHtml, string version) =>
        InstallerPattern(version).IsMatch(directoryHtml);

    /// <summary>
    /// Resolves the pipeline's Python for a device: the newest one the feeds
    /// allow, or the baseline when a feed is unavailable.
    /// </summary>
    public async Task<PythonRelease> ResolveAsync(string device)
    {
        try
        {
            return await ResolveOnlineAsync(device).ConfigureAwait(false);
        }
        catch (ProvisionException)
        {
            // offline or a changed feed: the baseline is known to work
            return PyannoteToolchain.BaselineRelease;
        }
    }

    private async Task<PythonRelease> ResolveOnlineAsync(string device)
    {
        var runtime = OnnxRuntimePackage(device);
        var (newestRuntime, newestRuntimeWheels) = await ReleaseAsync(runtime, null).ConfigureAwait(false);
        var pinnedRuntime = PyannoteToolchain.OnnxRuntimeVersion;
        var pinnedRuntimeWheels = newestRuntime == pinnedRuntime
            ? newestRuntimeWheels
            : (await ReleaseAsync(runtime, pinnedRuntime).ConfigureAwait(false)).Wheels;

        var dependencies = new List<WheelSupport>();
        foreach (var (name, version) in PyannoteToolchain.PipelineDependencies)
        {
            dependencies.Add((await ReleaseAsync(name, version).ConfigureAwait(false)).Wheels);
        }

        // The newest Python 3 minor every dependency and one ONNX Runtime
        // release support, newest first.
        var minors = dependencies.Append(pinnedRuntimeWheels).Append(newestRuntimeWheels)
            .SelectMany(w => w.Minors)
            .Where(m => m.Major == MaxPythonMajor)
            .Distinct()
            .OrderByDescending(m => m);
        foreach (var minor in minors)
        {
            if (dependencies.All(w => w.Supports(minor))
                && OnnxRuntimeFor(pinnedRuntime, newestRuntime == pinnedRuntime ? null : newestRuntime, pinnedRuntimeWheels, newestRuntimeWheels, minor) is { } onnxRuntime)
            {
                return new PythonRelease(await NewestPythonAsync(minor).ConfigureAwait(false), onnxRuntime);
            }
        }

        throw new ProvisionException($"no Python {MaxPythonMajor} minor is supported by every package of the pipeline");
    }

    /// <summary>
    /// The newest final release of a minor python.org ships a Windows
    /// installer for (a security-only release ships none), or a
    /// <see cref="ProvisionException"/> when the newest
    /// <see cref="MaxInstallerLookups"/> releases have none.
    /// </summary>
    private async Task<string> NewestPythonAsync((int Major, int Minor) minor)
    {
        var listing = await FetchAsync(PythonListingUrl).ConfigureAwait(false);
        var candidates = ListedVersions(listing)
            .Select(Version.Parse)
            .Where(v => v.Major == minor.Major && v.Minor == minor.Minor)
            .OrderByDescending(v => v)
            .Select(v => v.ToString());
        foreach (var candidate in candidates.Take(MaxInstallerLookups))
        {
            // a security-only release ships no Windows installer: the newest one that does is taken
            if (HasWindowsInstaller(await FetchAsync(PythonFilesUrl(candidate)).ConfigureAwait(false), candidate))
            {
                return candidate;
            }
        }

        throw new ProvisionException($"python.org lists no Windows installer for Python {minor.Major}.{minor.Minor}");
    }

    private async Task<(string Version, WheelSupport Wheels)> ReleaseAsync(string package, string? version)
    {
        var json = await FetchAsync(PyPiUrl(package, version)).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var files = root.GetProperty("urls").EnumerateArray()
                .Select(u => u.GetProperty("filename").GetString() ?? "")
                .ToList();
            return (root.GetProperty("info").GetProperty("version").GetString() ?? "", WheelSupport.Of(files));
        }
        catch (Exception)
        {
            throw new ProvisionException($"unexpected PyPI payload for {package}");
        }
    }

    private async Task<string> FetchAsync(string url)
    {
        try
        {
            return await _fetch(url).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not fetch {url}: {exc.Message}");
        }
    }

    private static Regex InstallerPattern(string version) =>
        new($@"href=""python-{Regex.Escape(version)}-amd64\.exe""");
}
