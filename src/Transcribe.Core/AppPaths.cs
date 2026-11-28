using System.Text.Json;

namespace Transcribe.Core;

/// <summary>Well-known locations used by the app.</summary>
public static class AppPaths
{
    /// <summary>Base directory for tools, models and state: <c>%APPDATA%\transcribe</c>.</summary>
    public static string BaseDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "transcribe");

    /// <summary>Scratch area for downloads and builds: <c>%TEMP%\transcribe</c>.</summary>
    public static string BuildArea => Provisioner.DefaultBuildArea();

    /// <summary>Default recordings directory: a <c>transcribe</c> subfolder of the Documents folder.</summary>
    public static string DefaultRecordingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "transcribe");
}

/// <summary>
/// The saved Plaud settings. <see cref="Backend"/> and <see cref="Mount"/> select
/// how recordings are pulled; <see cref="WhisperModel"/> / <see cref="LlamaModel"/>
/// are model file names (see <see cref="Models.Resolve"/>), <see langword="null"/>
/// = use the recommendation for this machine; <see cref="WhisperRecordingType"/>
/// / <see cref="WhisperDictionary"/> feed the optional whisper initial prompt
/// (see <see cref="WhisperPrompt"/>) - <see langword="null"/> = no hint;
/// <see cref="SpeakerAttribution"/> turns on the optional pyannote speaker
/// labels, <see cref="HfToken"/> is the Hugging Face token they need
/// (<see langword="null"/> = not set); <see cref="Language"/> is the recording's
/// language (whisper's <c>-l</c> code, <c>auto</c> = auto-detect) - it is also
/// what the model recommendation considers.
/// </summary>
public sealed record PlaudSettings(
    string RecordingsDir,
    string Backend,
    string? Mount,
    string? WhisperModel,
    string? LlamaModel,
    string? WhisperRecordingType = null,
    string? WhisperDictionary = null,
    bool SpeakerAttribution = false,
    string? HfToken = null,
    string Language = "auto")
{
    /// <summary>The per-recording settings (keyed by the recording id); empty when none saved.</summary>
    public IReadOnlyDictionary<string, FileSettings> Files { get; init; } =
        new Dictionary<string, FileSettings>(StringComparer.Ordinal);
}

/// <summary>
/// The per-recording settings (saved in <c>plaud.json</c> under <c>files</c>,
/// keyed by the recording id): the recording's language, its Voice Activity
/// Detection settings, and the user-chosen speaker names (keyed by the raw
/// diarization id, <see langword="null"/> = none named). A missing entry
/// loads as the defaults: auto-detect the language, VAD on with the
/// whisper.cpp Silero values.
/// </summary>
public sealed record FileSettings(
    string Language = "auto",
    bool VadEnabled = true,
    double VadThreshold = 0.50,
    int VadMinSpeechMs = 200,
    int VadMinSilenceMs = 500,
    int VadSpeechPadMs = 200,
    double VadOverlap = 0.20,
    IReadOnlyDictionary<string, string>? Speakers = null);

/// <summary>
/// Persistent Plaud state (<c>plaud.json</c>) in the base directory. Remembers
/// where Plaud Note recordings are saved, how they are pulled (backend + USB
/// mount point), which models the workbench should use, the optional whisper
/// initial-prompt settings, the optional speaker attribution (Hugging Face
/// token), the default recording language, and the per-recording settings
/// (language + VAD + speaker names), so later starts do not ask again.
/// Schema 1 (recordings dir only), schema 2 (no prompt settings), schema 3
/// (no speaker attribution), schema 4 (no language), schema 5 (no
/// per-recording settings) and schema 6 (no speaker names) files load with
/// the defaults filled in.
/// </summary>
public static class PlaudState
{
    public const string FileName = "plaud.json";
    public const int SchemaVersion = 7;
    private const int LegacySchemaVersion1 = 1;
    private const int LegacySchemaVersion2 = 2;
    private const int LegacySchemaVersion3 = 3;
    private const int LegacySchemaVersion4 = 4;
    private const int LegacySchemaVersion5 = 5;
    private const int LegacySchemaVersion6 = 6;

    public static string StateFile(string? baseDir = null) =>
        Path.Combine(baseDir ?? AppPaths.BaseDir, FileName);

    /// <summary>The saved settings, or <see langword="null"/> when not set / unreadable.</summary>
    public static PlaudSettings? Load(string? baseDir = null)
    {
        var path = StateFile(baseDir);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || root.TryGetProperty("schema", out var schema) is false
                || (schema.GetInt32() is not
                    (SchemaVersion or LegacySchemaVersion1 or LegacySchemaVersion2 or LegacySchemaVersion3
                        or LegacySchemaVersion4 or LegacySchemaVersion5 or LegacySchemaVersion6)))
            {
                return null;
            }

            if (root.TryGetProperty("recordings_dir", out var dir) is false || dir.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var backend = GetString(root, "backend");
            if (backend is not null && !Plaud.Backends.Contains(backend, StringComparer.Ordinal))
            {
                backend = "ble";
            }

            var language = GetString(root, "language");
            if (language is not null && Models.Languages.Any(l => l.Code == language) is false)
            {
                language = "auto"; // a code the catalog does not know must not break the run
            }

            var files = new Dictionary<string, FileSettings>(StringComparer.Ordinal);
            if (root.TryGetProperty("files", out var filesElement) && filesElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in filesElement.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Object)
                    {
                        files[entry.Name] = ParseFileSettings(entry.Value);
                    }
                }
            }

            return new PlaudSettings(
                dir.GetString()!,
                backend ?? "ble",
                GetString(root, "mount"),
                GetString(root, "whisper_model"),
                GetString(root, "llama_model"),
                GetString(root, "whisper_recording_type"),
                GetString(root, "whisper_dictionary"),
                GetBool(root, "speaker_attribution"),
                GetString(root, "hf_token"),
                language ?? "auto")
            {
                Files = files,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The saved per-recording settings for <paramref name="id"/>
    /// (<see langword="null"/> when none saved - the defaults then apply).
    /// </summary>
    public static FileSettings? LoadFileSettings(string id, string? baseDir = null) =>
        Load(baseDir)?.Files.TryGetValue(id, out var settings) is true ? settings : null;

    /// <summary>Saves the per-recording settings for <paramref name="id"/>, keeping the other settings.</summary>
    public static void SaveFileSettings(string id, FileSettings settings, string? baseDir = null)
    {
        var current = Load(baseDir) ?? new PlaudSettings(
            AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        var files = new Dictionary<string, FileSettings>(current.Files, StringComparer.Ordinal);
        files[id] = settings;
        Save(current with { Files = files }, baseDir);
    }

    private static FileSettings ParseFileSettings(JsonElement element)
    {
        var language = GetString(element, "language");
        if (language is not null && Models.Languages.Any(l => l.Code == language) is false)
        {
            language = "auto"; // a code the catalog does not know must not break the run
        }

        var speakers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.TryGetProperty("speakers", out var speakersElement) && speakersElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in speakersElement.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(entry.Value.GetString()))
                {
                    speakers[entry.Name] = entry.Value.GetString()!.Trim();
                }
            }
        }

        return new FileSettings(
            language ?? "auto",
            GetBool(element, "vad_enabled", true),
            GetDouble(element, "vad_threshold", 0.50),
            GetInt(element, "vad_min_speech_ms", 200),
            GetInt(element, "vad_min_silence_ms", 500),
            GetInt(element, "vad_speech_pad_ms", 200),
            GetDouble(element, "vad_overlap", 0.20),
            speakers.Count > 0 ? speakers : null);
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement root, string name, bool fallback = false) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    private static double GetDouble(JsonElement root, string name, double fallback) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : fallback;

    private static int GetInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var i)
            ? i
            : fallback;

    /// <summary>Writes the settings (atomic write); a <paramref name="baseDir"/> of <see langword="null"/> uses the app base.</summary>
    public static void Save(PlaudSettings settings, string? baseDir = null)
    {
        var basePath = Path.GetFullPath(baseDir ?? AppPaths.BaseDir);
        Directory.CreateDirectory(basePath);
        var document = new Dictionary<string, object>
        {
            ["schema"] = SchemaVersion,
            ["updated_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            ["recordings_dir"] = Path.GetFullPath(settings.RecordingsDir),
            ["backend"] = settings.Backend,
            ["mount"] = settings.Mount,
            ["whisper_model"] = settings.WhisperModel,
            ["llama_model"] = settings.LlamaModel,
            ["whisper_recording_type"] = settings.WhisperRecordingType,
            ["whisper_dictionary"] = settings.WhisperDictionary,
            ["speaker_attribution"] = settings.SpeakerAttribution,
            ["hf_token"] = settings.HfToken,
            ["language"] = settings.Language,
            ["files"] = settings.Files.ToDictionary(
                f => f.Key,
                f =>
                {
                    var file = new Dictionary<string, object>
                    {
                        ["language"] = f.Value.Language,
                        ["vad_enabled"] = f.Value.VadEnabled,
                        ["vad_threshold"] = f.Value.VadThreshold,
                        ["vad_min_speech_ms"] = f.Value.VadMinSpeechMs,
                        ["vad_min_silence_ms"] = f.Value.VadMinSilenceMs,
                        ["vad_speech_pad_ms"] = f.Value.VadSpeechPadMs,
                        ["vad_overlap"] = f.Value.VadOverlap,
                    };
                    if (f.Value.Speakers is { Count: > 0 } names)
                    {
                        // the speaker names (keyed by the raw diarization id)
                        file["speakers"] = names.ToDictionary(n => n.Key, n => n.Value);
                    }

                    return file;
                }),
        };

        AtomicWrite.Write(
            StateFile(basePath),
            JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    /// <summary>Convenience: the saved recordings directory, or <see langword="null"/> when not set.</summary>
    public static string? LoadRecordingsDir(string? baseDir = null) => Load(baseDir)?.RecordingsDir;

    /// <summary>Convenience: remembers the recordings directory, keeping the other settings.</summary>
    public static void SaveRecordingsDir(string recordingsDir, string? baseDir = null)
    {
        var current = Load(baseDir) ?? new PlaudSettings(
            AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        Save(current with { RecordingsDir = recordingsDir }, baseDir);
    }
}
