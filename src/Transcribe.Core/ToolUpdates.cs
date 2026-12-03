using System.Globalization;

namespace Transcribe.Core;

/// <summary>A newer upstream release for one installed tool.</summary>
public sealed record ToolUpdate(ToolSpec Spec, string InstalledVersion, string LatestVersion);

/// <summary>
/// Checks installed tools for newer GitHub releases. A missing tool needs setup,
/// not an update, and an unavailable release feed is ignored per tool so the
/// startup check can never prevent the app from starting.
/// </summary>
public sealed class ToolUpdateChecker
{
    private readonly Provisioner _provisioner;

    public ToolUpdateChecker(Provisioner provisioner)
    {
        _provisioner = provisioner;
    }

    /// <summary>Returns the installed tools whose newest upstream release is newer.</summary>
    public async Task<IReadOnlyList<ToolUpdate>> CheckAsync(IEnumerable<ToolSpec>? specs = null)
    {
        var updates = new List<ToolUpdate>();
        foreach (var spec in specs ?? Tools.All)
        {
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
    /// Compares the build tags used by whisper.cpp/llama.cpp and ordinary semantic
    /// version tags. Equal tags (including the source-build <c>src-</c> prefix)
    /// are not updates. Different tagging schemes are incomparable and conservatively
    /// ignored instead of producing a false update badge.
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
