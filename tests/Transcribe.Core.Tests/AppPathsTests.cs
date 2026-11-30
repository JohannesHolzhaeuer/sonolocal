using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class AppPathsTests
{
    [Fact]
    public void BaseDir_IsTranscribeUnderAppData()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Assert.Equal(Path.Combine(appData, "transcribe"), AppPaths.BaseDir);
    }

    [Fact]
    public void BuildArea_IsTranscribeUnderTemp()
    {
        Assert.Equal(Provisioner.DefaultBuildArea(), AppPaths.BuildArea);
        Assert.EndsWith(Path.Combine("transcribe"), Provisioner.DefaultBuildArea());
    }

    [Fact]
    public void DefaultRecordingsDir_IsTranscribeUnderDocuments()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        Assert.Equal(Path.Combine(documents, "transcribe"), AppPaths.DefaultRecordingsDir);
    }
}

public class PlaudStateTests
{
    [Fact]
    public void Save_Load_RoundTrips()
    {
        using var dir = new TempDir();
        PlaudState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        Assert.Equal(@"D:\recordings", PlaudState.LoadRecordingsDir(dir.Path));
        Assert.True(File.Exists(Path.Combine(dir.Path, PlaudState.FileName)));
    }

    [Fact]
    public void Save_Load_FullSettingsRoundTrip()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(
            @"D:\recordings", "usb", @"E:\PLAUD_NOTE", "ggml-small.bin", "Qwen3-8B-Q4_K_M.gguf", "doctor",
            "osteochondroma, pain therapy", true, "hf_abc123", "de", true, Source: "cloud",
            ModelsDir: @"E:\models")
        {
            Files = new Dictionary<string, FileSettings>(StringComparer.Ordinal)
            {
                ["rec1"] = new FileSettings(Profile: "German doctors"),
            },
            Profiles =
            [
                new Profile(
                    "German doctors", "ggml-small.bin", "Qwen3-8B-Q4_K_M.gguf", "de", "doctor",
                    "osteochondroma", true, ["Mutter", "Dr. Weber"], true,
                    CorrectModel: "Llama-3.2-1B-Instruct-Q4_K_M.gguf", SpellingCorrection: true),
            ],
        }, dir.Path);
        var settings = PlaudState.Load(dir.Path)!;
        Assert.Equal(@"D:\recordings", settings.RecordingsDir);
        Assert.Equal("usb", settings.Backend);
        Assert.Equal(@"E:\PLAUD_NOTE", settings.Mount);
        Assert.Equal("ggml-small.bin", settings.WhisperModel);
        Assert.Equal("Qwen3-8B-Q4_K_M.gguf", settings.LlamaModel);
        Assert.Equal("doctor", settings.WhisperRecordingType);
        Assert.Equal("osteochondroma, pain therapy", settings.WhisperDictionary);
        Assert.True(settings.SpeakerAttribution);
        Assert.Equal("hf_abc123", settings.HfToken);
        Assert.Equal("de", settings.Language);
        Assert.True(settings.AudioEnhance);
        Assert.Equal(@"E:\models", settings.ModelsDir);
        Assert.Single(settings.Files);
        Assert.Equal("German doctors", settings.Files["rec1"].Profile);
        var profile = Assert.Single(settings.Profiles);
        Assert.Equal("German doctors", profile.Name);
        Assert.Equal("ggml-small.bin", profile.WhisperModel);
        Assert.Equal("Qwen3-8B-Q4_K_M.gguf", profile.LlamaModel);
        Assert.Equal("de", profile.Language);
        Assert.Equal("doctor", profile.RecordingType);
        Assert.Equal("osteochondroma", profile.Dictionary);
        Assert.True(profile.SpeakerAttribution);
        Assert.Equal(["Mutter", "Dr. Weber"], profile.Speakers);
        Assert.True(profile.AudioEnhance);
        Assert.True(profile.SpellingCorrection);
        Assert.Equal("Llama-3.2-1B-Instruct-Q4_K_M.gguf", profile.CorrectModel);
        Assert.Equal("cloud", settings.Source);
        Assert.Equal(11, PlaudState.SchemaVersion);
    }

    [Fact]
    public void Load_Schema10UsesTheDefaultModelDirectory()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 10, "recordings_dir": "D:\\recordings"}""");

        var settings = PlaudState.Load(dir.Path)!;

        Assert.Null(settings.ModelsDir);
    }

    [Fact]
    public void Load_Schema4FillsTheLanguageDefault()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 4, "recordings_dir": "D:\\recordings", "speaker_attribution": true}""");
        var settings = PlaudState.Load(dir.Path)!;
        Assert.True(settings.SpeakerAttribution);
        Assert.Equal("auto", settings.Language);
    }

    [Theory]
    [InlineData("\"xx\"")]  // a string not in the catalog: must not break the run
    [InlineData("42")]      // not a string
    public void Load_UnknownLanguageFallsBackToAuto(string languageJson)
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            $"{{\"schema\": 5, \"recordings_dir\": \"D:\\recordings\", \"language\": {languageJson}}}");
        Assert.Equal("auto", PlaudState.Load(dir.Path)!.Language);
    }

    [Fact]
    public void Save_Load_FilesRoundTrip()
    {
        using var dir = new TempDir();
        var names = new Dictionary<string, string> { ["SPEAKER_00"] = "Dr. Weber" };
        var settings = new PlaudSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles = [new Profile("German doctors")], // the reference must resolve to a known profile
            Files = new Dictionary<string, FileSettings>
            {
                ["rec1"] = new FileSettings(Speakers: names, Profile: "German doctors"),
                ["rec2"] = new FileSettings(),
            },
        };
        PlaudState.Save(settings, dir.Path);
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Equal(2, loaded.Files.Count);
        // record equality does not compare the speaker dictionaries by value,
        // so check the fields individually
        var rec1 = loaded.Files["rec1"];
        Assert.Equal("German doctors", rec1.Profile);
        Assert.Equal("Dr. Weber", rec1.Speakers!["SPEAKER_00"]);
        Assert.Single(rec1.Speakers!);
        Assert.Null(loaded.Files["rec2"].Profile);
        Assert.Null(loaded.Files["rec2"].Speakers);
    }

    [Fact]
    public void SaveFileSettings_UpdatesOnlyThatRecording()
    {
        using var dir = new TempDir();
        // the referenced profiles must exist for the per-file reference to survive
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles = [new Profile("A"), new Profile("B"), new Profile("C")],
        }, dir.Path);
        PlaudState.SaveFileSettings("rec1", new FileSettings(Profile: "A"), dir.Path);
        PlaudState.SaveFileSettings("rec2", new FileSettings(Profile: "B"), dir.Path);
        PlaudState.SaveFileSettings("rec1", new FileSettings(Profile: "C"), dir.Path);
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Equal(@"D:\recordings", loaded.RecordingsDir); // the other settings survive
        Assert.Equal(2, loaded.Files.Count);
        Assert.Equal("C", loaded.Files["rec1"].Profile);
        Assert.Equal("B", loaded.Files["rec2"].Profile);
    }

    [Fact]
    public void SaveFileSettings_KeepsTheSpeakerNames()
    {
        using var dir = new TempDir();
        PlaudState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        var names = new Dictionary<string, string>
        {
            ["SPEAKER_00"] = "Dr. Weber",
            ["SPEAKER_01"] = "Anna",
        };
        PlaudState.SaveFileSettings("rec1", new FileSettings() with { Speakers = names }, dir.Path);
        var loaded = PlaudState.LoadFileSettings("rec1", dir.Path)!;
        Assert.Equal(2, loaded.Speakers!.Count);
        Assert.Equal("Dr. Weber", loaded.Speakers["SPEAKER_00"]);
        Assert.Equal("Anna", loaded.Speakers["SPEAKER_01"]);
    }

    [Fact]
    public void Save_OmitsEmptySpeakerNamesFromTheFile()
    {
        using var dir = new TempDir();
        PlaudState.SaveFileSettings("rec1", new FileSettings() with { Speakers = new Dictionary<string, string>() }, dir.Path);
        var json = File.ReadAllText(Path.Combine(dir.Path, PlaudState.FileName));
        Assert.DoesNotContain("speakers", json);
        Assert.Null(PlaudState.LoadFileSettings("rec1", dir.Path)!.Speakers);
    }

    [Fact]
    public void LoadFileSettings_ReturnsNullForUnknownId()
    {
        using var dir = new TempDir();
        PlaudState.SaveFileSettings("rec1", new FileSettings(), dir.Path);
        Assert.Null(PlaudState.LoadFileSettings("other", dir.Path));
        Assert.NotNull(PlaudState.LoadFileSettings("rec1", dir.Path));
    }

    [Fact]
    public void LoadFileSettings_MissingStateFileReturnsNull()
    {
        using var dir = new TempDir();
        Assert.Null(PlaudState.LoadFileSettings("rec1", dir.Path));
    }

    [Fact]
    public void Load_IgnoresTheLegacyPerFileLanguageAndVad()
    {
        // files written before the per-file language / VAD moved into the
        // profile still carry those keys; they load as empty settings (no
        // profile, no speaker names) and the keys do not break the run
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """
            {"schema": 9, "recordings_dir": "D:\\recordings",
             "profiles": [{"name": "German doctors"}], "files": {
                "known": {"language": "de", "vad_enabled": false, "vad_threshold": "nope", "vad_min_speech_ms": 42.5},
                "profiled": {"language": "de", "profile": "German doctors"},
                "notanobject": "de",
                "empty": {}
            }}
            """);
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Null(loaded.Files["known"].Profile);
        Assert.Null(loaded.Files["known"].Speakers);
        Assert.Equal("German doctors", loaded.Files["profiled"].Profile);
        Assert.Null(loaded.Files["empty"].Profile);
        Assert.False(loaded.Files.ContainsKey("notanobject"));
    }

    [Fact]
    public void Load_Schema5HasNoFiles()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 5, "recordings_dir": "D:\\recordings", "language": "de"}""");
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Equal("de", loaded.Language);
        Assert.Empty(loaded.Files);
    }

    [Fact]
    public void Load_Schema6FileLoadsWithoutSpeakerNames()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 6, "recordings_dir": "D:\\recordings", "files": {"rec1": {"language": "de"}}}""");
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Null(loaded.Files["rec1"].Profile); // the legacy language is ignored
        Assert.Null(loaded.Files["rec1"].Speakers);
    }

    [Fact]
    public void Load_FileSettingsParseSpeakerNames()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """
            {"schema": 7, "recordings_dir": "D:\\recordings", "files": {
                "named": {"speakers": {"SPEAKER_00": "  Anna ", "SPEAKER_01": "Dr. Weber"}},
                "messy": {"speakers": {"a": 42, "b": "  ", "c": "Ok"}},
                "noobject": {"speakers": "Anna"},
                "none": {}
            }}
            """);
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Equal("Anna", loaded.Files["named"].Speakers!["SPEAKER_00"]); // trimmed
        Assert.Equal("Dr. Weber", loaded.Files["named"].Speakers!["SPEAKER_01"]);
        Assert.Equal(1, loaded.Files["messy"].Speakers!.Count); // non-strings and blanks are skipped
        Assert.Equal("Ok", loaded.Files["messy"].Speakers!["c"]);
        Assert.Null(loaded.Files["noobject"].Speakers);
        Assert.Null(loaded.Files["none"].Speakers);
    }

    [Fact]
    public void Load_Schema7HasNoProfiles()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 7, "recordings_dir": "D:\\recordings", "files": {"rec1": {"language": "de"}}}""");
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Empty(loaded.Profiles);
        Assert.Null(loaded.Files["rec1"].Profile);
    }

    [Fact]
    public void Load_Schema8HasNoAudioEnhance()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 8, "recordings_dir": "D:\\recordings", "profiles": [{"name": "p"}]}""");
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.False(loaded.AudioEnhance);
        Assert.Null(Assert.Single(loaded.Profiles).AudioEnhance);
    }

    [Fact]
    public void Save_Load_AudioEnhanceRoundTrips()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null, AudioEnhance: true), dir.Path);
        Assert.True(PlaudState.Load(dir.Path)!.AudioEnhance);
        // the default (false) is written too (the run-wide setting is explicit)
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null), dir.Path);
        Assert.False(PlaudState.Load(dir.Path)!.AudioEnhance);
    }

    [Fact]
    public void Load_Schema9HasNoRememberedSource()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 9, "recordings_dir": "D:\\recordings", "audio_enhance": true}""");
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.True(loaded.AudioEnhance);
        Assert.Null(loaded.Source);
    }

    [Theory]
    [InlineData("\"bogus\"")]  // a source the workbench does not have
    [InlineData("42")]        // not a string
    public void Load_UnknownSourceFallsBackToNull(string sourceJson)
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            $"{{\"schema\": 10, \"recordings_dir\": \"D:\\recordings\", \"source\": {sourceJson}}}");
        Assert.Null(PlaudState.Load(dir.Path)!.Source);
    }

    [Fact]
    public void Save_Load_SourceRoundTrips()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null, Source: "cloud"), dir.Path);
        Assert.Equal("cloud", PlaudState.Load(dir.Path)!.Source);
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null), dir.Path);
        Assert.Null(PlaudState.Load(dir.Path)!.Source); // not remembered -> the source page is shown
    }

    [Fact]
    public void SaveSource_RemembersAndClearsKeepingTheOtherSettings()
    {
        using var dir = new TempDir();
        // no plaud.json yet: the convenience starts from the defaults
        PlaudState.SaveSource("local", dir.Path);
        var remembered = PlaudState.Load(dir.Path)!;
        Assert.Equal("local", remembered.Source);
        Assert.Equal(AppPaths.DefaultRecordingsDir, remembered.RecordingsDir);
        PlaudState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        var withDir = PlaudState.Load(dir.Path)!;
        Assert.Equal("local", withDir.Source); // the other settings are kept
        Assert.Equal(@"D:\recordings", withDir.RecordingsDir);
        PlaudState.SaveSource(null, dir.Path);
        var forgotten = PlaudState.Load(dir.Path)!;
        Assert.Null(forgotten.Source);
        Assert.Equal(@"D:\recordings", forgotten.RecordingsDir);
    }

    [Fact]
    public void Save_Load_InputDirAndHandlingRoundTrip()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null,
            InputDir: @"D:\inbox", InputHandling: InputFileHandling.Move), dir.Path);
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Equal(@"D:\inbox", loaded.InputDir);
        Assert.Equal(InputFileHandling.Move, loaded.InputHandling);

        // the defaults (no directory, Keep) are written too
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null), dir.Path);
        loaded = PlaudState.Load(dir.Path)!;
        Assert.Null(loaded.InputDir);
        Assert.Equal(InputFileHandling.Keep, loaded.InputHandling);
    }

    [Theory]
    [InlineData("delete", InputFileHandling.Delete)]
    [InlineData("move", InputFileHandling.Move)]
    [InlineData("keep", InputFileHandling.Keep)]
    public void Load_InputHandlingParses(string json, InputFileHandling expected)
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            $"{{\"schema\": 10, \"recordings_dir\": \"D:\\recordings\", \"input_handling\": \"{json}\"}}");
        Assert.Equal(expected, PlaudState.Load(dir.Path)!.InputHandling);
    }

    [Theory]
    [InlineData("\"bogus\"")]  // a handling the app does not know
    [InlineData("42")]        // not a string
    public void Load_UnknownInputHandlingFallsBackToKeep(string json)
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            $"{{\"schema\": 10, \"recordings_dir\": \"D:\\recordings\", \"input_handling\": {json}}}");
        Assert.Equal(InputFileHandling.Keep, PlaudState.Load(dir.Path)!.InputHandling);
    }

    [Fact]
    public void SaveInputDir_RemembersAndClearsKeepingTheOtherSettings()
    {
        using var dir = new TempDir();
        Assert.Null(PlaudState.LoadInputDir(dir.Path)); // no plaud.json yet
        // no plaud.json yet: the convenience starts from the defaults
        PlaudState.SaveInputDir(@"D:\inbox", dir.Path);
        var remembered = PlaudState.Load(dir.Path)!;
        Assert.Equal(@"D:\inbox", remembered.InputDir);
        Assert.Equal(@"D:\inbox", PlaudState.LoadInputDir(dir.Path));
        Assert.Equal(AppPaths.DefaultRecordingsDir, remembered.RecordingsDir);
        PlaudState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        var withDir = PlaudState.Load(dir.Path)!;
        Assert.Equal(@"D:\inbox", withDir.InputDir); // the other settings are kept
        Assert.Equal(@"D:\recordings", withDir.RecordingsDir);
        PlaudState.SaveInputDir(null, dir.Path);
        var forgotten = PlaudState.Load(dir.Path)!;
        Assert.Null(forgotten.InputDir);
        Assert.Null(PlaudState.LoadInputDir(dir.Path));
        Assert.Equal(@"D:\recordings", forgotten.RecordingsDir);
    }

    [Fact]
    public void SaveInputHandling_RemembersKeepingTheOtherSettings()
    {
        using var dir = new TempDir();
        PlaudState.SaveInputHandling(InputFileHandling.Delete, dir.Path);
        var remembered = PlaudState.Load(dir.Path)!;
        Assert.Equal(InputFileHandling.Delete, remembered.InputHandling);
        Assert.Equal(AppPaths.DefaultRecordingsDir, remembered.RecordingsDir);
        PlaudState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        var withDir = PlaudState.Load(dir.Path)!;
        Assert.Equal(InputFileHandling.Delete, withDir.InputHandling); // the other settings are kept
        Assert.Equal(@"D:\recordings", withDir.RecordingsDir);
    }

    [Fact]
    public void Load_ProfilesValidateNamesAndValues()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """
            {"schema": 8, "recordings_dir": "D:\\recordings",
             "profiles": [
                {"whisper_model": "ggml-base.bin"},
                {"name": "  ", "whisper_model": "ggml-base.bin"},
                {"name": "Doctor", "whisper_model": "ggml-small.bin", "audio_enhance": false},
                {"name": "Doctor"},
                {"name": "Meeting", "language": "xx", "recording_type": "nonsense", "speakers": ["a", 42, "  ", "b"], "dictionary": "word", "speaker_attribution": true, "audio_enhance": "yes", "correct_model": 42, "spelling_correction": "yes"},
                "notanobject"
             ],
             "files": {
                "withprofile": {"profile": "Doctor"},
                "dangling": {"profile": "Deleted"},
                "noname": {}
             }}
            """);
        var loaded = PlaudState.Load(dir.Path)!;
        // blank names, duplicates (kept the first) and non-objects are skipped
        var (doctor, meeting) = (loaded.Profiles[0], loaded.Profiles[1]);
        Assert.Equal(2, loaded.Profiles.Count);
        Assert.Equal("Doctor", doctor.Name);
        Assert.Equal("ggml-small.bin", doctor.WhisperModel);
        Assert.Equal("Meeting", meeting.Name);
        Assert.Equal("auto", meeting.Language); // unknown code -> auto
        Assert.Equal("general", meeting.RecordingType); // unknown type -> general
        // the pool of speaker names: the non-string and the blank are dropped
        Assert.Equal(["a", "b"], meeting.Speakers);
        Assert.Equal("word", meeting.Dictionary);
        Assert.True(meeting.SpeakerAttribution);
        Assert.False(doctor.AudioEnhance); // an explicit false is kept
        Assert.Null(meeting.AudioEnhance); // a non-boolean is ignored (follow the run)
        Assert.Null(meeting.CorrectModel); // a non-string is ignored (summarization model)
        Assert.False(meeting.SpellingCorrection); // a non-boolean is ignored (off)
        // the pre-correction state has no keys at all: off + summarization model
        Assert.False(doctor.SpellingCorrection);
        Assert.Null(doctor.CorrectModel);
        Assert.Equal("Doctor", loaded.Files["withprofile"].Profile);
        Assert.Null(loaded.Files["dangling"].Profile); // the profile no longer exists
        Assert.Null(loaded.Files["noname"].Profile);
    }

    [Fact]
    public void Save_ProfilesOmitTheNullsAndDefaults()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles =
            [
                new Profile("Minimal"),
            ],
        }, dir.Path);
        // the run-wide settings always write their (null) model keys, so the
        // omission check applies to the profile entry itself
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, PlaudState.FileName)));
        var entry = document.RootElement.GetProperty("profiles")[0];
        Assert.Equal("Minimal", entry.GetProperty("name").GetString());
        Assert.Equal("auto", entry.GetProperty("language").GetString());
        Assert.Equal("general", entry.GetProperty("recording_type").GetString());
        Assert.False(entry.GetProperty("speaker_attribution").GetBoolean());
        Assert.False(entry.TryGetProperty("whisper_model", out _));
        Assert.False(entry.TryGetProperty("llama_model", out _));
        Assert.False(entry.TryGetProperty("dictionary", out _));
        Assert.False(entry.TryGetProperty("speakers", out _));
        // the tri-state audio enhancement: null (follow the run) is omitted
        Assert.False(entry.TryGetProperty("audio_enhance", out _));
        // the off spelling correction (with its default model) is omitted
        Assert.False(entry.TryGetProperty("spelling_correction", out _));
        Assert.False(entry.TryGetProperty("correct_model", out _));
    }

    [Fact]
    public void Save_ProfilesWriteTheSpellingCorrectionWhenSet()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles =
            [
                new Profile("WithModel", SpellingCorrection: true,
                    CorrectModel: "Llama-3.2-1B-Instruct-Q4_K_M.gguf"),
                new Profile("DefaultModel", SpellingCorrection: true),
            ],
        }, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, PlaudState.FileName)));
        var entries = document.RootElement.GetProperty("profiles");
        Assert.True(entries[0].GetProperty("spelling_correction").GetBoolean());
        Assert.Equal("Llama-3.2-1B-Instruct-Q4_K_M.gguf",
            entries[0].GetProperty("correct_model").GetString());
        // on, but the summarization model: no correct_model key
        Assert.True(entries[1].GetProperty("spelling_correction").GetBoolean());
        Assert.False(entries[1].TryGetProperty("correct_model", out _));
    }

    [Fact]
    public void Save_ProfilesWriteTheAudioEnhanceWhenSet()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles =
            [
                new Profile("On", AudioEnhance: true),
                new Profile("Off", AudioEnhance: false),
            ],
        }, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, PlaudState.FileName)));
        var entries = document.RootElement.GetProperty("profiles");
        Assert.True(entries[0].GetProperty("audio_enhance").GetBoolean());
        Assert.False(entries[1].GetProperty("audio_enhance").GetBoolean());
    }

    [Theory]
    [InlineData("general", null, null)]
    [InlineData("doctor", null, "This is a recording of a doctor appointment. ")]
    [InlineData("general", "Osteochondrom", "Frequently used terms: Osteochondrom.")]
    [InlineData("doctor", "Osteochondrom", "This is a recording of a doctor appointment. Frequently used terms: Osteochondrom.")]
    public void Profile_PromptBuildsTheWhisperHint(string type, string? dictionary, string? expected)
    {
        Assert.Equal(expected, new Profile("p", RecordingType: type, Dictionary: dictionary).Prompt);
    }

    [Fact]
    public void Profile_SummaryShowsTheContent()
    {
        var profile = new Profile(
            "p", "ggml-small.bin", "Qwen3-8B-Q4_K_M.gguf", "de", "doctor", "word", true, ["Mutter"]);
        var summary = profile.Summary;
        Assert.Contains("whisper small", summary);
        Assert.Contains("llama Qwen3 8B", summary);
        Assert.Contains("German (Deutsch)", summary);
        Assert.Contains("Doctor appointment", summary);
        Assert.Contains("attribution", summary);
        Assert.Contains("1 speaker name", summary);
        Assert.DoesNotContain("audio", summary); // the default (follow the run) is not shown

        var enhanced = new Profile("p", AudioEnhance: true);
        Assert.Contains("audio enhanced", enhanced.Summary);
        var untouched = new Profile("p", AudioEnhance: false);
        Assert.Contains("original audio", untouched.Summary);

        Assert.Contains("spelling correction", new Profile("p", SpellingCorrection: true).Summary);
        var withModel = new Profile(
            "p", SpellingCorrection: true, CorrectModel: "Llama-3.2-1B-Instruct-Q4_K_M.gguf");
        Assert.Contains("spelling correction (Llama 3.2 1B)", withModel.Summary);

        // the default (VAD on with the Silero values) is not shown, only the off state
        Assert.DoesNotContain("no VAD", summary);
        Assert.Contains("no VAD", new Profile("p", VadEnabled: false).Summary);

        var minimal = new Profile("Minimal");
        Assert.DoesNotContain("whisper", minimal.Summary);
        Assert.DoesNotContain("llama", minimal.Summary);
        Assert.DoesNotContain("attribution", minimal.Summary);
        Assert.DoesNotContain("speaker name", minimal.Summary);
        Assert.DoesNotContain("no VAD", minimal.Summary);
        Assert.Contains("Auto (detect)", minimal.Summary);
        Assert.Contains("General (no hint)", minimal.Summary);

        // unknown language / recording type show up as the raw value
        var unknown = new Profile("p", Language: "xx", RecordingType: "nonsense", Speakers: ["a", "b"]);
        Assert.Contains("xx", unknown.Summary);
        Assert.Contains("nonsense", unknown.Summary);
        Assert.Contains("2 speaker names", unknown.Summary);
    }

    private static readonly ModelInfo RunWhisper = Models.Resolve("whisper", "ggml-base.bin");

    [Fact]
    public void Profile_ResolveWithoutAProfileKeepsTheRunValues()
    {
        var resolved = Profile.Resolve(new FileSettings(Profile: "Missing"), [new Profile("Other")],
            RunWhisper, "run prompt", "run lang", false, true);
        Assert.Null(resolved.Profile);
        Assert.Same(RunWhisper, resolved.WhisperModel);
        Assert.Null(resolved.LlamaModel);
        Assert.Equal("run prompt", resolved.InitialPrompt);
        Assert.False(resolved.AttributeSpeakers);
        Assert.True(resolved.AudioEnhance);
        // the run has no spelling correction of its own
        Assert.False(resolved.SpellingCorrection);
        Assert.Null(resolved.CorrectModel);
        // without a profile the run's language applies and VAD is on by default
        Assert.Equal("run lang", resolved.Language);
        Assert.NotNull(resolved.Vad);
        // no file at all is the same
        Assert.Null(Profile.Resolve(null, [], RunWhisper, "p", "run lang", true, false).Profile);
    }

    [Fact]
    public void Profile_ResolveAppliesTheProfile()
    {
        var profile = new Profile(
            "p", "ggml-small.bin", "Qwen3-8B-Q4_K_M.gguf", "de", "doctor", "word", true, ["Mutter"]);
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], RunWhisper, "run prompt", "run lang", false, true);
        Assert.Same(profile, resolved.Profile);
        Assert.Equal("ggml-small.bin", resolved.WhisperModel.File);
        Assert.Equal("Qwen3-8B-Q4_K_M.gguf", resolved.LlamaModel!.File);
        Assert.NotEqual("run prompt", resolved.InitialPrompt); // the profile's hint wins
        Assert.Contains("doctor appointment", resolved.InitialPrompt);
        Assert.Contains("word", resolved.InitialPrompt);
        Assert.True(resolved.AttributeSpeakers);
        Assert.True(resolved.AudioEnhance); // the profile does not set one: the run's value
        Assert.False(resolved.SpellingCorrection); // the profile does not set one
        Assert.Null(resolved.CorrectModel);
        // the profile's language always wins over the run's; VAD follows the profile
        Assert.Equal("de", resolved.Language);
        Assert.NotNull(resolved.Vad);
    }

    [Fact]
    public void Profile_ResolveKeepsTheRunModelsAndTheExplicitNoHint()
    {
        // a profile without models inherits the run's whisper model and leaves
        // the llama choice to the run (the language-based one); without a hint
        // it means NO hint (the empty string, not the run-wide prompt)
        var profile = new Profile("p");
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], RunWhisper, "run prompt", "run lang", false, false);
        Assert.Same(RunWhisper, resolved.WhisperModel);
        Assert.Null(resolved.LlamaModel);
        Assert.Equal("", resolved.InitialPrompt);
        Assert.False(resolved.AttributeSpeakers);
        Assert.False(resolved.AudioEnhance);
        Assert.Equal("auto", resolved.Language); // the profile's own (default) language
    }

    [Fact]
    public void Profile_ResolveWithAModelNotInTheCatalogFallsBackToLocal()
    {
        var profile = new Profile("p", WhisperModel: "custom-whisper.bin", LlamaModel: "custom-llama.gguf");
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], RunWhisper, null, "run lang", false, true);
        Assert.Equal("custom-whisper.bin", resolved.WhisperModel.File);
        Assert.Equal("local", resolved.WhisperModel.Repo);
        Assert.Equal("custom-llama.gguf", resolved.LlamaModel!.File);
        Assert.Equal("local", resolved.LlamaModel.Repo);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public void Profile_ResolveAudioEnhanceIsTheProfileTriState(
        bool? profileEnhance, bool runEnhance, bool expected)
    {
        var profile = new Profile("p", AudioEnhance: profileEnhance);
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], RunWhisper, null, "run lang", false, runEnhance);
        Assert.Equal(expected, resolved.AudioEnhance);
    }

    [Fact]
    public void Profile_ResolveAppliesTheSpellingCorrection()
    {
        var withModel = new Profile("p", SpellingCorrection: true,
            CorrectModel: "Llama-3.2-1B-Instruct-Q4_K_M.gguf");
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [withModel], RunWhisper, null, "run lang", false, false);
        Assert.True(resolved.SpellingCorrection);
        Assert.Equal("Llama-3.2-1B-Instruct-Q4_K_M.gguf", resolved.CorrectModel!.File);

        // on, but no model of its own: the UI falls back to the summarization model
        var defaultModel = new Profile("p", SpellingCorrection: true);
        resolved = Profile.Resolve(new FileSettings(Profile: "p"), [defaultModel], RunWhisper, null, "run lang", false, false);
        Assert.True(resolved.SpellingCorrection);
        Assert.Null(resolved.CorrectModel);

        // off: the model is irrelevant
        var off = new Profile("p", SpellingCorrection: false,
            CorrectModel: "Llama-3.2-1B-Instruct-Q4_K_M.gguf");
        resolved = Profile.Resolve(new FileSettings(Profile: "p"), [off], RunWhisper, null, "run lang", false, false);
        Assert.False(resolved.SpellingCorrection);
        Assert.Null(resolved.CorrectModel);
    }

    [Fact]
    public void Profile_ResolveSpellingCorrectionWithAModelNotInTheCatalogFallsBackToLocal()
    {
        var profile = new Profile("p", SpellingCorrection: true, CorrectModel: "custom-llama.gguf");
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], RunWhisper, null, "run lang", false, false);
        Assert.Equal("custom-llama.gguf", resolved.CorrectModel!.File);
        Assert.Equal("local", resolved.CorrectModel.Repo);
    }

    [Fact]
    public void Profile_VadPropertyIsNullWhenOffAndCarriesTheSettingsWhenOn()
    {
        Assert.Null(new Profile("p", VadEnabled: false).Vad);
        var vad = new Profile("p", VadThreshold: 0.75, VadMinSpeechMs: 300).Vad!;
        Assert.Equal(0.75, vad.Threshold);
        Assert.Equal(300, vad.MinSpeechDurationMs);
        // the untouched default VAD is the whisper.cpp Silero set
        var defaults = new Profile("p").Vad!;
        Assert.Equal(0.50, defaults.Threshold);
        Assert.Equal(200, defaults.MinSpeechDurationMs);
        Assert.Equal(500, defaults.MinSilenceDurationMs);
        Assert.Equal(200, defaults.SpeechPadMs);
        Assert.Equal(0.20, defaults.SamplesOverlap);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Profile_ResolveVadFollowsTheProfile(bool profileVad)
    {
        var profile = new Profile("p", VadEnabled: profileVad);
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], RunWhisper, null, "run lang", false, false);
        Assert.Equal(profileVad, resolved.Vad is not null);
        // without a profile VAD is on (the run has no VAD of its own)
        var noProfile = Profile.Resolve(new FileSettings(), [], RunWhisper, null, "run lang", false, false);
        Assert.NotNull(noProfile.Vad);
    }

    [Fact]
    public void Profile_ResolveVadCarriesTheProfileParameters()
    {
        var profile = new Profile("p", VadEnabled: true, VadThreshold: 0.8, VadOverlap: 0.3);
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], RunWhisper, null, "run lang", false, false);
        Assert.Equal(0.8, resolved.Vad!.Threshold);
        Assert.Equal(0.3, resolved.Vad.SamplesOverlap);
        Assert.Equal(200, resolved.Vad.MinSpeechDurationMs); // the rest stay at the defaults
    }

    [Fact]
    public void Save_ProfilesRoundTripTheVadSettings()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles =
            [
                // custom VAD: every parameter is written
                new Profile("Custom", VadEnabled: true, VadThreshold: 0.7, VadMinSpeechMs: 120,
                    VadMinSilenceMs: 400, VadSpeechPadMs: 90, VadOverlap: 0.25),
                // the defaults: only the on/off is written, the numbers are omitted
                new Profile("Defaults"),
                // VAD off: the on/off is written, the (default) numbers are omitted
                new Profile("Off", VadEnabled: false),
            ],
        }, dir.Path);
        var loaded = PlaudState.Load(dir.Path)!;
        var custom = loaded.Profiles.First(p => p.Name == "Custom");
        Assert.True(custom.VadEnabled);
        Assert.Equal(0.7, custom.VadThreshold);
        Assert.Equal(120, custom.VadMinSpeechMs);
        Assert.Equal(400, custom.VadMinSilenceMs);
        Assert.Equal(90, custom.VadSpeechPadMs);
        Assert.Equal(0.25, custom.VadOverlap);

        var defaults = loaded.Profiles.First(p => p.Name == "Defaults");
        Assert.True(defaults.VadEnabled);
        Assert.Equal(0.50, defaults.VadThreshold); // the missing numbers load as the defaults

        var off = loaded.Profiles.First(p => p.Name == "Off");
        Assert.False(off.VadEnabled);
        Assert.Null(off.Vad);
    }

    [Fact]
    public void Save_ProfilesOmitTheDefaultVadNumbers()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles = [new Profile("Minimal")],
        }, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, PlaudState.FileName)));
        var entry = document.RootElement.GetProperty("profiles")[0];
        // the on/off is always present (on by default) ...
        Assert.True(entry.GetProperty("vad_enabled").GetBoolean());
        // ... but the default-valued parameters are omitted
        Assert.False(entry.TryGetProperty("vad_threshold", out _));
        Assert.False(entry.TryGetProperty("vad_min_speech_ms", out _));
        Assert.False(entry.TryGetProperty("vad_min_silence_ms", out _));
        Assert.False(entry.TryGetProperty("vad_speech_pad_ms", out _));
        Assert.False(entry.TryGetProperty("vad_overlap", out _));
    }

    [Fact]
    public void Load_Schema3FillsSpeakerDefaults()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 3, "recordings_dir": "D:\\recordings", "backend": "usb"}""");
        var settings = PlaudState.Load(dir.Path)!;
        Assert.Equal(@"D:\recordings", settings.RecordingsDir);
        Assert.Equal("usb", settings.Backend);
        Assert.False(settings.SpeakerAttribution);
        Assert.Null(settings.HfToken);
    }

    [Fact]
    public void Load_Schema1FillsDefaults()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 1, "recordings_dir": "D:\\recordings"}""");
        var settings = PlaudState.Load(dir.Path)!;
        Assert.Equal(@"D:\recordings", settings.RecordingsDir);
        Assert.Equal("ble", settings.Backend);
        Assert.Null(settings.Mount);
        Assert.Null(settings.WhisperModel);
        Assert.Null(settings.LlamaModel);
        Assert.Null(settings.WhisperRecordingType);
        Assert.Null(settings.WhisperDictionary);
    }

    [Fact]
    public void Load_Schema2FillsPromptDefaults()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 2, "recordings_dir": "D:\\recordings", "whisper_model": "ggml-base.bin"}""");
        var settings = PlaudState.Load(dir.Path)!;
        Assert.Equal("ggml-base.bin", settings.WhisperModel);
        Assert.Null(settings.WhisperRecordingType);
        Assert.Null(settings.WhisperDictionary);
    }

    [Theory]
    [InlineData("""{"recordings_dir": "D:\\recordings"}""")] // no schema
    [InlineData("""{"schema": 99, "recordings_dir": "D:\\recordings"}""")] // unknown schema
    [InlineData("""["not", "an", "object"]""")] // not an object
    public void Load_InvalidSchemaStructureReturnsNull(string json)
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, PlaudState.FileName), json);
        Assert.Null(PlaudState.Load(dir.Path));
    }

    [Fact]
    public void Load_UnknownBackendFallsBackToBle()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 2, "recordings_dir": "D:\\recordings", "backend": "wifi"}""");
        Assert.Equal("ble", PlaudState.Load(dir.Path)!.Backend);
    }

    [Fact]
    public void Load_NonStringOptionalFieldsAreDropped()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 3, "recordings_dir": "D:\\recordings", "mount": 42, "llama_model": null, "whisper_recording_type": 7, "whisper_dictionary": ["a"], "speaker_attribution": 42, "hf_token": 7}""");
        var settings = PlaudState.Load(dir.Path)!;
        Assert.Equal(@"D:\recordings", settings.RecordingsDir);
        Assert.Null(settings.Mount);
        Assert.Null(settings.LlamaModel);
        Assert.Null(settings.WhisperRecordingType);
        Assert.Null(settings.WhisperDictionary);
        Assert.False(settings.SpeakerAttribution);
        Assert.Null(settings.HfToken);
    }

    [Fact]
    public void Load_RecordingsDirNotAStringReturnsNull()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """{"schema": 2, "recordings_dir": 42}""");
        Assert.Null(PlaudState.Load(dir.Path));
    }

    [Fact]
    public void SaveRecordingsDir_PreservesOtherSettings()
    {
        using var dir = new TempDir();
        PlaudState.Save(new PlaudSettings(@"D:\old", "usb", @"E:\PLAUD_NOTE", "ggml-small.bin", null), dir.Path);
        PlaudState.SaveRecordingsDir(@"D:\new", dir.Path);
        var settings = PlaudState.Load(dir.Path)!;
        Assert.Equal(Path.GetFullPath(@"D:\new"), settings.RecordingsDir);
        Assert.Equal("usb", settings.Backend);
        Assert.Equal(@"E:\PLAUD_NOTE", settings.Mount);
        Assert.Equal("ggml-small.bin", settings.WhisperModel);
        Assert.Null(settings.LlamaModel);
    }

    [Fact]
    public void Save_StoresAbsolutePathAndNoTempLeftover()
    {
        using var dir = new TempDir();
        var relative = Path.Combine(dir.Path, "recordings");
        Directory.CreateDirectory(relative);
        PlaudState.SaveRecordingsDir(relative, dir.Path);
        var state = PlaudState.LoadRecordingsDir(dir.Path)!;
        Assert.Equal(Path.GetFullPath(relative), state);
        Assert.Equal([Path.Combine(dir.Path, PlaudState.FileName)], Directory.GetFiles(dir.Path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{broken")]
    [InlineData("[1, 2]")]
    [InlineData("{\"schema\": 9, \"recordings_dir\": \"C:\\x\"}")]
    [InlineData("{\"recordings_dir\": \"C:\\x\"}")]
    [InlineData("{\"schema\": 1}")]
    [InlineData("{\"schema\": 1, \"recordings_dir\": 42}")]
    public void Load_MissingCorruptOrInvalidReturnsNull(string content)
    {
        using var dir = new TempDir();
        if (content is not "")
        {
            File.WriteAllText(Path.Combine(dir.Path, PlaudState.FileName), content);
        }

        Assert.Null(PlaudState.LoadRecordingsDir(dir.Path));
    }

    [Fact]
    public void StateFile_DefaultBaseDir_IsUnderAppData()
    {
        Assert.Equal(Path.Combine(AppPaths.BaseDir, PlaudState.FileName), PlaudState.StateFile());
    }

    // Exercises the default (AppData) base dir. The real state file is
    // saved/restored around the write, so the machine state is untouched.
    [Fact]
    public void Save_Load_DefaultBaseDir_RoundTrips()
    {
        var stateFile = PlaudState.StateFile();
        var original = File.Exists(stateFile) ? File.ReadAllText(stateFile) : null;
        try
        {
            using var dir = new TempDir();
            PlaudState.SaveRecordingsDir(dir.Path);
            Assert.Equal(Path.GetFullPath(dir.Path), PlaudState.LoadRecordingsDir());
        }
        finally
        {
            try
            {
                if (original is null)
                {
                    File.Delete(stateFile);
                }
                else
                {
                    File.WriteAllText(stateFile, original);
                }
            }
            catch (IOException)
            {
                // best-effort restore on CI
            }
        }
    }
}
