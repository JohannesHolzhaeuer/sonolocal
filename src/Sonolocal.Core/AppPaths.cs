using System.Globalization;
using System.Text.Json;

namespace Sonolocal.Core;

/// <summary>Well-known locations used by the app.</summary>
public static class AppPaths
{
    /// <summary>Base directory for tools, models and state: <c>%APPDATA%\sonolocal</c>.</summary>
    public static string BaseDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "sonolocal");

    /// <summary>Scratch area for downloads and builds: <c>%TEMP%\sonolocal</c>.</summary>
    public static string BuildArea => Provisioner.DefaultBuildArea();

    /// <summary>Default recordings directory: a <c>transcribe</c> subfolder of the Documents folder.</summary>
    public static string DefaultRecordingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "sonolocal");
}

/// <summary>
/// The saved application settings. <see cref="Backend"/> and <see cref="Mount"/>
/// are technical legacy values: older settings files remember how device
/// recordings were pulled, and they are only retained so those files still
/// load unchanged (device sourcing is gone); <see cref="WhisperModel"/> /
/// <see cref="LlamaModel"/> are model file names (see <see cref="Models.Resolve"/>),
/// <see langword="null"/> = use the recommendation for this machine;
/// <see cref="WhisperRecordingType"/> / <see cref="WhisperDictionary"/> feed
/// the optional whisper initial prompt (see <see cref="WhisperPrompt"/>) -
/// <see langword="null"/> = no hint; <see cref="SpeakerAttribution"/> turns on
/// the optional pyannote speaker labels, <see cref="HfToken"/> is the Hugging
/// Face token they need (<see langword="null"/> = not set): a pasted access
/// token or the token of the app's Hugging Face sign-in (<see
/// cref="HuggingFaceAccount"/>), whose <see cref="HfRefreshToken"/> renews it
/// before <see cref="HfExpiresAt"/> (<see langword="null"/> = it does not
/// expire or was pasted) and whose user is <see cref="HfUser"/> (<see
/// langword="null"/> = unknown);
/// <see cref="AudioEnhance"/> is the run-wide audio preprocessing default (on
/// by default); <see cref="Source"/> is the remembered workbench source
/// (<see langword="null"/> = ask on the source page); <see cref="InputDir"/>
/// is the local input directory whose audio files are always added to the
/// local file list (<see langword="null"/> = none); <see cref="ModelsDir"/> is
/// the custom model cache root (<see langword="null"/> = <c>&lt;base&gt;/models</c>);
/// <see cref="SummaryLanguage"/> is the language the summary card is written
/// in (a code of <see cref="Models.Languages"/>; <see langword="null"/> = the
/// operating system's language); <see cref="TranscribeModel"/> is the
/// Transcribe 2 model file the profiles that use Transcribe 2 transcribe
/// with (<see langword="null"/> = the catalog's default).
/// </summary>
public sealed record AppSettings(
    string RecordingsDir,
    string Backend,
    string? Mount,
    string? WhisperModel,
    string? LlamaModel,
    string? WhisperRecordingType = null,
    string? WhisperDictionary = null,
    bool SpeakerAttribution = false,
    string? HfToken = null,
    bool AudioEnhance = true,
    string? Source = null,
    string? InputDir = null,
    string? ModelsDir = null,
    string? SummaryLanguage = null,
    int? MaxTemperature = null,
    string? HfRefreshToken = null,
    DateTimeOffset? HfExpiresAt = null,
    string? HfUser = null,
    string? TranscribeModel = null)
{
    /// <summary>The per-recording settings (keyed by the recording id); empty when none saved.</summary>
    public IReadOnlyDictionary<string, FileSettings> Files { get; init; } =
        new Dictionary<string, FileSettings>(StringComparer.Ordinal);

    /// <summary>The saved profiles (see <see cref="Profile"/>); empty when none saved.</summary>
    public IReadOnlyList<Profile> Profiles { get; init; } = [];

    /// <summary>
    /// The models added through the Hugging Face search (family <c>llama</c>;
    /// see <see cref="HuggingFaceHub.ModelFor"/>), kept so a saved model file
    /// name resolves to its entry with the estimates and the Hub's hashes.
    /// </summary>
    public IReadOnlyList<ModelInfo> HubModels { get; init; } = [];
}

/// <summary>
/// The per-recording settings (saved in <c>sonolocal.json</c> under <c>files</c>,
/// keyed by the recording id): the applied profile (by name, <see
/// langword="null"/> = none, the run-wide defaults apply), the
/// user-chosen speaker names (keyed by the raw diarization id, <see
/// langword="null"/> = none named) and the recording date the user picked
/// (<see langword="null"/> = the date of the audio file, or of the recording
/// id). The recording's language and VAD come
/// from the profile (or the run-wide defaults without one), not from here.
/// </summary>
public sealed record FileSettings
{
    // The parameter names match the properties (the positional record had
    // them too), so the named-argument call sites keep working.
    public FileSettings(
        IReadOnlyDictionary<string, string>? Speakers = null,
        string? Profile = null,
        DateTime? Date = null)
    {
        this.Speakers = Speakers;
        this.Profile = Profile;
        this.Date = Date;
    }

    /// <summary>The speaker names (keyed by the raw diarization id); <see langword="null"/> = none named.</summary>
    public IReadOnlyDictionary<string, string>? Speakers { get; set; }

    /// <summary>The profile applied to this recording (by name); <see langword="null"/> = none.</summary>
    public string? Profile { get; set; }

    /// <summary>The date the user picked for the recording (<see langword="null"/> = none picked: the audio file's date applies).</summary>
    public DateTime? Date { get; set; }
}

/// <summary>
/// A named settings bundle the user can apply to individual recordings
/// (saved in <c>sonolocal.json</c> under <c>profiles</c>): the recording's
/// language, the whisper hint (recording type + dictionary), the speaker
/// attribution, the pool of speaker names (the suggestions the naming dialog
/// offers after the diarization; <see langword="null"/> = none), the explicit
/// audio enhancement choice (on by default), the optional spelling correction
/// of the transcript, the summarization instructions, and the Voice Activity
/// Detection settings (on by default with the whisper.cpp Silero values),
/// and the speech recognition engine (whisper, or the optional Transcribe 2).
/// Models are deliberately not part of a profile: environment setup owns the
/// whisper and llama selections for every recording. A recording whose <see
/// cref="FileSettings.Profile"/> matches <see cref="Name"/> is processed
/// with this profile's settings instead of the run-wide ones (<see
/// cref="Resolve"/>).
/// </summary>
public sealed record Profile(
    string Name,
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
    bool AudioEnhance = true,
    bool SpellingCorrection = false,
    bool VadEnabled = true,
    double VadThreshold = 0.50,
    int VadMinSpeechMs = 200,
    int VadMinSilenceMs = 500,
    int VadSpeechPadMs = 200,
    double VadOverlap = 0.20,
    /// <summary>
    /// Additional free-form summarization instructions, appended to the
    /// fixed summary card schema (see <see cref="SummaryCardPrompt"/>).
    /// Empty (the default) = the schema alone.
    /// </summary>
    string SummaryPrompt = "",
    /// <summary>
    /// The expected number of speakers for the speaker attribution (1 to
    /// <see cref="Diarization.MaxSpeakers"/>); <see langword="null"/> (the
    /// default) lets pyannote guess. A count keeps the clustering from
    /// merging acoustically similar voices into one speaker.
    /// </summary>
    int? SpeakerCount = null,
    /// <summary>
    /// The speech recognition engine the profile's recordings are
    /// transcribed with: <see cref="Transcribe2.WhisperEngine"/> (whisper,
    /// the default) or <see cref="Transcribe2.Engine"/> (Cohere Transcribe 2
    /// through llama.cpp's server, the optional component). The model
    /// itself is not a profile setting: the environment's whisper or
    /// Transcribe 2 selection applies (<see cref="Models.TranscribeModels"/>).
    /// </summary>
    string Transcriber = Transcribe2.WhisperEngine)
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

    /// <summary>Whether the profile transcribes with Transcribe 2 instead of whisper (<see cref="Transcriber"/>).</summary>
    public bool UsesTranscribe2 => Transcriber == Transcribe2.Engine;

    /// <summary>A short, human summary of the profile's content (for the profile list).</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            parts.Add(Models.Languages.FirstOrDefault(l => l.Code == Language)?.Name ?? Language);
            parts.Add(WhisperPrompt.Types.FirstOrDefault(t => t.Value == RecordingType)?.Name ?? RecordingType);
            if (UsesTranscribe2)
            {
                parts.Add("Transcribe 2");
            }

            if (Speakers is { Count: > 0 })
            {
                parts.Add($"{Speakers.Count} speaker name{(Speakers.Count == 1 ? "" : "s")}");
            }

            if (SpeakerAttribution)
            {
                parts.Add("attribution");
            }

            parts.Add(AudioEnhance ? "audio enhanced" : "original audio");

            if (SpellingCorrection)
            {
                parts.Add("spelling correction");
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
    /// exists). With a profile: its language always, its speaker attribution
    /// always, its whisper hint always (a profile without a hint means no
    /// hint; the run-wide hint only applies to recordings without a profile),
    /// its explicit audio enhancement choice, its spelling correction always
    /// (the run has no spelling correction), and its VAD settings always. Models are not resolved here:
    /// the environment's selections are supplied to the service for the run.
    /// Without a profile: the language is detected (<c>auto</c>) and VAD is on
    /// with the whisper.cpp Silero defaults. The result is final: the values
    /// are what the run passes to the service for the recording.
    /// </summary>
    public static ResolvedProfile Resolve(
        FileSettings? file, IReadOnlyList<Profile> profiles,
        string? runPrompt, bool runAttribution, bool runEnhance)
    {
        var profile = file?.Profile is { } name
            ? profiles.FirstOrDefault(p => p.Name == name)
            : null;
        if (profile is null)
        {
            return new ResolvedProfile(
                null, runPrompt, runAttribution, runEnhance,
                false, "auto", new VadSettings(), Transcribe2.WhisperEngine);
        }

        return new ResolvedProfile(
            profile,
            profile.Prompt ?? "", // explicit: a profile without a hint means no hint
            profile.SpeakerAttribution,
            profile.AudioEnhance,
            profile.SpellingCorrection,
            profile.Language,
            profile.Vad,
            profile.Transcriber);
    }

    /// <summary>
    /// The recording language the model recommendation assumes for the saved
    /// <paramref name="profiles"/>: the first concrete non-English language a
    /// profile names (the recommendation skips the English-centric models for
    /// it), or <c>auto</c> when no profile does (no language preference then).
    /// The language is a profile setting; without one, whisper detects it.
    /// </summary>
    public static string RecommendationLanguage(IReadOnlyList<Profile> profiles) =>
        profiles.Select(p => p.Language).FirstOrDefault(Models.IsNonEnglish) ?? "auto";
}

/// <summary>
/// The resolved processing settings for one recording (see <see
/// cref="Profile.Resolve"/>): final, ready to pass to the service. Models are
/// intentionally absent; environment setup supplies them to the service.
/// <see cref="InitialPrompt"/> of <see langword="null"/> means no prompt, the
/// empty string is an explicit "no hint" on a profile (whisper runs without
/// <c>--prompt</c> either way). <see cref="Vad"/> of <see langword="null"/> =
/// VAD off. <see cref="Transcriber"/> names the speech recognition engine
/// (<see cref="Transcribe2.WhisperEngine"/> or <see cref="Transcribe2.Engine"/>);
/// the prompt and the VAD settings only apply to whisper.
/// </summary>
public sealed record ResolvedProfile(
    Profile? Profile,
    string? InitialPrompt,
    bool AttributeSpeakers,
    bool AudioEnhance,
    bool SpellingCorrection,
    string Language,
    VadSettings? Vad,
    string Transcriber = Transcribe2.WhisperEngine)
{
    /// <summary>Whether the recording is transcribed with Transcribe 2 instead of whisper.</summary>
    public bool UsesTranscribe2 => Transcriber == Transcribe2.Engine;
}

/// <summary>
/// Persistent application state (<c>sonolocal.json</c>) in the base directory. Remembers
/// the recordings directory, the legacy device backend / USB mount point
/// (technical values from older files; they no longer source anything), which
/// models the workbench should use, the optional whisper initial-prompt
/// settings, the optional speaker attribution (Hugging Face token), the
/// remembered workbench source, the custom model directory, and the
/// per-recording settings (the applied profile + the speaker names), so later
/// starts do not ask again.
/// Schema 1 (recordings dir only), schema 2 (no prompt settings), schema 3
/// (no speaker attribution), schema 4 (no language), schema 5 (no
/// per-recording settings), schema 6 (no speaker names), schema 7 (no
/// profiles), schema 8 (no audio enhancement), schema 9 (no remembered
/// input source), schema 10 (no custom model directory), schema 11 (profiles
/// could contain model selections), schema 12 (profiles could follow the
/// run-wide audio enhancement), schema 13 (local source handling was
/// configurable), schema 14 (no per-profile summarization prompt), schema 15
/// (no OpenAI-compatible API providers), schema 16 (no summary language),
/// schema 17 (OpenAI-compatible API providers, which are no longer supported)
/// and schema 18 (a run-wide recording language, which is a profile setting
/// now and is ignored) files load with the defaults filled in; legacy profile
/// model keys, the API provider entries, the run-wide language and input
/// handling are ignored and missing audio choices default to on.
/// Older files may still carry per-file language / VAD settings that predate
/// their move into the profile; those are ignored. Saving always writes
/// <c>sonolocal.json</c>.
/// </summary>
public static class AppState
{
    public const string FileName = "sonolocal.json";
    public const int SchemaVersion = 21;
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
    private const int LegacySchemaVersion11 = 11;
    private const int LegacySchemaVersion12 = 12;
    private const int LegacySchemaVersion13 = 13;
    private const int LegacySchemaVersion14 = 14;
    private const int LegacySchemaVersion15 = 15;
    private const int LegacySchemaVersion16 = 16;
    private const int LegacySchemaVersion17 = 17;
    private const int LegacySchemaVersion18 = 18;
    private const int LegacySchemaVersion19 = 19;
    private const int LegacySchemaVersion20 = 20;

    /// <summary>
    /// The technical legacy backend values an older settings file may carry;
    /// anything else falls back to the first entry. They no longer select a
    /// source.
    /// </summary>
    private static readonly IReadOnlyList<string> LegacyBackends = ["ble", "usb"];

    public static string StateFile(string? baseDir = null) =>
        Path.Combine(baseDir ?? AppPaths.BaseDir, FileName);

    /// <summary>The saved settings, or <see langword="null"/> when not set / unreadable.</summary>
    public static AppSettings? Load(string? baseDir = null)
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
                        or LegacySchemaVersion10 or LegacySchemaVersion11 or LegacySchemaVersion12
                        or LegacySchemaVersion13 or LegacySchemaVersion14 or LegacySchemaVersion15
                    or LegacySchemaVersion16 or LegacySchemaVersion17 or LegacySchemaVersion18
                    or LegacySchemaVersion19 or LegacySchemaVersion20)))
            {
                return null;
            }

            if (root.TryGetProperty("recordings_dir", out var dir) is false || dir.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var backend = GetString(root, "backend");
            if (backend is not null && !LegacyBackends.Contains(backend, StringComparer.Ordinal))
            {
                backend = LegacyBackends[0];
            }

            // the summary language: only a language the summary can be written in counts;
            // anything else (auto, unknown, missing) is the default - the operating system's language
            var summaryLanguage = GetString(root, "summary_language");
            if (Models.Languages.Any(l => l.Code == summaryLanguage && l.Code != "auto") is false)
            {
                summaryLanguage = null;
            }

            var source = GetString(root, "source");
            if (source is not "local")
            {
                source = null; // an older (or unknown) source must not skip to a page that does not exist
            }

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

            return new AppSettings(
                dir.GetString()!,
                backend ?? LegacyBackends[0],
                GetString(root, "mount"),
                GetString(root, "whisper_model"),
                GetString(root, "llama_model"),
                GetString(root, "whisper_recording_type"),
                GetString(root, "whisper_dictionary"),
                GetBool(root, "speaker_attribution"),
                GetString(root, "hf_token"),
                GetBool(root, "audio_enhance", true),
                source,
                GetString(root, "input_dir"),
                GetString(root, "models_dir"),
                summaryLanguage,
                GetIntOrNull(root, "max_temperature") is { } max && max is > 0 and <= 150 ? max : null,
                GetString(root, "hf_refresh_token"),
                GetDateTimeOffsetOrNull(root, "hf_expires_at"),
                GetString(root, "hf_user"),
                GetString(root, "transcribe_model"))
            {
                Files = files,
                Profiles = profiles,
                HubModels = HubModelsFile.Parse(root),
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
        var current = Load(baseDir) ?? new AppSettings(
            AppPaths.DefaultRecordingsDir, LegacyBackends[0], null, null, null);
        var files = new Dictionary<string, FileSettings>(current.Files, StringComparer.Ordinal);
        files[id] = settings;
        Save(current with { Files = files }, baseDir);
    }

    /// <summary>
    /// Removes the saved per-recording settings for <paramref name="id"/>
    /// (a no-op when no state file or no entry for the id exists).
    /// </summary>
    public static void DeleteFileSettings(string id, string? baseDir = null)
    {
        var current = Load(baseDir);
        if (current is null)
        {
            return;
        }

        var files = new Dictionary<string, FileSettings>(current.Files, StringComparer.Ordinal);
        if (files.Remove(id) is false)
        {
            return; // no entry for this recording; leave the state untouched
        }

        Save(current with { Files = files }, baseDir);
    }

    /// <summary>
    /// Saves the profiles and, when the profile <paramref name="renamedFrom"/>
    /// was renamed to <paramref name="renamedTo"/>, re-points every recording's
    /// saved profile reference (keyed by name) to the new name in the same
    /// write, so no recording loses its profile through a rename.
    /// </summary>
    public static void SaveProfiles(
        IReadOnlyList<Profile> profiles, string baseDir,
        string? renamedFrom = null, string? renamedTo = null)
    {
        var current = Load(baseDir) ?? new AppSettings(
            AppPaths.DefaultRecordingsDir, LegacyBackends[0], null, null, null);
        var files = current.Files;
        if (renamedFrom is not null && renamedTo is not null && renamedFrom != renamedTo)
        {
            var renamed = new Dictionary<string, FileSettings>(current.Files, StringComparer.Ordinal);
            foreach (var (id, settings) in current.Files)
            {
                if (settings.Profile == renamedFrom)
                {
                    renamed[id] = settings with { Profile = renamedTo };
                }
            }

            files = renamed;
        }

        Save(current with { Files = files, Profiles = profiles }, baseDir);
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
            GetString(element, "profile"),
            // the picked date: the local date and time of day, "2026-12-15T10:32:00"
            element.TryGetProperty("date", out var date) && date.ValueKind == JsonValueKind.String
            && DateTime.TryParseExact(date.GetString(), "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var picked)
                ? picked
                : null);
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
            // Model keys from schema 11 and older are intentionally ignored:
            // environment setup owns the models for every recording.
            profiles.Add(new Profile(
                name,
                language ?? "auto",
                recordingType ?? "general",
                GetString(entry, "dictionary"),
                GetBool(entry, "speaker_attribution"),
                speakers.Count > 0 ? speakers : null,
                GetBool(entry, "audio_enhance", true),
                GetBool(entry, "spelling_correction"),
                GetBool(entry, "vad_enabled", true),
                GetDouble(entry, "vad_threshold", 0.50),
                GetInt(entry, "vad_min_speech_ms", 200),
                GetInt(entry, "vad_min_silence_ms", 500),
                GetInt(entry, "vad_speech_pad_ms", 200),
                GetDouble(entry, "vad_overlap", 0.20),
                GetString(entry, "summary_prompt") ?? "",
                entry.TryGetProperty("speaker_count", out var speakerCount) && speakerCount.ValueKind == JsonValueKind.Number
                    ? speakerCount.GetInt32()
                    : null,
                // the transcriber: an unknown value is whisper (the default)
                Transcribe2.EngineOf(GetString(entry, "transcriber"))));
        }

        return profiles;
    }

    /// <summary>One profile entry of <c>sonolocal.json</c> (the nulls/defaults are omitted).</summary>
    private static object WriteProfile(Profile profile)
    {
        var entry = new Dictionary<string, object>
        {
            ["name"] = profile.Name,
            ["language"] = profile.Language,
            ["recording_type"] = profile.RecordingType,
            ["speaker_attribution"] = profile.SpeakerAttribution,
            ["audio_enhance"] = profile.AudioEnhance,
        };
        if (profile.Dictionary is not null)
        {
            entry["dictionary"] = profile.Dictionary;
        }

        if (profile.Speakers is { Count: > 0 } speakers)
        {
            entry["speakers"] = speakers.ToList();
        }

        // the optional spelling correction: its off state is omitted
        if (profile.SpellingCorrection)
        {
            entry["spelling_correction"] = true;
        }

        if (profile.SummaryPrompt.Length > 0)
        {
            entry["summary_prompt"] = profile.SummaryPrompt;
        }

        if (profile.SpeakerCount is { } speakerCount)
        {
            entry["speaker_count"] = speakerCount;
        }

        // the optional Transcribe 2 engine: whisper (the default) is omitted
        if (profile.Transcriber != Transcribe2.WhisperEngine)
        {
            entry["transcriber"] = profile.Transcriber;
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

    private static double GetDouble(JsonElement root, string name, double fallback) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : fallback;

    /// <summary>An integer property, or <see langword="null"/> when it is missing or not a whole number.</summary>
    private static int? GetIntOrNull(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var i)
            ? i
            : null;

    private static int GetInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var i)
            ? i
            : fallback;

    /// <summary>A date-time property written in the round-trip format, or <see langword="null"/> when it is missing or unreadable.</summary>
    private static DateTimeOffset? GetDateTimeOffsetOrNull(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;

    /// <summary>Writes the settings (atomic write); a <paramref name="baseDir"/> of <see langword="null"/> uses the app base.</summary>
    public static void Save(AppSettings settings, string? baseDir = null)
    {
        var basePath = Path.GetFullPath(baseDir ?? AppPaths.BaseDir);
        Directory.CreateDirectory(basePath);
        var document = new Dictionary<string, object?>
        {
            ["schema"] = SchemaVersion,
            ["updated_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["recordings_dir"] = Path.GetFullPath(settings.RecordingsDir),
            ["backend"] = settings.Backend,
            ["mount"] = settings.Mount,
            ["whisper_model"] = settings.WhisperModel,
            ["llama_model"] = settings.LlamaModel,
            ["whisper_recording_type"] = settings.WhisperRecordingType,
            ["whisper_dictionary"] = settings.WhisperDictionary,
            ["speaker_attribution"] = settings.SpeakerAttribution,
            ["hf_token"] = settings.HfToken,
            ["audio_enhance"] = settings.AudioEnhance,
            ["source"] = settings.Source,
            ["input_dir"] = settings.InputDir,
            ["models_dir"] = settings.ModelsDir is null ? null : Path.GetFullPath(settings.ModelsDir),
            ["summary_language"] = settings.SummaryLanguage,
            ["max_temperature"] = settings.MaxTemperature,
            ["hf_refresh_token"] = settings.HfRefreshToken,
            ["hf_expires_at"] = settings.HfExpiresAt?.ToString("O", CultureInfo.InvariantCulture),
            ["hf_user"] = settings.HfUser,
            ["transcribe_model"] = settings.TranscribeModel,
            ["hub_models"] = settings.HubModels.Select(HubModelsFile.Write).ToList(),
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

                    if (f.Value.Date is { } date)
                    {
                        file["date"] = date.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                    }

                    return file;
                }),
        };

        AtomicWrite.Write(
            StateFile(basePath),
            JsonSerializer.Serialize(document, Provisioner.IndentedJsonOptions) + "\n");
    }

    /// <summary>Convenience: the saved recordings directory, or <see langword="null"/> when not set.</summary>
    public static string? LoadRecordingsDir(string? baseDir = null) => Load(baseDir)?.RecordingsDir;

    /// <summary>Convenience: remembers the recordings directory, keeping the other settings.</summary>
    public static void SaveRecordingsDir(string recordingsDir, string? baseDir = null)
    {
        var current = Load(baseDir) ?? new AppSettings(
            AppPaths.DefaultRecordingsDir, LegacyBackends[0], null, null, null);
        Save(current with { RecordingsDir = recordingsDir }, baseDir);
    }

    /// <summary>
    /// Convenience: remembers the workbench's input source (<c>"local"</c>,
    /// the only source left), keeping the other settings; <see langword="null"/>
    /// forgets it (the source page is shown on the start).
    /// </summary>
    public static void SaveSource(string? source, string? baseDir = null)
    {
        var current = Load(baseDir) ?? new AppSettings(
            AppPaths.DefaultRecordingsDir, LegacyBackends[0], null, null, null);
        Save(current with { Source = source }, baseDir);
    }

    /// <summary>Convenience: the saved input directory, or <see langword="null"/> when not set.</summary>
    public static string? LoadInputDir(string? baseDir = null) => Load(baseDir)?.InputDir;

    /// <summary>Convenience: remembers the input directory, keeping the other settings.</summary>
    public static void SaveInputDir(string? inputDir, string? baseDir = null)
    {
        var current = Load(baseDir) ?? new AppSettings(
            AppPaths.DefaultRecordingsDir, LegacyBackends[0], null, null, null);
        Save(current with { InputDir = inputDir }, baseDir);
    }

    /// <summary>Convenience: remembers the temperature limit (<see langword="null"/> = none), keeping the other settings.</summary>
    public static void SaveMaxTemperature(int? maxTemperature, string? baseDir = null)
    {
        var current = Load(baseDir) ?? new AppSettings(
            AppPaths.DefaultRecordingsDir, LegacyBackends[0], null, null, null);
        Save(current with { MaxTemperature = maxTemperature }, baseDir);
    }
}
