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
    string Language = "auto");

/// <summary>
/// Persistent Plaud state (<c>plaud.json</c>) in the base directory. Remembers
/// where Plaud Note recordings are saved, how they are pulled (backend + USB
/// mount point), which models the workbench should use, the optional whisper
/// initial-prompt settings, the optional speaker attribution (Hugging Face
/// token), and the recording's language, so later starts do not ask again.
/// Schema 1 (recordings dir only), schema 2 (no prompt settings), schema 3
/// (no speaker attribution) and schema 4 (no language) files load with the
/// defaults filled in.
/// </summary>
public static class PlaudState
{
    public const string FileName = "plaud.json";
    public const int SchemaVersion = 5;
    private const int LegacySchemaVersion1 = 1;
    private const int LegacySchemaVersion2 = 2;
    private const int LegacySchemaVersion3 = 3;
    private const int LegacySchemaVersion4 = 4;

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
                        or LegacySchemaVersion4)))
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
                language ?? "auto");
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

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
