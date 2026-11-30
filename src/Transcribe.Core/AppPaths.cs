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
/// What to do with a local source file after it is imported into the
/// recordings directory (see <see cref="PlaudSettings.InputHandling"/>).
/// </summary>
public enum InputFileHandling
{
    /// <summary>Leave the source file in place (the default).</summary>
    Keep,

    /// <summary>Delete the source file after a successful import.</summary>
    Delete,

    /// <summary>Move the source file into the recordings directory (FLAC files are moved; other formats are converted and then deleted).</summary>
    Move,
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
/// what the model recommendation considers; <see cref="Source"/> is the
/// remembered input source the workbench skips to on the start (<see
/// langword="null"/> = ask on the source page); <see cref="InputDir"/> is the
/// local input directory whose audio files are always added to the local
/// file list (<see langword="null"/> = none); <see cref="InputHandling"/>
/// is what to do with a local source file after it is imported;
/// <see cref="ModelsDir"/> is the custom model cache root (<see langword="null"/>
/// = <c>&lt;base&gt;/models</c>).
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
    string Language = "auto",
    bool AudioEnhance = false,
    string? Source = null,
    string? InputDir = null,
    InputFileHandling InputHandling = InputFileHandling.Keep,
    string? ModelsDir = null)
{
    /// <summary>The per-recording settings (keyed by the recording id); empty when none saved.</summary>
    public IReadOnlyDictionary<string, FileSettings> Files { get; init; } =
        new Dictionary<string, FileSettings>(StringComparer.Ordinal);

    /// <summary>The saved profiles (see <see cref="Profile"/>); empty when none saved.</summary>
    public IReadOnlyList<Profile> Profiles { get; init; } = [];
}

/// <summary>
/// The per-recording settings (saved in <c>plaud.json</c> under <c>files</c>,
/// keyed by the recording id): the applied profile (by name, <see
/// langword="null"/> = none, the run-wide defaults apply) and the
/// user-chosen speaker names (keyed by the raw diarization id, <see
/// langword="null"/> = none named). The recording's language and VAD come
/// from the profile (or the run-wide defaults without one), not from here.
/// </summary>
public sealed record FileSettings
{
    // The parameter names match the properties (the positional record had
    // them too), so the named-argument call sites keep working.
    public FileSettings(
        IReadOnlyDictionary<string, string>? Speakers = null,
        string? Profile = null)
    {
        this.Speakers = Speakers;
        this.Profile = Profile;
    }

    /// <summary>The speaker names (keyed by the raw diarization id); <see langword="null"/> = none named.</summary>
    public IReadOnlyDictionary<string, string>? Speakers { get; set; }

    /// <summary>The profile applied to this recording (by name); <see langword="null"/> = none.</summary>
    public string? Profile { get; set; }
}

/// <summary>
/// A named settings bundle the user can apply to individual recordings
/// (saved in <c>plaud.json</c> under <c>profiles</c>): the whisper/llama
/// models (<see langword="null"/> = the workbench's choice for the run), the
/// recording's language, the whisper hint (recording type + dictionary), the
/// speaker attribution, the pool of speaker names (the suggestions the
/// naming dialog offers after the diarization; <see langword="null"/> =
/// none), the audio enhancement (<see langword="null"/> = follow the
/// run-wide setting), the optional spelling correction of the transcript
/// (with its llama model, <see langword="null"/> = the effective
/// summarization model), and the Voice Activity Detection settings (on by
/// default with the whisper.cpp Silero values). A recording whose <see
/// cref="FileSettings.Profile"/> matches <see cref="Name"/> is processed
/// with this profile's settings instead of the run-wide ones (<see
/// cref="Resolve"/>).
/// </summary>
public sealed record Profile(
    string Name,
    string? WhisperModel = null,
    string? LlamaModel = null,
    string Language = "auto",
    string RecordingType = "general",
    string? Dictionary = null,
    bool SpeakerAttribution = false,
    /// <summary>
    /// The pool of speaker names the naming dialog offers when the speakers
    /// of one of the profile's recordings are named (after attribution). The
    /// order is not meaningful: a name is assigned to a concrete speaker
    /// only in the naming dialog, the pool is just the set of names offered
    /// there (plus the names the recording already has). <see
    /// langword="null"/> (or empty) = no suggestions.
    /// </summary>
    IReadOnlyList<string>? Speakers = null,
    bool? AudioEnhance = null,
    string? CorrectModel = null,
    bool SpellingCorrection = false,
    bool VadEnabled = true,
    double VadThreshold = 0.50,
    int VadMinSpeechMs = 200,
    int VadMinSilenceMs = 500,
    int VadSpeechPadMs = 200,
    double VadOverlap = 0.20)
{
    /// <summary>
    /// The profile's Voice Activity Detection settings (whisper's Silero
    /// model); <see langword="null"/> when VAD is off.
    /// </summary>
    public VadSettings? Vad => VadEnabled
        ? new VadSettings(VadThreshold, VadMinSpeechMs, VadMinSilenceMs, VadSpeechPadMs, VadOverlap)
        : null;
    /// <summary>
    /// The whisper initial prompt this profile implies (<see
    /// langword="null"/> = no hint) - it fully determines the hint for the
    /// recordings it is applied to, it does not fall back to the run-wide
    /// one.
    /// </summary>
    public string? Prompt => WhisperPrompt.Build(RecordingType, Dictionary);

    /// <summary>A short, human summary of the profile's content (for the profile list).</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (WhisperModel is not null)
            {
                parts.Add("whisper " + Models.Resolve("whisper", WhisperModel).Name);
            }

            if (LlamaModel is not null)
            {
                parts.Add("llama " + Models.Resolve("llama", LlamaModel).Name);
            }

            parts.Add(Models.Languages.FirstOrDefault(l => l.Code == Language)?.Name ?? Language);
            parts.Add(WhisperPrompt.Types.FirstOrDefault(t => t.Value == RecordingType)?.Name ?? RecordingType);
            if (Speakers is { Count: > 0 })
            {
                parts.Add($"{Speakers.Count} speaker name{(Speakers.Count == 1 ? "" : "s")}");
            }

            if (SpeakerAttribution)
            {
                parts.Add("attribution");
            }

            if (AudioEnhance is not null)
            {
                parts.Add(AudioEnhance.Value ? "audio enhanced" : "original audio");
            }

            if (SpellingCorrection)
            {
                parts.Add(CorrectModel is not null
                    ? "spelling correction (" + Models.Resolve("llama", CorrectModel).Name + ")"
                    : "spelling correction");
            }

            // VAD on with the defaults is the norm and not shown
            if (VadEnabled is false)
            {
                parts.Add("no VAD");
            }

            return string.Join(" - ", parts);
        }
    }

    /// <summary>
    /// The processing settings one recording gets: the file's profile
    /// (matched by name against <paramref name="profiles"/>), or the
    /// run-wide values when the file has no profile (or it no longer
    /// exists). With a profile: its models when set, its language always,
    /// its speaker attribution always, its whisper hint always (a profile
    /// without a hint means no hint; the run-wide hint only applies to
    /// recordings without a profile), its audio enhancement when it is not
    /// <see langword="null"/> (else the run-wide one), its spelling
    /// correction always (the run has no spelling correction), and its
    /// VAD settings always. Without a profile: the run-wide language and
    /// VAD-on with the whisper.cpp Silero defaults. The result is final:
    /// the values are what the run passes to the service for the recording.
    /// </summary>
    public static ResolvedProfile Resolve(
        FileSettings? file, IReadOnlyList<Profile> profiles,
        ModelInfo runWhisper, string? runPrompt, string runLanguage,
        bool runAttribution, bool runEnhance)
    {
        var profile = file?.Profile is { } name
            ? profiles.FirstOrDefault(p => p.Name == name)
            : null;
        if (profile is null)
        {
            return new ResolvedProfile(
                null, runWhisper, null, runPrompt, runAttribution, runEnhance,
                false, null, runLanguage, new VadSettings());
        }

        return new ResolvedProfile(
            profile,
            profile.WhisperModel is { } whisper ? Models.Resolve("whisper", whisper) : runWhisper,
            profile.LlamaModel is { } llama ? Models.Resolve("llama", llama) : null,
            profile.Prompt ?? "", // explicit: a profile without a hint means no hint
            profile.SpeakerAttribution,
            profile.AudioEnhance ?? runEnhance,
            profile.SpellingCorrection,
            profile.SpellingCorrection && profile.CorrectModel is { } correct
                ? Models.Resolve("llama", correct)
                : null,
            profile.Language,
            profile.Vad);
    }
}

/// <summary>
/// The resolved processing settings for one recording (see <see
/// cref="Profile.Resolve"/>): final, ready to pass to the service.
/// <see cref="LlamaModel"/> of <see langword="null"/> keeps the run's
/// selection (including the language-based one); <see
/// cref="InitialPrompt"/> of <see langword="null"/> means no prompt, the
/// empty string is an explicit "no hint" on a profile (whisper runs
/// without <c>--prompt</c> either way). <see cref="Vad"/> of
/// <see langword="null"/> = VAD off.
/// </summary>
public sealed record ResolvedProfile(
    Profile? Profile,
    ModelInfo WhisperModel,
    ModelInfo? LlamaModel,
    string? InitialPrompt,
    bool AttributeSpeakers,
    bool AudioEnhance,
    bool SpellingCorrection,
    ModelInfo? CorrectModel,
    string Language,
    VadSettings? Vad);

/// <summary>
/// Persistent Plaud state (<c>plaud.json</c>) in the base directory. Remembers
/// where Plaud Note recordings are saved, how they are pulled (backend + USB
/// mount point), which models the workbench should use, the optional whisper
/// initial-prompt settings, the optional speaker attribution (Hugging Face
/// token), the default recording language, the remembered input source (the
/// workbench's source step is skipped on the start when one is remembered),
/// and the per-recording settings (the applied profile + the speaker names),
/// so later starts do not ask again.
/// Schema 1 (recordings dir only), schema 2 (no prompt settings), schema 3
/// (no speaker attribution), schema 4 (no language), schema 5 (no
/// per-recording settings), schema 6 (no speaker names), schema 7 (no
/// profiles), schema 8 (no audio enhancement), schema 9 (no remembered
/// input source) and schema 10 (no custom model directory) files load with
/// the defaults filled in. Older files may still carry per-file language /
/// VAD settings that predate their move into the profile; those are ignored.
/// </summary>
public static class PlaudState
{
    public const string FileName = "plaud.json";
    public const int SchemaVersion = 11;
    private const int LegacySchemaVersion1 = 1;
    private const int LegacySchemaVersion2 = 2;
    private const int LegacySchemaVersion3 = 3;
    private const int LegacySchemaVersion4 = 4;
    private const int LegacySchemaVersion5 = 5;
    private const int LegacySchemaVersion6 = 6;
    private const int LegacySchemaVersion7 = 7;
    private const int LegacySchemaVersion8 = 8;
    private const int LegacySchemaVersion9 = 9;
    private const int LegacySchemaVersion10 = 10;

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
                        or LegacySchemaVersion4 or LegacySchemaVersion5 or LegacySchemaVersion6
                        or LegacySchemaVersion7 or LegacySchemaVersion8 or LegacySchemaVersion9
                        or LegacySchemaVersion10)))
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

            var source = GetString(root, "source");
            if (source is not null && source is not ("device" or "cloud" or "local"))
            {
                source = null; // an unknown source must not skip to a page that does not exist
            }

            var inputHandling = GetString(root, "input_handling") switch
            {
                "delete" => InputFileHandling.Delete,
                "move" => InputFileHandling.Move,
                _ => InputFileHandling.Keep,
            };

            var profiles = ParseProfiles(root, out var profileNames);
            var files = new Dictionary<string, FileSettings>(StringComparer.Ordinal);
            if (root.TryGetProperty("files", out var filesElement) && filesElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in filesElement.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Object)
                    {
                        var file = ParseFileSettings(entry.Value);
                        // a profile that no longer exists must not break the run
                        if (file.Profile is not null && profileNames.Contains(file.Profile) is false)
                        {
                            file = file with { Profile = null };
                        }

                        files[entry.Name] = file;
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
                language ?? "auto",
                GetBool(root, "audio_enhance"),
                source,
                GetString(root, "input_dir"),
                inputHandling,
                GetString(root, "models_dir"))
            {
                Files = files,
                Profiles = profiles,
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
        // the per-file language and VAD settings moved into the profile;
        // older files still carry them (language / vad_*) - they are ignored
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
            speakers.Count > 0 ? speakers : null,
            GetString(element, "profile"));
    }

    /// <summary>
    /// The saved profiles (skipping entries without a non-blank name and
    /// duplicate names, keeping the first); <paramref name="profileNames"/>
    /// gets the surviving names (for validating the per-file references).
    /// </summary>
    private static List<Profile> ParseProfiles(JsonElement root, out HashSet<string> profileNames)
    {
        profileNames = new HashSet<string>(StringComparer.Ordinal);
        var profiles = new List<Profile>();
        if (root.TryGetProperty("profiles", out var element) is false || element.ValueKind != JsonValueKind.Array)
        {
            return profiles;
        }

        foreach (var entry in element.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetString(entry, "name")?.Trim();
            if (string.IsNullOrWhiteSpace(name) || profileNames.Contains(name!))
            {
                continue; // no name (or a duplicate) - the entry is unusable
            }

            var language = GetString(entry, "language");
            if (language is not null && Models.Languages.Any(l => l.Code == language) is false)
            {
                language = "auto"; // a code the catalog does not know must not break the run
            }

            var recordingType = GetString(entry, "recording_type");
            if (recordingType is not null
                && WhisperPrompt.Types.Any(t => t.Value == recordingType) is false)
            {
                recordingType = "general";
            }

            // the pool of speaker names: blanks are dropped (they only made
            // sense in the old positional layout), non-strings count as blank
            var speakers = new List<string>();
            if (entry.TryGetProperty("speakers", out var speakersElement) && speakersElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var speaker in speakersElement.EnumerateArray())
                {
                    if (speaker.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(speaker.GetString()) is false)
                    {
                        speakers.Add(speaker.GetString()!.Trim());
                    }
                }
            }

            profileNames.Add(name);
            profiles.Add(new Profile(
                name,
                GetString(entry, "whisper_model"),
                GetString(entry, "llama_model"),
                language ?? "auto",
                recordingType ?? "general",
                GetString(entry, "dictionary"),
                GetBool(entry, "speaker_attribution"),
                speakers.Count > 0 ? speakers : null,
                GetBoolOrNull(entry, "audio_enhance"),
                GetString(entry, "correct_model"),
                GetBool(entry, "spelling_correction"),
                GetBool(entry, "vad_enabled", true),
                GetDouble(entry, "vad_threshold", 0.50),
                GetInt(entry, "vad_min_speech_ms", 200),
                GetInt(entry, "vad_min_silence_ms", 500),
                GetInt(entry, "vad_speech_pad_ms", 200),
                GetDouble(entry, "vad_overlap", 0.20)));
        }

        return profiles;
    }

    /// <summary>One profile entry of <c>plaud.json</c> (the nulls/defaults are omitted).</summary>
    private static object WriteProfile(Profile profile)
    {
        var entry = new Dictionary<string, object>
        {
            ["name"] = profile.Name,
            ["language"] = profile.Language,
            ["recording_type"] = profile.RecordingType,
            ["speaker_attribution"] = profile.SpeakerAttribution,
        };
        if (profile.WhisperModel is not null)
        {
            entry["whisper_model"] = profile.WhisperModel;
        }

        if (profile.LlamaModel is not null)
        {
            entry["llama_model"] = profile.LlamaModel;
        }

        if (profile.Dictionary is not null)
        {
            entry["dictionary"] = profile.Dictionary;
        }

        if (profile.Speakers is { Count: > 0 } speakers)
        {
            entry["speakers"] = speakers.ToList();
        }

        // the 3-state: null (follow the run-wide setting) is omitted
        if (profile.AudioEnhance is { } enhance)
        {
            entry["audio_enhance"] = enhance;
        }

        // the optional spelling correction: its off state and its default
        // model (the effective summarization model) are omitted
        if (profile.SpellingCorrection)
        {
            entry["spelling_correction"] = true;
            if (profile.CorrectModel is not null)
            {
                entry["correct_model"] = profile.CorrectModel;
            }
        }

        // VAD: the on/off is always written (like speaker attribution); the
        // numeric parameters only when they differ from the whisper.cpp
        // Silero defaults (custom values are kept even while VAD is off)
        var vadDefaults = new VadSettings();
        entry["vad_enabled"] = profile.VadEnabled;
        if (profile.VadThreshold != vadDefaults.Threshold)
        {
            entry["vad_threshold"] = profile.VadThreshold;
        }

        if (profile.VadMinSpeechMs != vadDefaults.MinSpeechDurationMs)
        {
            entry["vad_min_speech_ms"] = profile.VadMinSpeechMs;
        }

        if (profile.VadMinSilenceMs != vadDefaults.MinSilenceDurationMs)
        {
            entry["vad_min_silence_ms"] = profile.VadMinSilenceMs;
        }

        if (profile.VadSpeechPadMs != vadDefaults.SpeechPadMs)
        {
            entry["vad_speech_pad_ms"] = profile.VadSpeechPadMs;
        }

        if (profile.VadOverlap != vadDefaults.SamplesOverlap)
        {
            entry["vad_overlap"] = profile.VadOverlap;
        }

        return entry;
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement root, string name, bool fallback = false) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    /// <summary>A tri-state boolean: <see langword="null"/> when the key is missing (or not a boolean).</summary>
    private static bool? GetBoolOrNull(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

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
            ["audio_enhance"] = settings.AudioEnhance,
            ["source"] = settings.Source,
            ["input_dir"] = settings.InputDir,
            ["input_handling"] = settings.InputHandling switch
            {
                InputFileHandling.Delete => "delete",
                InputFileHandling.Move => "move",
                _ => "keep",
            },
            ["models_dir"] = settings.ModelsDir is null ? null : Path.GetFullPath(settings.ModelsDir),
            ["profiles"] = settings.Profiles.Select(WriteProfile).ToList(),
            ["files"] = settings.Files.ToDictionary(
                f => f.Key,
                f =>
                {
                    // the per-file language and VAD moved into the profile;
                    // only the applied profile and the speaker names remain
                    var file = new Dictionary<string, object>();
                    if (f.Value.Speakers is { Count: > 0 } names)
                    {
                        // the speaker names (keyed by the raw diarization id)
                        file["speakers"] = names.ToDictionary(n => n.Key, n => n.Value);
                    }

                    if (f.Value.Profile is not null)
                    {
                        file["profile"] = f.Value.Profile;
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

    /// <summary>
    /// Convenience: remembers the workbench's input source ("device" |
    /// "cloud" | "local"), keeping the other settings; <see langword="null"/>
    /// forgets it (the source page is shown on the start).
    /// </summary>
    public static void SaveSource(string? source, string? baseDir = null)
    {
        var current = Load(baseDir) ?? new PlaudSettings(
            AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        Save(current with { Source = source }, baseDir);
    }

    /// <summary>Convenience: the saved input directory, or <see langword="null"/> when not set.</summary>
    public static string? LoadInputDir(string? baseDir = null) => Load(baseDir)?.InputDir;

    /// <summary>Convenience: remembers the input directory, keeping the other settings.</summary>
    public static void SaveInputDir(string? inputDir, string? baseDir = null)
    {
        var current = Load(baseDir) ?? new PlaudSettings(
            AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        Save(current with { InputDir = inputDir }, baseDir);
    }

    /// <summary>Convenience: remembers how imported input files are handled, keeping the other settings.</summary>
    public static void SaveInputHandling(InputFileHandling handling, string? baseDir = null)
    {
        var current = Load(baseDir) ?? new PlaudSettings(
            AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        Save(current with { InputHandling = handling }, baseDir);
    }
}
