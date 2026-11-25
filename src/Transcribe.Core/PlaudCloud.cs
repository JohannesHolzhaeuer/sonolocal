using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Transcribe.Core;

/// <summary>
/// One recording in the Plaud cloud, as listed by the official Plaud CLI
/// (<c>plaud files</c>, the @plaud-ai/cli npm package). The name is truncated
/// to the CLI's 36-character table column; the full name is not needed for
/// the download (the id is the key).
/// </summary>
public sealed record CloudFile(string Id, string Name, DateTime? Date, long? DurationMs);

/// <summary>
/// Access to the user's Plaud cloud account through the official Plaud CLI
/// (npm package @plaud-ai/cli, https://docs.plaud.ai). The CLI performs the
/// browser-based OAuth login (storing its token in <c>~/.plaud</c>, which
/// <see cref="PlaudCloudToolchain.Environment"/> redirects into the base
/// directory) and hands out a 24-hour presigned URL per recording; this app
/// downloads the audio itself, locally. The CLI is user-provisioned, invoked
/// via subprocess, and never a hard dependency of this library.
/// </summary>
public static class PlaudCloud
{
    /// <summary>CLI exit codes (see the @plaud-ai/cli "exit-codes" module).</summary>
    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitAuthFailed = 2;
    public const int ExitUnreachable = 3;
    public const int ExitTimeout = 4;

    /// <summary>The npm package the cloud CLI is installed from (version pinned in <see cref="PlaudCloudToolchain"/>).</summary>
    public const string NpmPackage = "@plaud-ai/cli";

    /// <summary>How long a <c>files</c> listing may take (a round trip to the Plaud API).</summary>
    public const int ListTimeoutMs = 120_000;

    /// <summary>How long the <c>audio</c> URL fetch may take.</summary>
    public const int AudioTimeoutMs = 120_000;

    /// <summary>
    /// How long <c>login</c> may take. The CLI itself gives up after 2 minutes
    /// waiting for the browser; this is a safety net around that.
    /// </summary>
    public const int LoginTimeoutMs = 3 * 60 * 1000;

    /// <summary>
    /// <c>cmd -&gt; (returncode, stdout, stderr)</c>; the environment is merged
    /// into the inherited one (see <see cref="PlaudCloudToolchain.Environment"/>).
    /// </summary>
    public delegate (int ReturnCode, string Stdout, string Stderr) CloudCommand(
        string[] command, int timeoutMs, IDictionary<string, string> environment);

    /// <summary>Default <see cref="CloudCommand"/>: runs the process with the given environment.</summary>
    [ExcludeFromCodeCoverage] // process I/O seam; the logic is tested via injected commands
    public static (int, string, string) DefaultCloudCommand(
        string[] command, int timeoutMs, IDictionary<string, string> environment) =>
        ProcessRunner.Run(command, timeoutMs, environment, "the plaud cloud CLI");

    /// <summary><c>plaud login</c> - opens the browser for the OAuth flow (once per account).</summary>
    public static string[] LoginCommand(string node, string cli) => [node, cli, "login"];

    /// <summary><c>plaud files</c> - lists the cloud recordings (most recent first).</summary>
    public static string[] FilesCommand(string node, string cli, int pageSize = 100) =>
        [node, cli, "files", "-p", "1", "-s", pageSize.ToString(CultureInfo.InvariantCulture)];

    /// <summary><c>plaud audio &lt;id&gt;</c> - prints the 24-hour presigned download URL for one recording.</summary>
    public static string[] AudioUrlCommand(string node, string cli, string fileId) => [node, cli, "audio", fileId];

    /// <summary>Lists the recordings in the Plaud account (page 1, most recent first).</summary>
    public static IReadOnlyList<CloudFile> ListCloud(
        string node, string cli, CloudCommand command, IDictionary<string, string> environment)
    {
        var (rc, stdout, stderr) = command(FilesCommand(node, cli), ListTimeoutMs, environment);
        if (rc != ExitOk)
        {
            throw DescribeFailure(rc, stdout, stderr);
        }

        return ParseFiles(stdout);
    }

    /// <summary>Fetches the 24-hour presigned download URL of one cloud recording.</summary>
    public static string GetAudioUrl(
        string node, string cli, string fileId, CloudCommand command, IDictionary<string, string> environment)
    {
        var (rc, stdout, stderr) = command(AudioUrlCommand(node, cli, fileId), AudioTimeoutMs, environment);
        if (rc != ExitOk)
        {
            throw DescribeFailure(rc, stdout, stderr);
        }

        return ParseAudioUrl(stdout);
    }

    // -- output parsing ----------------------------------------------------------

    // The ``plaud files`` table is fixed-width (the CLI has no --json flag):
    // one leading space, then the ID (34 chars), one space, the NAME (36 chars),
    // one space, the DATE ("yyyy-MM-dd", padded to 12), one space, the DURATION
    // ("1h20m" / "12m05s" / "45s" / "-"). The rows are the lines between the
    // "────" separator and the " Page N" footer; the header and the
    // "Files on this page" line sit above the separator. Column widths come
    // from the CLI's list-files module (ID_WIDTH/NAME_WIDTH/DATE_WIDTH).
    private const int IdWidth = 34;
    private const int NameWidth = 36;
    private const int DateWidth = 12;
    private const int IdStart = 1;
    private const int NameStart = IdStart + IdWidth + 1;
    private const int DateStart = NameStart + NameWidth + 1;
    private const int DurationStart = DateStart + DateWidth + 1;

    /// <summary>Parses the <c>plaud files</c> table printed on stdout.</summary>
    public static IReadOnlyList<CloudFile> ParseFiles(string stdout)
    {
        var lines = stdout.Split('\n');
        var separator = 0;
        while (separator < lines.Length
            && lines[separator].TrimStart().StartsWith("─", StringComparison.Ordinal) is false)
        {
            separator++;
        }

        if (separator >= lines.Length)
        {
            throw new PlaudException(
                "the plaud cloud CLI did not print a file table",
                "the CLI output may have changed; update the @plaud-ai/cli version pin");
        }

        var files = new List<CloudFile>();
        for (var i = separator + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith(" Page ", StringComparison.Ordinal))
            {
                break; // footer
            }

            if (line.Length < NameStart + 1)
            {
                continue; // blank or malformed line
            }

            var id = line[..Math.Min(IdStart + IdWidth, line.Length)].Trim();
            if (id.Length == 0)
            {
                continue;
            }

            var name = line.Length >= NameStart + NameWidth
                ? line.Substring(NameStart, NameWidth).Trim()
                : line[(NameStart)..].Trim();
            var date = line.Length >= DateStart + DateWidth
                ? line.Substring(DateStart, DateWidth).Trim()
                : "";
            var duration = line.Length > DurationStart
                ? line[DurationStart..].Trim()
                : "";
            files.Add(new CloudFile(id, name, ParseDate(date), ParseDuration(duration)));
        }

        return files;
    }

    /// <summary>"2026-11-25" as printed by the CLI, or <see langword="null"/> when it does not match.</summary>
    private static DateTime? ParseDate(string date) =>
        DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;

    /// <summary>
    /// The CLI's duration forms ("1h20m", "12m05s", "45s") in milliseconds;
    /// <see langword="null"/> for "-" (unknown) or an unrecognized form.
    /// </summary>
    public static long? ParseDuration(string text)
    {
        var hours = 0L;
        var minutes = 0L;
        var seconds = 0L;
        var match = Regex.Match(text, @"^(\d+)h(\d{2})m$");
        if (match.Success)
        {
            hours = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            minutes = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else
        {
            match = Regex.Match(text, @"^(\d+)m(\d{2})s$");
            if (match.Success)
            {
                minutes = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                seconds = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                match = Regex.Match(text, @"^(\d+)s$");
                if (match.Success)
                {
                    seconds = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                }
                else
                {
                    return null;
                }
            }
        }

        return (hours * 3600 + minutes * 60 + seconds) * 1000;
    }

    /// <summary>
    /// Extracts the presigned URL from the <c>plaud audio</c> output: the URL is
    /// printed alone on its own line, after an "Audio Download URL:" header.
    /// </summary>
    public static string ParseAudioUrl(string stdout)
    {
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("https://", StringComparison.Ordinal)
                || trimmed.StartsWith("http://", StringComparison.Ordinal))
            {
                return trimmed;
            }
        }

        var text = stdout.Trim();
        var snippet = text[..Math.Min(200, text.Length)];
        throw new PlaudException($"the plaud cloud CLI did not print a download URL: {snippet}");
    }

    /// <summary>Maps a non-zero CLI exit code to a <see cref="PlaudException"/> with a hint.</summary>
    public static PlaudException DescribeFailure(int returnCode, string stdout, string stderr)
    {
        switch (returnCode)
        {
            case ExitAuthFailed:
                return new PlaudException(
                    "the Plaud cloud login is missing or the token was rejected",
                    "run the login again (Plaud cloud - Log in) and complete it in the browser");
            case ExitUnreachable:
                return new PlaudException(
                    "the Plaud servers could not be reached",
                    "check the internet connection");
            case ExitTimeout:
                return new PlaudException(
                    "the Plaud request timed out",
                    "try again");
            default:
                var detail = LastLine($"{stdout}\n{stderr}");
                var generic = $"the plaud cloud CLI failed with exit code {returnCode}";
                if (detail.Length > 0)
                {
                    generic += $": {detail}";
                }

                return new PlaudException(generic);
        }
    }

    private static string LastLine(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length == 0 ? "" : trimmed.Split('\n').Last().Trim();
    }
}
