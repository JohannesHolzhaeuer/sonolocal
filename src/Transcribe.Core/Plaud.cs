using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Transcribe.Core;

/// <summary>A plaude/device problem, with a user-facing message and optional hint.</summary>
public sealed class PlaudException : Exception
{
    public PlaudException(string message, string hint = "")
        : base(message)
    {
        Hint = hint;
    }

    /// <summary>Optional actionable hint shown under the error.</summary>
    public string Hint { get; }
}

/// <summary>
/// One recording on the device. Mirrors the JSON object
/// <c>plaude files list --output json</c> emits per entry; sizes are 0 for the
/// file kind the backend does not deliver.
/// </summary>
public sealed record Recording(
    string Id,
    string Kind,
    long StartedAtUnixSeconds,
    long WavSize,
    long AsrSize)
{
    /// <summary>Local time the recording started on the device.</summary>
    public DateTime StartedAt => DateTimeOffset.FromUnixTimeSeconds(StartedAtUnixSeconds).LocalDateTime;

    /// <summary>
    /// Estimated duration, using the same rules as plaude's own table: BLE
    /// delivers Opus ASR (an 80-byte frame is 20 ms of audio); USB delivers
    /// 16-bit mono 16 kHz PCM WAV (32000 B/s, minus a ~512-byte header).
    /// </summary>
    public double DurationSeconds
    {
        get
        {
            if (AsrSize > 0)
            {
                return (AsrSize / 80.0) * 0.02;
            }

            if (WavSize > 0)
            {
                return Math.Max(WavSize - 512, 0) / 32000.0;
            }

            return 0.0;
        }
    }
}

/// <summary>
/// Access to a Plaud Note voice recorder through the external
/// <c>plaude</c> CLI (https://github.com/Sumatoshi-tech/plaude-cli, MIT).
/// That tool connects to the device over Bluetooth Low Energy (default) or
/// USB mass storage. It is user-provisioned, invoked via subprocess, and
/// never a hard dependency of this library.
/// </summary>
public static class Plaud
{
    /// <summary>``plaude`` exit codes (see the plaude-cli user guide, "Exit Codes").</summary>
    public const int ExitOk = 0;
    public const int ExitDeviceUnreachable = 69;
    public const int ExitAuthRequired = 77;
    public const int ExitTokenRejected = 78;

    public const string Repo = "https://github.com/Sumatoshi-tech/plaude-cli";

    /// <summary>Transports a user can select (``sim`` is plaude's test backend, not surfaced).</summary>
    public static readonly IReadOnlyList<string> Backends = ["ble", "usb"];

    private const string InstallHint =
        $"install the plaude CLI from {Repo} (Rust toolchain; `make install` in the repo)";

    /// <summary>Path of the <c>plaude</c> binary on PATH, or <see langword="null"/> when not installed.</summary>
    public static string? FindPlaud() => Executables.FindOnPath("plaude");

    /// <summary>Parses the JSON array printed by <c>plaude files list --output json</c>.</summary>
    public static IReadOnlyList<Recording> ParseRecordings(string payload)
    {
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(payload).RootElement;
        }
        catch (JsonException)
        {
            var snippet = payload.Trim()[..Math.Min(120, payload.Trim().Length)];
            throw new PlaudException($"plaude did not print JSON: {snippet!}");
        }

        if (root.ValueKind != JsonValueKind.Array)
        {
            throw new PlaudException($"unexpected plaude output (expected a JSON array, got {root.ValueKind})");
        }

        var recordings = new List<Recording>();
        var index = 0;
        foreach (var entry in root.EnumerateArray())
        {
            recordings.Add(ParseEntry(entry, index++));
        }

        return recordings;
    }

    private static Recording ParseEntry(JsonElement entry, int index)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new PlaudException($"recording #{index} is not a JSON object");
        }

        string? id = null, kind = null;
        long? started = null, wav = null, asr = null;
        foreach (var property in entry.EnumerateObject())
        {
            switch (property.Name)
            {
                case "id":
                    id = property.Value.GetString();
                    break;
                case "kind":
                    kind = property.Value.GetString();
                    break;
                case "started_at_unix_seconds":
                    started = property.Value.GetInt64();
                    break;
                case "wav_size":
                    wav = property.Value.GetInt64();
                    break;
                case "asr_size":
                    asr = property.Value.GetInt64();
                    break;
            }
        }

        var missing = new List<string>();
        if (id is null) missing.Add("id");
        if (kind is null) missing.Add("kind");
        if (started is null) missing.Add("started_at_unix_seconds");
        if (wav is null) missing.Add("wav_size");
        if (asr is null) missing.Add("asr_size");
        if (missing.Count > 0)
        {
            throw new PlaudException($"recording #{index} is missing keys: {string.Join(", ", missing)}");
        }

        return new Recording(id!, kind!, started!.Value, wav!.Value, asr!.Value);
    }

    /// <summary>Maps a non-zero <c>plaude</c> exit code to a <see cref="PlaudException"/> with a hint.</summary>
    public static PlaudException DescribeFailure(int returnCode, string stderr)
    {
        // Split never returns an empty array, so Last() is always safe.
        var detail = stderr.Trim().Split('\n').Last().Trim();
        if (returnCode == ExitDeviceUnreachable)
        {
            var message = "the Plaud Note is unreachable";
            if (detail.Length > 0)
            {
                message += $" ({detail})";
            }

            return new PlaudException(
                message,
                "is the device switched on, in Bluetooth range, and not connected to a phone?");
        }

        if (returnCode == ExitAuthRequired)
        {
            return new PlaudException(
                "no plaude auth token is stored",
                "one-time setup: run `plaude auth bootstrap` (with the Plaud app) "
                + "or `plaude auth set-token <32-hex-token>`");
        }

        if (returnCode == ExitTokenRejected)
        {
            return new PlaudException(
                "the stored plaude token was rejected by the device",
                "run `plaude auth bootstrap` again to capture a fresh token");
        }

        var generic = $"plaude failed with exit code {returnCode}";
        if (detail.Length > 0)
        {
            generic += $": {detail}";
        }

        return new PlaudException(generic);
    }

    /// <summary><c>cmd -&gt; (returncode, stdout, stderr)</c>; expected failures are reported, never raised.</summary>
    public delegate (int ReturnCode, string Stdout, string Stderr) PlaudRunner(string[] command);

    /// <summary>Runs one plaude command, capturing both streams.</summary>
    [ExcludeFromCodeCoverage] // process I/O seam; the logic is tested via injected runners
    public static (int, string, string) DefaultPlaudRunner(string[] command)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = command[0],
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            foreach (var argument in command[1..])
            {
                process.StartInfo.ArgumentList.Add(argument);
            }

            process.Start();
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(120_000))
            {
                process.Kill(entireProcessTree: true);
                return (1, "", "plaude timed out");
            }

            return (process.ExitCode, stdout, stderr);
        }
        catch (Exception)
        {
            return (1, "", "plaude could not be started");
        }
    }

    /// <summary>
    /// Lists the recordings on the device through an injected runner.
    /// Note: over BLE only *unsynced* recordings are reported; use the USB
    /// backend for the complete listing.
    /// </summary>
    public static IReadOnlyList<Recording> ListRecordings(
        string plaude,
        PlaudRunner runner,
        string backend = "ble",
        string? mount = null)
    {
        if (!Backends.Contains(backend, StringComparer.Ordinal))
        {
            throw new PlaudException(
                $"unknown plaude backend '{backend}'; expected one of {string.Join(", ", Backends)}");
        }

        var command = new List<string> { plaude, "--backend", backend };
        if (!string.IsNullOrEmpty(mount))
        {
            command.Add("--mount");
            command.Add(mount);
        }

        command.AddRange(["files", "list", "--output", "json"]);
        var (rc, stdout, stderr) = runner(command.ToArray());
        if (rc != ExitOk)
        {
            throw DescribeFailure(rc, stderr);
        }

        return ParseRecordings(stdout);
    }

    /// <summary>True when at least one file of the recording is in the directory.</summary>
    public static bool IsDownloaded(string recordingsDir, string recordingId) =>
        File.Exists(Path.Combine(recordingsDir, $"{recordingId}.wav"))
        || File.Exists(Path.Combine(recordingsDir, $"{recordingId}.asr"));
}
