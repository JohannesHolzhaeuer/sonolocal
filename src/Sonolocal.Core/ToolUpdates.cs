using System.Globalization;

namespace Sonolocal.Core;

/// <summary>A newer upstream release for one installed tool.</summary>
/// <param name="Spec">The tool.</param>
/// <param name="InstalledVersion">The installed version.</param>
/// <param name="LatestVersion">The newest available version.</param>
/// <param name="Component">
/// The part of the tool the versions name when the tool consists of several
/// (<c>"Python"</c> for the pyannote pipeline); <see langword="null"/> names
/// the tool itself.
/// </param>
public sealed record ToolUpdate(ToolSpec Spec, string InstalledVersion, string LatestVersion, string? Component = null)
{
    /// <summary>The line the update dialogs show, e.g. "<c>whisper: b520 → b521</c>".</summary>
    public string Describe() =>
        $"{(Component is null ? Spec.Name : $"{Spec.Name} ({Component})")}: {InstalledVersion} → {LatestVersion}";
}

/// <summary>
/// Checks installed tools for newer GitHub releases, and the installed
/// speaker pipeline for a newer Python (<see cref="PythonReleaseResolver"/>).
/// A missing tool needs setup, not an update, and an unavailable release feed
/// is ignored per tool so the startup check can never prevent the app from
/// starting.
/// </summary>
public sealed class ToolUpdateChecker
{
    private readonly Provisioner _provisioner;
    private readonly SystemInfo? _system;
    private readonly Func<string, Task<string>>? _fetchJson;

    /// <param name="provisioner">Checks and provisions the tools of <see cref="Tools.All"/>.</param>
    /// <param name="system">The machine, for the pyannote pipeline's device; <see langword="null"/> skips the pipeline.</param>
    /// <param name="fetchJson">Fetches the Python release feeds; defaults to <see cref="Provisioner.DefaultFetchJson"/>.</param>
    public ToolUpdateChecker(Provisioner provisioner, SystemInfo? system = null, Func<string, Task<string>>? fetchJson = null)
    {
        _provisioner = provisioner;
        _system = system;
        _fetchJson = fetchJson;
    }

    /// <summary>Returns the installed tools whose newest upstream release is newer.</summary>
    public async Task<IReadOnlyList<ToolUpdate>> CheckAsync(IEnumerable<ToolSpec>? specs = null)
    {
        var updates = new List<ToolUpdate>();
        foreach (var spec in specs ?? [.. Tools.All, Tools.Pyannote])
        {
            if (spec == Tools.Pyannote)
            {
                await AddPythonUpdateAsync(updates).ConfigureAwait(false);
                continue;
            }

            var status = _provisioner.Check(spec);
            if (!status.Ok)
            {
                continue;
            }

            try
            {
                var release = await _provisioner.LatestReleaseAsync(spec).ConfigureAwait(false);
                var latest = release.TagName!;
                var installed = status.Version ?? "?";
                if (IsNewerVersion(latest, installed))
                {
                    updates.Add(new ToolUpdate(spec, installed, latest));
                }
            }
            catch (ProvisionException)
            {
                // Offline/rate-limit/API failures only hide the notification.
            }
        }

        return updates;
    }

    /// <summary>
    /// Adds the pipeline's Python when it is installed and the feeds offer a
    /// newer one (the baseline when they are unreachable is never newer).
    /// </summary>
    private async Task AddPythonUpdateAsync(List<ToolUpdate> updates)
    {
        if (_system is null)
        {
            return;
        }

        var toolchain = new PyannoteToolchain(_provisioner.BaseDir, device: Diarization.PickDevice(_system), fetchJson: _fetchJson);
        if (!toolchain.Check().Ok)
        {
            return;
        }

        var installed = toolchain.InstalledPython!; // an OK check implies a recorded Python
        var latest = (await toolchain.ResolveReleaseAsync().ConfigureAwait(false)).Python;
        if (IsNewerVersion(latest, installed))
        {
            updates.Add(new ToolUpdate(Tools.Pyannote, installed, latest, "Python"));
        }
    }

    /// <summary>
    /// Compares the build tags used by whisper.cpp/llama.cpp, ordinary semantic
    /// version tags and Python versions. Equal tags (including the source-build
    /// <c>src-</c> prefix) are not updates. A tagged release supersedes a
    /// prerelease build tag (<c>v1.2.0</c> over <c>b13539</c>), which is never
    /// an update target, but a build tag never supersedes a release. Other
    /// different tagging schemes are incomparable and conservatively ignored
    /// instead of producing a false update badge.
    /// </summary>
    public static bool IsNewerVersion(string latest, string installed)
    {
        latest = NormalizeTag(latest);
        installed = NormalizeTag(installed);
        if (latest.Equals(installed, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(installed) || installed == "?")
        {
            return true;
        }

        if (BuildNumber(latest) is { } latestBuild
            && BuildNumber(installed) is { } installedBuild)
        {
            return latestBuild > installedBuild;
        }

        if (BuildNumber(installed) is not null
            && Version.TryParse(Semver(latest), out _))
        {
            return true;
        }

        var latestSemver = Semver(latest);
        var installedSemver = Semver(installed);
        if (Version.TryParse(latestSemver, out var latestVersion)
            && Version.TryParse(installedSemver, out var installedVersion))
        {
            return latestVersion > installedVersion;
        }

        return false;
    }

    private static string NormalizeTag(string tag) =>
        tag.StartsWith("src-", StringComparison.OrdinalIgnoreCase) ? tag[4..] : tag;

    private static long? BuildNumber(string tag) =>
        tag.Length > 1 && tag[0] is 'b' or 'B'
        && long.TryParse(tag.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static string Semver(string tag) =>
        tag.Length > 1 && tag[0] is 'v' or 'V' ? tag[1..] : tag;
}
