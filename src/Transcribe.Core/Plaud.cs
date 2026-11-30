using System.Globalization;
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

    /// <summary>How long a <c>files list</c> may take (a slow device link is the only realistic delay).</summary>
    public const int ListTimeoutMs = 120_000;

    /// <summary>
    /// How long one <c>pull-one</c> may take. BLE delivers about 500 B/s, so an
    /// hour of audio needs roughly an hour; USB finishes in seconds.
    /// </summary>
    public const int PullTimeoutMs = 4 * 60 * 60 * 1000;

    /// <summary>
    /// Lists the recordings on the device through an injected runner.
    /// Note: over BLE only *unsynced* recordings are reported; use the USB
    /// backend for the complete listing.
    /// </summary>
    public static IReadOnlyList<Recording> ListRecordings(
        string plaude,
        ProcessRunner.CommandRunner command,
        string backend = "ble",
        string? mount = null,
        CancellationToken cancellationToken = default)
    {
        if (!Backends.Contains(backend, StringComparer.Ordinal))
        {
            throw new PlaudException(
                $"unknown plaude backend '{backend}'; expected one of {string.Join(", ", Backends)}");
        }

        var cmd = new List<string> { plaude, "--backend", backend };
        if (!string.IsNullOrEmpty(mount))
        {
            cmd.Add("--mount");
            cmd.Add(mount);
        }

        cmd.AddRange(["files", "list", "--output", "json"]);
        var (rc, stdout, stderr) = command(cmd.ToArray(), ListTimeoutMs, null, cancellationToken);
        if (rc != ExitOk)
        {
            throw DescribeFailure(rc, stderr);
        }

        return ParseRecordings(stdout);
    }

    /// <summary>
    /// Downloads one recording from the device into its own subdirectory
    /// (<c>&lt;destDir&gt;/&lt;id&gt;/</c>) via <c>plaude files pull-one</c>. The
    /// command transfers <c>&lt;id&gt;.asr</c> (raw Opus, BLE) and/or
    /// <c>&lt;id&gt;.wav</c>; over BLE the WAV is decoded from the Opus payload by
    /// plaude itself. Returns the path of the playable WAV.
    /// </summary>
    public static string PullOne(
        string plaude,
        ProcessRunner.CommandRunner command,
        string recordingId,
        string destDir,
        string backend = "ble",
        string? mount = null,
        CancellationToken cancellationToken = default)
    {
        if (!Backends.Contains(backend, StringComparer.Ordinal))
        {
            throw new PlaudException(
                $"unknown plaude backend '{backend}'; expected one of {string.Join(", ", Backends)}");
        }

        Directory.CreateDirectory(destDir);
        var cmd = new List<string> { plaude, "--backend", backend };
        if (!string.IsNullOrEmpty(mount))
        {
            cmd.Add("--mount");
            cmd.Add(mount);
        }

        // plaude's own transport timeout defaults to 30 s, far too short for BLE
        cmd.Add("--timeout");
        cmd.Add((PullTimeoutMs / 1000).ToString(CultureInfo.InvariantCulture));
        cmd.AddRange(["files", "pull-one", recordingId, "-o", destDir, "--resume"]);

                var (rc, stdout, stderr) = command(cmd.ToArray(), PullTimeoutMs, null, cancellationToken);
        if (rc != ExitOk)
        {
            throw DescribeFailure(rc, stderr);
        }

        // plaude writes the files flat into <destDir> (which is the recording's
        // own subdirectory), i.e. <destDir>/<id>.wav
        var wav = Path.Combine(destDir, $"{recordingId}.wav");
        if (File.Exists(wav))
        {
            return wav;
        }

        if (File.Exists(Path.Combine(destDir, $"{recordingId}.asr")))
        {
            throw new PlaudException(
                $"plaude downloaded {recordingId}, but no playable WAV was produced",
                "the Opus-to-WAV decode may have failed; delete the recording subdirectory and download again");
        }

        throw new PlaudException($"plaude reported success, but no file for {recordingId} appeared in {destDir}");
    }

    // -- recordings directory layout ------------------------------------------
    //
    // One subdirectory per recording; the transcript and the summary live next
    // to the audio:
    //
    //   <recordingsDir>/<id>/<id>.wav       device audio (BLE: decoded, USB: original)
    //   <recordingsDir>/<id>/<id>.asr       raw Opus sidecar (BLE)
    //   <recordingsDir>/<id>/<id>.flac      imported audio (converted with ffmpeg)
    //   <recordingsDir>/<id>/<id>.<ext>     cloud audio (the format Plaud stored)
    //   <recordingsDir>/<id>/transcript.txt whisper output
    //   <recordingsDir>/<id>/summary.md     llama output

    /// <summary>Audio file names (lowercase, with dot) whisper's built-in decoder understands.</summary>
    public static readonly IReadOnlyList<string> AudioExtensions =
        [".wav", ".flac", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".aiff"];

    /// <summary>True when the file name ends in one of the supported audio extensions (case-insensitive).</summary>
    public static bool IsAudioFile(string path) =>
        AudioExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>
    /// The audio files directly inside <paramref name="directory"/> (not
    /// recursive), sorted by name; empty when the directory does not exist.
    /// </summary>
    public static IReadOnlyList<string> ListAudioFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.EnumerateFiles(directory)
            .Where(IsAudioFile)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>True when at least one audio file of the recording is in its subdirectory.</summary>
    public static bool IsDownloaded(string recordingsDir, string recordingId) =>
        File.Exists(AsrPath(recordingsDir, recordingId))
        || FindAudio(recordingsDir, recordingId) is not null;

    /// <summary>True when the recording was fully processed already (transcript + summary exist).</summary>
    public static bool IsImported(string recordingsDir, string recordingId) =>
        File.Exists(TranscriptPath(recordingsDir, recordingId))
        && File.Exists(SummaryPath(recordingsDir, recordingId));

    /// <summary>The recording's subdirectory (<c>&lt;recordingsDir&gt;/&lt;id&gt;</c>).</summary>
    public static string RecordingDir(string recordingsDir, string recordingId) =>
        Path.Combine(recordingsDir, recordingId);

    /// <summary>Path of the recording's device WAV.</summary>
    public static string AudioPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), $"{recordingId}.wav");

    /// <summary>
    /// Path of the enhanced (improved) copy of the recording's audio, written
    /// by the optional preprocessing step (see <c>Ffmpeg.Enhance</c>).
    /// <see cref="FindAudio"/> never matches it (it only looks for
    /// <c>&lt;id&gt;&lt;ext&gt;</c>), so the original stays the recording's
    /// audio and the enhanced file is purely an intermediate.
    /// </summary>
    public static string EnhancedAudioPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), $"{recordingId}.enhanced.flac");

    /// <summary>
    /// The recording's audio file, whatever its source: device pulls deliver
    /// <c>&lt;id&gt;.wav</c>, imports <c>&lt;id&gt;.flac</c>, the cloud delivers
    /// the format Plaud stored (usually <c>.flac</c>). <see langword="null"/>
    /// when no audio is present.
    /// </summary>
    public static string? FindAudio(string recordingsDir, string recordingId)
    {
        var dir = RecordingDir(recordingsDir, recordingId);
        foreach (var ext in AudioExtensions)
        {
            var candidate = Path.Combine(dir, recordingId + ext);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Path of the recording's raw Opus sidecar.</summary>
    public static string AsrPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), $"{recordingId}.asr");

    /// <summary>Path of the whisper transcript, next to the audio.</summary>
    public static string TranscriptPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "transcript.txt");

    /// <summary>
    /// Path of the uncorrected transcript copy the optional spelling
    /// correction works from (<c>transcript.raw.txt</c>). It is what makes
    /// the step idempotent: a transcript no newer than its raw copy has
    /// already been corrected (see <c>RecordingService.CorrectTranscriptAsync</c>).
    /// </summary>
    public static string RawTranscriptPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "transcript.raw.txt");

    /// <summary>Path of the llama summary, next to the audio.</summary>
    public static string SummaryPath(string recordingsDir, string recordingId) =>
        Path.Combine(RecordingDir(recordingsDir, recordingId), "summary.md");

    /// <summary>One recording that already exists in the recordings directory.</summary>
    public sealed record LocalRecording(string Id, DateTime StartedAt, bool HasAudio, bool HasTranscript, bool HasSummary)
    {
        /// <summary>True when the recording is fully processed (audio + transcript + summary).</summary>
        public bool IsComplete => HasAudio && HasTranscript && HasSummary;
    }

    /// <summary>
    /// Scans the recordings directory for per-recording subdirectories: every
    /// directory that is named like a unix timestamp (device ids) or that
    /// contains an audio file (cloud downloads, imports) is reported. The
    /// start time comes from the id (timestamps) or from the audio file.
    /// </summary>
    public static IReadOnlyList<LocalRecording> ListLocal(string recordingsDir)
    {
        if (!Directory.Exists(recordingsDir))
        {
            return [];
        }

        var result = new List<LocalRecording>();
        foreach (var dir in Directory.EnumerateDirectories(recordingsDir).OrderBy(d => d, StringComparer.Ordinal))
        {
            var id = Path.GetFileName(dir);
            var isTimestamp = long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix);
            var audio = FindAudio(recordingsDir, id);
            if (isTimestamp is false && audio is null)
            {
                continue; // not a recording (no audio, no device-style id)
            }

            var startedAt = isTimestamp
                ? DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime
                : File.GetLastWriteTime(audio!);
            result.Add(new LocalRecording(
                id,
                startedAt,
                audio is not null || File.Exists(AsrPath(recordingsDir, id)),
                File.Exists(TranscriptPath(recordingsDir, id)),
                File.Exists(SummaryPath(recordingsDir, id))));
        }

        return result;
    }
}
