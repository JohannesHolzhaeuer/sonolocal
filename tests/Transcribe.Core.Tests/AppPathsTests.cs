using System.Globalization;
using System.Text.Json;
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

public class AppStateTests
{
    [Fact]
    public void Save_Load_RoundTrips()
    {
        using var dir = new TempDir();
        AppState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        Assert.Equal(@"D:\recordings", AppState.LoadRecordingsDir(dir.Path));
        Assert.Equal("transcribe.json", AppState.FileName);
        Assert.True(File.Exists(Path.Combine(dir.Path, AppState.FileName)));
    }

    [Fact]
    public void Save_Load_FullSettingsRoundTrip()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(
            @"D:\recordings", "usb", @"E:\NOTES_DEVICE", "ggml-small.bin", "Qwen3-8B-Q4_K_M.gguf", "doctor",
            "osteochondroma, pain therapy", true, "hf_abc123", true, Source: "local",
            ModelsDir: @"E:\models",
            SummaryLanguage: "en",
            HfRefreshToken: "hf_rt",
            HfExpiresAt: DateTimeOffset.Parse("2026-12-16T13:00:00Z", CultureInfo.InvariantCulture),
            HfUser: "jane")
        {
            Files = new Dictionary<string, FileSettings>(StringComparer.Ordinal)
            {
                ["rec1"] = new FileSettings(Profile: "German doctors"),
            },
            Profiles =
            [
                new Profile(
                    "German doctors", "de", "doctor", "osteochondroma", true,
                    ["Mutter", "Dr. Weber"], true, SpellingCorrection: true,
                    SummaryPrompt: "Summarize the medical findings and treatment plan."),
            ],
            HubModels =
            [
                new ModelInfo("llama", "M-Q4_K_M.gguf", "o/r", "M-Q4_K_M.gguf", 8f, 7f, 8f, 60f, "Hugging Face: o/r")
                {
                    Revision = "abc",
                    AdditionalFiles = ["M-Q4_K_M-00002-of-00002.gguf"],
                    Hashes = new Dictionary<string, string> { ["M-Q4_K_M.gguf"] = "aa" },
                },
            ],
        }, dir.Path);
        var settings = AppState.Load(dir.Path)!;
        Assert.Equal(@"D:\recordings", settings.RecordingsDir);
        Assert.Equal("usb", settings.Backend);
        Assert.Equal(@"E:\NOTES_DEVICE", settings.Mount);
        Assert.Equal("ggml-small.bin", settings.WhisperModel);
        Assert.Equal("Qwen3-8B-Q4_K_M.gguf", settings.LlamaModel);
        Assert.Equal("doctor", settings.WhisperRecordingType);
        Assert.Equal("osteochondroma, pain therapy", settings.WhisperDictionary);
        Assert.True(settings.SpeakerAttribution);
        Assert.Equal("hf_abc123", settings.HfToken);
        Assert.True(settings.AudioEnhance);
        Assert.Equal(@"E:\models", settings.ModelsDir);
        Assert.Equal("en", settings.SummaryLanguage);
        Assert.Single(settings.Files);
        Assert.Equal("German doctors", settings.Files["rec1"].Profile);
        var profile = Assert.Single(settings.Profiles);
        Assert.Equal("German doctors", profile.Name);
        Assert.Equal("de", profile.Language);
        Assert.Equal("doctor", profile.RecordingType);
        Assert.Equal("osteochondroma", profile.Dictionary);
        Assert.True(profile.SpeakerAttribution);
        Assert.Equal(["Mutter", "Dr. Weber"], profile.Speakers);
        Assert.True(profile.AudioEnhance);
        Assert.True(profile.SpellingCorrection);
        Assert.Equal("Summarize the medical findings and treatment plan.", profile.SummaryPrompt);
        Assert.Equal("local", settings.Source);
        Assert.Equal(20, AppState.SchemaVersion);
        Assert.Equal("hf_rt", settings.HfRefreshToken);
        Assert.Equal(DateTimeOffset.Parse("2026-12-16T13:00:00Z", CultureInfo.InvariantCulture), settings.HfExpiresAt);
        Assert.Equal("jane", settings.HfUser);

        var hub = Assert.Single(settings.HubModels);
        Assert.Equal("M-Q4_K_M.gguf", hub.Name);
        Assert.Equal("o/r", hub.Repo);
        Assert.Equal("abc", hub.Revision);
        Assert.Equal("M-Q4_K_M.gguf", hub.File);
        Assert.Equal(8, hub.ParamsB);
        Assert.Equal(7, hub.RamGb);
        Assert.Equal(8, hub.CpuFactor);
        Assert.Equal(60, hub.GpuFactor);
        Assert.Equal("Hugging Face: o/r", hub.Note);
        Assert.Equal(["M-Q4_K_M-00002-of-00002.gguf"], hub.AdditionalFiles);
        Assert.Equal("aa", hub.HashOf("M-Q4_K_M.gguf"));
    }

    [Fact]
    public void Load_Schema14UsesTheDefaultSummaryPrompt()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 14, "recordings_dir": "D:\\recordings", "profiles": [{"name": "Legacy"}]}""");

        var profile = Assert.Single(AppState.Load(dir.Path)!.Profiles);

        Assert.Empty(profile.SummaryPrompt); // the card schema is the default now
    }

    [Theory]
    [InlineData("""{"schema": 16, "recordings_dir": "D:\\recordings"}""")] // no summary language yet
    [InlineData("""{"schema": 17, "recordings_dir": "D:\\recordings"}""")] // not set
    [InlineData("""{"schema": 17, "recordings_dir": "D:\\recordings", "summary_language": "auto"}""")] // not a summary language
    [InlineData("""{"schema": 17, "recordings_dir": "D:\\recordings", "summary_language": "xx"}""")] // unknown code
    [InlineData("""{"schema": 17, "recordings_dir": "D:\\recordings", "summary_language": 42}""")] // not a string
    public void Load_WithoutAUsableSummaryLanguageUsesTheOperatingSystemLanguage(string json)
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, AppState.FileName), json);

        Assert.Null(AppState.Load(dir.Path)!.SummaryLanguage);
    }

    [Fact]
    public void Load_ReadsTheSummaryLanguage()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 17, "recordings_dir": "D:\\recordings", "summary_language": "fr"}""");

        Assert.Equal("fr", AppState.Load(dir.Path)!.SummaryLanguage);
    }

    [Fact]
    public void Load_Schema10UsesTheDefaultModelDirectory()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 10, "recordings_dir": "D:\\recordings"}""");

        var settings = AppState.Load(dir.Path)!;

        Assert.Null(settings.ModelsDir);
    }

    [Fact]
    public void Load_Schema11IgnoresLegacyProfileModelSelections()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """
            {"schema": 11, "recordings_dir": "D:\\recordings", "profiles": [
              {"name": "Legacy", "language": "de", "whisper_model": "ggml-small.bin",
               "llama_model": "Qwen3-8B-Q4_K_M.gguf", "correct_model": "custom.gguf",
               "spelling_correction": true}
            ]}
            """);

        var settings = AppState.Load(dir.Path)!;
        var profile = Assert.Single(settings.Profiles);
        Assert.Equal("de", profile.Language);
        Assert.True(profile.SpellingCorrection);

        AppState.Save(settings, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
        Assert.Equal(AppState.SchemaVersion, document.RootElement.GetProperty("schema").GetInt32());
        var entry = document.RootElement.GetProperty("profiles")[0];
        Assert.False(entry.TryGetProperty("whisper_model", out _));
        Assert.False(entry.TryGetProperty("llama_model", out _));
        Assert.False(entry.TryGetProperty("correct_model", out _));
    }

    [Fact]
    public void Load_Schema12MigratesAudioEnhanceToOn()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """
            {"schema": 12, "recordings_dir": "D:\\recordings", "profiles": [
              {"name": "Defaulted"},
              {"name": "Off", "audio_enhance": false},
              {"name": "Invalid", "audio_enhance": "follow"}
            ]}
            """);

        var settings = AppState.Load(dir.Path)!;
        Assert.True(settings.AudioEnhance);
        Assert.True(settings.Profiles.Single(p => p.Name == "Defaulted").AudioEnhance);
        Assert.False(settings.Profiles.Single(p => p.Name == "Off").AudioEnhance);
        Assert.True(settings.Profiles.Single(p => p.Name == "Invalid").AudioEnhance);
    }

    [Fact]
    public void Load_Schema18IgnoresTheRunWideLanguage()
    {
        // the run-wide recording language is a profile setting now: an
        // older file's entry is ignored (and dropped on save)
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 18, "recordings_dir": "D:\\recordings", "language": "de", "speaker_attribution": true}""");
        var settings = AppState.Load(dir.Path)!;
        Assert.True(settings.SpeakerAttribution);
        AppState.Save(settings, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
        Assert.False(document.RootElement.TryGetProperty("language", out _));
    }

    [Fact]
    public void Save_Load_FilesRoundTrip()
    {
        using var dir = new TempDir();
        var names = new Dictionary<string, string> { ["SPEAKER_00"] = "Dr. Weber" };
        var settings = new AppSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles = [new Profile("German doctors")], // the reference must resolve to a known profile
            Files = new Dictionary<string, FileSettings>
            {
                ["rec1"] = new FileSettings(Speakers: names, Profile: "German doctors"),
                ["rec2"] = new FileSettings(),
            },
        };
        AppState.Save(settings, dir.Path);
        var loaded = AppState.Load(dir.Path)!;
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
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles = [new Profile("A"), new Profile("B"), new Profile("C")],
        }, dir.Path);
        AppState.SaveFileSettings("rec1", new FileSettings(Profile: "A"), dir.Path);
        AppState.SaveFileSettings("rec2", new FileSettings(Profile: "B"), dir.Path);
        AppState.SaveFileSettings("rec1", new FileSettings(Profile: "C"), dir.Path);
        var loaded = AppState.Load(dir.Path)!;
        Assert.Equal(@"D:\recordings", loaded.RecordingsDir); // the other settings survive
        Assert.Equal(2, loaded.Files.Count);
        Assert.Equal("C", loaded.Files["rec1"].Profile);
        Assert.Equal("B", loaded.Files["rec2"].Profile);
    }

    [Fact]
    public void SaveFileSettings_KeepsTheSpeakerNames()
    {
        using var dir = new TempDir();
        AppState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        var names = new Dictionary<string, string>
        {
            ["SPEAKER_00"] = "Dr. Weber",
            ["SPEAKER_01"] = "Anna",
        };
        AppState.SaveFileSettings("rec1", new FileSettings() with { Speakers = names }, dir.Path);
        var loaded = AppState.LoadFileSettings("rec1", dir.Path)!;
        Assert.Equal(2, loaded.Speakers!.Count);
        Assert.Equal("Dr. Weber", loaded.Speakers["SPEAKER_00"]);
        Assert.Equal("Anna", loaded.Speakers["SPEAKER_01"]);
    }

    [Fact]
    public void Save_OmitsEmptySpeakerNamesFromTheFile()
    {
        using var dir = new TempDir();
        AppState.SaveFileSettings("rec1", new FileSettings() with { Speakers = new Dictionary<string, string>() }, dir.Path);
        var json = File.ReadAllText(Path.Combine(dir.Path, AppState.FileName));
        Assert.DoesNotContain("speakers", json);
        Assert.Null(AppState.LoadFileSettings("rec1", dir.Path)!.Speakers);
    }

    [Fact]
    public void LoadFileSettings_ReturnsNullForUnknownId()
    {
        using var dir = new TempDir();
        AppState.SaveFileSettings("rec1", new FileSettings(), dir.Path);
        Assert.Null(AppState.LoadFileSettings("other", dir.Path));
        Assert.NotNull(AppState.LoadFileSettings("rec1", dir.Path));
    }

    [Fact]
    public void LoadFileSettings_MissingStateFileReturnsNull()
    {
        using var dir = new TempDir();
        Assert.Null(AppState.LoadFileSettings("rec1", dir.Path));
    }

    [Fact]
    public void DeleteFileSettings_RemovesOnlyThatRecording()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles = [new Profile("A"), new Profile("B")],
        }, dir.Path);
        AppState.SaveFileSettings("rec1", new FileSettings(), dir.Path);
        AppState.SaveFileSettings("rec2", new FileSettings(), dir.Path);

        AppState.DeleteFileSettings("rec1", dir.Path);

        var loaded = AppState.Load(dir.Path)!;
        Assert.Equal(@"D:\recordings", loaded.RecordingsDir); // the other settings survive
        Assert.Single(loaded.Files);
        Assert.False(loaded.Files.ContainsKey("rec1"));
        Assert.True(loaded.Files.ContainsKey("rec2"));
    }

    [Fact]
    public void Profile_SpeakerCount_RoundTripsThroughTheStateFile()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles =
            [
                new Profile("A", SpeakerCount: 3),
                new Profile("B"), // no count: pyannote guesses
            ],
        }, dir.Path);

        var loaded = AppState.Load(dir.Path)!;
        Assert.Equal(2, loaded.Profiles.Count);
        Assert.Equal(3, loaded.Profiles[0].SpeakerCount);
        Assert.Null(loaded.Profiles[1].SpeakerCount);

        // the count is only written when it is set
        var json = File.ReadAllText(Path.Combine(dir.Path, AppState.FileName));
        Assert.Contains("\"speaker_count\": 3", json);
        Assert.DoesNotContain("\"speaker_count\": null", json);
    }

    [Fact]
    public void SaveProfiles_ARenameRePointsTheRecordingsReferences()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles = [new Profile("Mitja"), new Profile("Doctor")],
        }, dir.Path);
        AppState.SaveFileSettings("rec1", new FileSettings(Profile: "Mitja"), dir.Path);
        AppState.SaveFileSettings("rec2", new FileSettings(Profile: "Doctor"), dir.Path);
        AppState.SaveFileSettings("rec3", new FileSettings(), dir.Path);

        AppState.SaveProfiles(
            [new Profile("Mirja"), new Profile("Doctor")], dir.Path, renamedFrom: "Mitja", renamedTo: "Mirja");

        var loaded = AppState.Load(dir.Path)!;
        Assert.Equal(["Mirja", "Doctor"], loaded.Profiles.Select(p => p.Name));
        Assert.Equal("Mirja", loaded.Files["rec1"].Profile); // re-pointed
        Assert.Equal("Doctor", loaded.Files["rec2"].Profile); // untouched
        Assert.Null(loaded.Files["rec3"].Profile); // still no profile
        Assert.Equal(@"D:\recordings", loaded.RecordingsDir); // the other settings survive
    }

    [Theory]
    [InlineData(null, "x")]
    [InlineData("x", null)]
    [InlineData("same", "same")]
    public void SaveProfiles_WithoutARenameLeavesTheReferencesAlone(string? from, string? to)
    {
        using var dir = new TempDir();
        // the profile must exist before a recording can reference it
        AppState.SaveProfiles([new Profile("A")], dir.Path);
        AppState.SaveFileSettings("rec1", new FileSettings(Profile: "A"), dir.Path);

        AppState.SaveProfiles([new Profile("A")], dir.Path, renamedFrom: from, renamedTo: to);

        Assert.Equal("A", AppState.LoadFileSettings("rec1", dir.Path)!.Profile);
    }

    [Fact]
    public void SaveProfiles_CreatesTheStateFileWhenMissing()
    {
        using var dir = new TempDir();
        AppState.SaveProfiles([new Profile("A")], dir.Path);
        Assert.Equal("A", Assert.Single(AppState.Load(dir.Path)!.Profiles).Name);
    }

    [Fact]
    public void DeleteFileSettings_IsANoOpWithoutAStateFileOrEntry()
    {
        using var dir = new TempDir();
        AppState.DeleteFileSettings("rec1", dir.Path); // no state file yet
        Assert.Null(AppState.Load(dir.Path));

        AppState.SaveFileSettings("rec1", new FileSettings(), dir.Path);
        var before = File.ReadAllText(Path.Combine(dir.Path, AppState.FileName));
        AppState.DeleteFileSettings("other", dir.Path); // no entry for this id
        Assert.Equal(before, File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
        Assert.NotNull(AppState.LoadFileSettings("rec1", dir.Path));
    }

    [Fact]
    public void Load_IgnoresTheLegacyPerFileLanguageAndVad()
    {
        // files written before the per-file language / VAD moved into the
        // profile still carry those keys; they load as empty settings (no
        // profile, no speaker names) and the keys do not break the run
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """
            {"schema": 9, "recordings_dir": "D:\\recordings",
             "profiles": [{"name": "German doctors"}], "files": {
                "known": {"language": "de", "vad_enabled": false, "vad_threshold": "nope", "vad_min_speech_ms": 42.5},
                "profiled": {"language": "de", "profile": "German doctors"},
                "notanobject": "de",
                "empty": {}
            }}
            """);
        var loaded = AppState.Load(dir.Path)!;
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
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 5, "recordings_dir": "D:\\recordings", "language": "de"}""");
        var loaded = AppState.Load(dir.Path)!;
        Assert.Empty(loaded.Files);
    }

    [Fact]
    public void Load_Schema6FileLoadsWithoutSpeakerNames()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 6, "recordings_dir": "D:\\recordings", "files": {"rec1": {"language": "de"}}}""");
        var loaded = AppState.Load(dir.Path)!;
        Assert.Null(loaded.Files["rec1"].Profile); // the legacy language is ignored
        Assert.Null(loaded.Files["rec1"].Speakers);
    }

    [Fact]
    public void Load_FileSettingsParseSpeakerNames()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """
            {"schema": 7, "recordings_dir": "D:\\recordings", "files": {
                "named": {"speakers": {"SPEAKER_00": "  Anna ", "SPEAKER_01": "Dr. Weber"}},
                "messy": {"speakers": {"a": 42, "b": "  ", "c": "Ok"}},
                "noobject": {"speakers": "Anna"},
                "none": {}
            }}
            """);
        var loaded = AppState.Load(dir.Path)!;
        Assert.Equal("Anna", loaded.Files["named"].Speakers!["SPEAKER_00"]); // trimmed
        Assert.Equal("Dr. Weber", loaded.Files["named"].Speakers!["SPEAKER_01"]);
        Assert.Single(loaded.Files["messy"].Speakers!); // non-strings and blanks are skipped
        Assert.Equal("Ok", loaded.Files["messy"].Speakers!["c"]);
        Assert.Null(loaded.Files["noobject"].Speakers);
        Assert.Null(loaded.Files["none"].Speakers);
    }

    [Fact]
    public void SaveFileSettings_KeepsThePickedDate()
    {
        using var dir = new TempDir();
        var picked = new DateTime(2026, 12, 15, 10, 32, 0);
        AppState.SaveFileSettings("rec1", new FileSettings(Date: picked), dir.Path);

        Assert.Equal(picked, AppState.LoadFileSettings("rec1", dir.Path)!.Date);
        Assert.Null(AppState.LoadFileSettings("rec1", dir.Path)!.Profile);
        Assert.Contains("2026-12-15T10:32:00", File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
    }

    [Fact]
    public void SaveFileSettings_WithoutADateDropsIt()
    {
        using var dir = new TempDir();
        AppState.SaveFileSettings("rec1", new FileSettings(Date: new DateTime(2026, 12, 15)), dir.Path);
        AppState.SaveFileSettings("rec1", new FileSettings(Profile: "A"), dir.Path);

        Assert.Null(AppState.LoadFileSettings("rec1", dir.Path)!.Date);
        Assert.DoesNotContain("\"date\"", File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
    }

    [Fact]
    public void Load_FileSettingsParseTheDate()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """
            {"schema": 18, "recordings_dir": "D:\\recordings", "profiles": [{"name": "p"}], "files": {
                "dated": {"date": "2026-12-15T10:32:00", "profile": "p"},
                "dateonly": {"date": "2026-12-15"},
                "number": {"date": 20261215},
                "none": {}
            }}
            """);
        var loaded = AppState.Load(dir.Path)!;
        Assert.Equal(new DateTime(2026, 12, 15, 10, 32, 0), loaded.Files["dated"].Date);
        Assert.Equal("p", loaded.Files["dated"].Profile); // the other settings survive
        Assert.Null(loaded.Files["dateonly"].Date); // not the saved format
        Assert.Null(loaded.Files["number"].Date);
        Assert.Null(loaded.Files["none"].Date);
    }

    [Fact]
    public void Load_Schema7HasNoProfiles()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 7, "recordings_dir": "D:\\recordings", "files": {"rec1": {"language": "de"}}}""");
        var loaded = AppState.Load(dir.Path)!;
        Assert.Empty(loaded.Profiles);
        Assert.Null(loaded.Files["rec1"].Profile);
    }

    [Fact]
    public void Load_Schema8DefaultsAudioEnhanceToOn()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 8, "recordings_dir": "D:\\recordings", "profiles": [{"name": "p"}]}""");
        var loaded = AppState.Load(dir.Path)!;
        Assert.True(loaded.AudioEnhance);
        Assert.True(Assert.Single(loaded.Profiles).AudioEnhance);
    }

    [Fact]
    public void Save_Load_AudioEnhanceRoundTrips()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null, AudioEnhance: true), dir.Path);
        Assert.True(AppState.Load(dir.Path)!.AudioEnhance);
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null, AudioEnhance: false), dir.Path);
        Assert.False(AppState.Load(dir.Path)!.AudioEnhance);
        // the default (On) is written too (the run-wide setting is explicit)
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null), dir.Path);
        Assert.True(AppState.Load(dir.Path)!.AudioEnhance);
    }

    [Fact]
    public void Load_Schema9HasNoRememberedSource()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 9, "recordings_dir": "D:\\recordings", "audio_enhance": true}""");
        var loaded = AppState.Load(dir.Path)!;
        Assert.True(loaded.AudioEnhance);
        Assert.Null(loaded.Source);
    }

    [Theory]
    [InlineData("\"bogus\"")]   // a source the workbench does not have
    [InlineData("\"device\"")]  // an older source that no longer exists
    [InlineData("\"cloud\"")]   // an older source that no longer exists
    [InlineData("42")]          // not a string
    public void Load_NonLocalSourceFallsBackToNull(string sourceJson)
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            $"{{\"schema\": 10, \"recordings_dir\": \"D:\\recordings\", \"source\": {sourceJson}}}");
        Assert.Null(AppState.Load(dir.Path)!.Source);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    public void Load_ApiProviderEntriesOfOlderSchemasAreIgnored(int schema)
    {
        // schema 15 to 17 files could carry OpenAI-compatible API providers
        // (base URL, model, key); they are no longer supported: the entries
        // are ignored on load and dropped on save
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, AppState.FileName);
        File.WriteAllText(
            path,
            $$"""{"schema": {{schema}}, "recordings_dir": "D:\\recordings", "whisper_api": {"enabled": true, "api_key": "secret"}, "llama_api": "invalid"}""");

        var settings = AppState.Load(dir.Path)!;

        Assert.Equal(@"D:\recordings", settings.RecordingsDir);
        AppState.Save(settings, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var saved = document.RootElement;
        Assert.False(saved.TryGetProperty("whisper_api", out _));
        Assert.False(saved.TryGetProperty("llama_api", out _));
        Assert.Equal(AppState.SchemaVersion, saved.GetProperty("schema").GetInt32());
    }

    [Fact]
    public void Save_Load_SourceRoundTrips()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null, Source: "local"), dir.Path);
        Assert.Equal("local", AppState.Load(dir.Path)!.Source);
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null), dir.Path);
        Assert.Null(AppState.Load(dir.Path)!.Source); // not remembered -> the source page is shown
    }

    [Fact]
    public void SaveSource_RemembersAndClearsKeepingTheOtherSettings()
    {
        using var dir = new TempDir();
        // no transcribe.json yet: the convenience starts from the defaults
        AppState.SaveSource("local", dir.Path);
        var remembered = AppState.Load(dir.Path)!;
        Assert.Equal("local", remembered.Source);
        Assert.Equal(AppPaths.DefaultRecordingsDir, remembered.RecordingsDir);
        AppState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        var withDir = AppState.Load(dir.Path)!;
        Assert.Equal("local", withDir.Source); // the other settings are kept
        Assert.Equal(@"D:\recordings", withDir.RecordingsDir);
        AppState.SaveSource(null, dir.Path);
        var forgotten = AppState.Load(dir.Path)!;
        Assert.Null(forgotten.Source);
        Assert.Equal(@"D:\recordings", forgotten.RecordingsDir);
    }

    [Fact]
    public void Save_Load_InputDirRoundTrip()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null,
            InputDir: @"D:\inbox"), dir.Path);
        var loaded = AppState.Load(dir.Path)!;
        Assert.Equal(@"D:\inbox", loaded.InputDir);

        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null), dir.Path);
        loaded = AppState.Load(dir.Path)!;
        Assert.Null(loaded.InputDir);
    }

    [Fact]
    public void Load_Schema13IgnoresLegacyInputHandling()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 13, "recordings_dir": "D:\\recordings", "input_dir": "D:\\inbox", "input_handling": "delete"}""");

        var settings = AppState.Load(dir.Path)!;
        Assert.Equal(@"D:\inbox", settings.InputDir);

        AppState.Save(settings, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
        Assert.Equal(AppState.SchemaVersion, document.RootElement.GetProperty("schema").GetInt32());
        Assert.False(document.RootElement.TryGetProperty("input_handling", out _));
    }

    [Fact]
    public void SaveInputDir_RemembersAndClearsKeepingTheOtherSettings()
    {
        using var dir = new TempDir();
        Assert.Null(AppState.LoadInputDir(dir.Path)); // no transcribe.json yet
        // no transcribe.json yet: the convenience starts from the defaults
        AppState.SaveInputDir(@"D:\inbox", dir.Path);
        var remembered = AppState.Load(dir.Path)!;
        Assert.Equal(@"D:\inbox", remembered.InputDir);
        Assert.Equal(@"D:\inbox", AppState.LoadInputDir(dir.Path));
        Assert.Equal(AppPaths.DefaultRecordingsDir, remembered.RecordingsDir);
        AppState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        var withDir = AppState.Load(dir.Path)!;
        Assert.Equal(@"D:\inbox", withDir.InputDir); // the other settings are kept
        Assert.Equal(@"D:\recordings", withDir.RecordingsDir);
        AppState.SaveInputDir(null, dir.Path);
        var forgotten = AppState.Load(dir.Path)!;
        Assert.Null(forgotten.InputDir);
        Assert.Null(AppState.LoadInputDir(dir.Path));
        Assert.Equal(@"D:\recordings", forgotten.RecordingsDir);
    }

    [Fact]
    public void Load_ReadsTheTemperatureLimitAndIgnoresNonsense()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, AppState.FileName);
        File.WriteAllText(path, """{"schema": 18, "recordings_dir": "D:\\recordings", "max_temperature": 75}""");
        Assert.Equal(75, AppState.Load(dir.Path)!.MaxTemperature);

        // missing, not a whole number, or out of range: no limit
        foreach (var json in new[] { "\"max_temperature\": 0", "\"max_temperature\": 151", "\"max_temperature\": -5", "\"max_temperature\": 75.5", "\"max_temperature\": \"hot\"" })
        {
            File.WriteAllText(path, $$"""{"schema": 18, "recordings_dir": "D:\\recordings", {{json}}}""");
            Assert.Null(AppState.Load(dir.Path)!.MaxTemperature);
        }

        File.WriteAllText(path, """{"schema": 18, "recordings_dir": "D:\\recordings"}""");
        Assert.Null(AppState.Load(dir.Path)!.MaxTemperature);
    }

    [Fact]
    public void SaveMaxTemperature_RemembersAndClearsKeepingTheOtherSettings()
    {
        using var dir = new TempDir();
        AppState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        AppState.SaveMaxTemperature(80, dir.Path);

        var saved = AppState.Load(dir.Path)!;
        Assert.Equal(80, saved.MaxTemperature);
        Assert.Equal(@"D:\recordings", saved.RecordingsDir);

        AppState.SaveMaxTemperature(null, dir.Path);
        Assert.Null(AppState.Load(dir.Path)!.MaxTemperature);
        Assert.Equal(@"D:\recordings", AppState.Load(dir.Path)!.RecordingsDir);
    }

    [Fact]
    public void SaveMaxTemperature_WithoutASettingsFileStartsFromTheDefaults()
    {
        using var dir = new TempDir();
        Assert.Null(AppState.Load(dir.Path)); // no transcribe.json yet

        AppState.SaveMaxTemperature(70, dir.Path);

        var saved = AppState.Load(dir.Path)!;
        Assert.Equal(70, saved.MaxTemperature);
        Assert.Equal(AppPaths.DefaultRecordingsDir, saved.RecordingsDir);
    }

    [Fact]
    public void Save_RoundTripsTheTemperatureLimit()
    {
        using var dir = new TempDir();
        var settings = new AppSettings(@"D:\recordings", "cpu", null, null, null) with { MaxTemperature = 70 };
        AppState.Save(settings, dir.Path);
        Assert.Equal(70, AppState.Load(dir.Path)!.MaxTemperature);
    }

    [Fact]
    public void Load_ProfilesValidateNamesAndValues()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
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
        var loaded = AppState.Load(dir.Path)!;
        // blank names, duplicates (kept the first) and non-objects are skipped
        var (doctor, meeting) = (loaded.Profiles[0], loaded.Profiles[1]);
        Assert.Equal(2, loaded.Profiles.Count);
        Assert.Equal("Doctor", doctor.Name);
        Assert.Equal("Meeting", meeting.Name);
        Assert.Equal("auto", meeting.Language); // unknown code -> auto
        Assert.Equal("general", meeting.RecordingType); // unknown type -> general
        // the pool of speaker names: the non-string and the blank are dropped
        Assert.Equal(["a", "b"], meeting.Speakers);
        Assert.Equal("word", meeting.Dictionary);
        Assert.True(meeting.SpeakerAttribution);
        Assert.False(doctor.AudioEnhance); // an explicit false is kept
        Assert.True(meeting.AudioEnhance); // a non-boolean migrates to the On default
        Assert.False(meeting.SpellingCorrection); // a non-boolean is ignored (off)
        // the pre-correction state has no key at all: off
        Assert.False(doctor.SpellingCorrection);
        Assert.Equal("Doctor", loaded.Files["withprofile"].Profile);
        Assert.Null(loaded.Files["dangling"].Profile); // the profile no longer exists
        Assert.Null(loaded.Files["noname"].Profile);
    }

    [Fact]
    public void Save_ProfilesWriteTheDefaults()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles =
            [
                new Profile("Minimal"),
            ],
        }, dir.Path);
        // the run-wide settings always write their (null) model keys, so the
        // omission check applies to the profile entry itself
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
        var entry = document.RootElement.GetProperty("profiles")[0];
        Assert.Equal("Minimal", entry.GetProperty("name").GetString());
        Assert.Equal("auto", entry.GetProperty("language").GetString());
        Assert.Equal("general", entry.GetProperty("recording_type").GetString());
        Assert.False(entry.GetProperty("speaker_attribution").GetBoolean());
        Assert.False(entry.TryGetProperty("whisper_model", out _));
        Assert.False(entry.TryGetProperty("llama_model", out _));
        Assert.False(entry.TryGetProperty("dictionary", out _));
        Assert.False(entry.TryGetProperty("speakers", out _));
        // the explicit audio enhancement default is written
        Assert.True(entry.GetProperty("audio_enhance").GetBoolean());
        // the off spelling correction (with its default model) is omitted
        Assert.False(entry.TryGetProperty("spelling_correction", out _));
        Assert.False(entry.TryGetProperty("correct_model", out _));
        Assert.False(entry.TryGetProperty("summary_prompt", out _));
    }

    [Fact]
    public void Save_ProfilesWriteTheSpellingCorrectionWhenSet()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles =
            [
                new Profile("WithCorrection", SpellingCorrection: true),
                new Profile("DefaultCorrection", SpellingCorrection: true),
            ],
        }, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
        var entries = document.RootElement.GetProperty("profiles");
        Assert.True(entries[0].GetProperty("spelling_correction").GetBoolean());
        Assert.False(entries[0].TryGetProperty("correct_model", out _));
        Assert.True(entries[1].GetProperty("spelling_correction").GetBoolean());
        Assert.False(entries[1].TryGetProperty("correct_model", out _));
    }

    [Fact]
    public void Save_ProfilesWriteTheAudioEnhanceWhenSet()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles =
            [
                new Profile("On", AudioEnhance: true),
                new Profile("Off", AudioEnhance: false),
            ],
        }, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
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
            "p", "de", "doctor", "word", true, ["Mutter"]);
        var summary = profile.Summary;
        Assert.Contains("German (Deutsch)", summary);
        Assert.Contains("Doctor appointment", summary);
        Assert.Contains("attribution", summary);
        Assert.Contains("1 speaker name", summary);
        Assert.Contains("audio enhanced", summary); // On is the default

        var enhanced = new Profile("p", AudioEnhance: true);
        Assert.Contains("audio enhanced", enhanced.Summary);
        var untouched = new Profile("p", AudioEnhance: false);
        Assert.Contains("original audio", untouched.Summary);

        Assert.Contains("spelling correction", new Profile("p", SpellingCorrection: true).Summary);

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

    [Fact]
    public void RecommendationLanguage_FollowsTheProfilesLanguages()
    {
        // no profiles, or none with a concrete language: no preference
        Assert.Equal("auto", Profile.RecommendationLanguage([]));
        Assert.Equal("auto", Profile.RecommendationLanguage([new("p")]));
        Assert.Equal("auto", Profile.RecommendationLanguage([new("p", Language: "en"), new("q", Language: "auto")]));
        // the first profile with a concrete non-English language decides
        Assert.Equal("fr", Profile.RecommendationLanguage([new("p", Language: "fr"), new("q", Language: "de")]));
        Assert.Equal("de", Profile.RecommendationLanguage([new("p", Language: "en"), new("q", Language: "de")]));
    }

    [Fact]
    public void Profile_ResolveWithoutAProfileKeepsTheRunValues()
    {
        var resolved = Profile.Resolve(new FileSettings(Profile: "Missing"), [new Profile("Other")],
            "run prompt", false, true);
        Assert.Null(resolved.Profile);
        Assert.Equal("run prompt", resolved.InitialPrompt);
        Assert.False(resolved.AttributeSpeakers);
        Assert.True(resolved.AudioEnhance);
        // the run has no spelling correction of its own
        Assert.False(resolved.SpellingCorrection);
        // without a profile the language is detected and VAD is on by default
        Assert.Equal("auto", resolved.Language);
        Assert.NotNull(resolved.Vad);
        // no file at all is the same
        Assert.Null(Profile.Resolve(null, [], "p", true, false).Profile);
    }

    [Fact]
    public void Profile_ResolveAppliesTheProfile()
    {
        var profile = new Profile(
            "p", "de", "doctor", "word", true, ["Mutter"], SpellingCorrection: true);
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], "run prompt", false, true);
        Assert.Same(profile, resolved.Profile);
        Assert.NotEqual("run prompt", resolved.InitialPrompt); // the profile's hint wins
        Assert.Contains("doctor appointment", resolved.InitialPrompt);
        Assert.Contains("word", resolved.InitialPrompt);
        Assert.True(resolved.AttributeSpeakers);
        Assert.True(resolved.AudioEnhance); // the profile's default is On
        Assert.True(resolved.SpellingCorrection);
        // the profile's language always wins over the run's; VAD follows the profile
        Assert.Equal("de", resolved.Language);
        Assert.NotNull(resolved.Vad);
    }

    [Fact]
    public void Profile_ResolveKeepsTheExplicitNoHint()
    {
        // without a hint a profile means NO hint (the empty string, not the
        // run-wide prompt); models are supplied separately by the environment
        var profile = new Profile("p");
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], "run prompt", false, false);
        Assert.Equal("", resolved.InitialPrompt);
        Assert.False(resolved.AttributeSpeakers);
        Assert.True(resolved.AudioEnhance);
        Assert.Equal("auto", resolved.Language); // the profile's own (default) language
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public void Profile_ResolveAudioEnhanceIsTheProfileChoice(
        bool profileEnhance, bool runEnhance, bool expected)
    {
        var profile = new Profile("p", AudioEnhance: profileEnhance);
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], null, false, runEnhance);
        Assert.Equal(expected, resolved.AudioEnhance);
    }

    [Fact]
    public void Profile_ResolveAppliesTheSpellingCorrection()
    {
        var on = new Profile("p", SpellingCorrection: true);
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [on], null, false, false);
        Assert.True(resolved.SpellingCorrection);

        var off = new Profile("p", SpellingCorrection: false);
        resolved = Profile.Resolve(new FileSettings(Profile: "p"), [off], null, false, false);
        Assert.False(resolved.SpellingCorrection);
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
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], null, false, false);
        Assert.Equal(profileVad, resolved.Vad is not null);
        // without a profile VAD is on (the run has no VAD of its own)
        var noProfile = Profile.Resolve(new FileSettings(), [], null, false, false);
        Assert.NotNull(noProfile.Vad);
    }

    [Fact]
    public void Profile_ResolveVadCarriesTheProfileParameters()
    {
        var profile = new Profile("p", VadEnabled: true, VadThreshold: 0.8, VadOverlap: 0.3);
        var resolved = Profile.Resolve(new FileSettings(Profile: "p"), [profile], null, false, false);
        Assert.Equal(0.8, resolved.Vad!.Threshold);
        Assert.Equal(0.3, resolved.Vad.SamplesOverlap);
        Assert.Equal(200, resolved.Vad.MinSpeechDurationMs); // the rest stay at the defaults
    }

    [Fact]
    public void Save_ProfilesRoundTripTheVadSettings()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null)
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
        var loaded = AppState.Load(dir.Path)!;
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
        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null)
        {
            Profiles = [new Profile("Minimal")],
        }, dir.Path);
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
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
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 3, "recordings_dir": "D:\\recordings", "backend": "usb"}""");
        var settings = AppState.Load(dir.Path)!;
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
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 1, "recordings_dir": "D:\\recordings"}""");
        var settings = AppState.Load(dir.Path)!;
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
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 2, "recordings_dir": "D:\\recordings", "whisper_model": "ggml-base.bin"}""");
        var settings = AppState.Load(dir.Path)!;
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
        File.WriteAllText(Path.Combine(dir.Path, AppState.FileName), json);
        Assert.Null(AppState.Load(dir.Path));
    }

    [Fact]
    public void Load_UnknownBackendFallsBackToBle()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 2, "recordings_dir": "D:\\recordings", "backend": "wifi"}""");
        Assert.Equal("ble", AppState.Load(dir.Path)!.Backend);
    }

    [Fact]
    public void Load_NonStringOptionalFieldsAreDropped()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 3, "recordings_dir": "D:\\recordings", "mount": 42, "llama_model": null, "whisper_recording_type": 7, "whisper_dictionary": ["a"], "speaker_attribution": 42, "hf_token": 7}""");
        var settings = AppState.Load(dir.Path)!;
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
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 2, "recordings_dir": 42}""");
        Assert.Null(AppState.Load(dir.Path));
    }

    [Fact]
    public void SaveRecordingsDir_PreservesOtherSettings()
    {
        using var dir = new TempDir();
        AppState.Save(new AppSettings(@"D:\old", "usb", @"E:\NOTES_DEVICE", "ggml-small.bin", null), dir.Path);
        AppState.SaveRecordingsDir(@"D:\new", dir.Path);
        var settings = AppState.Load(dir.Path)!;
        Assert.Equal(Path.GetFullPath(@"D:\new"), settings.RecordingsDir);
        Assert.Equal("usb", settings.Backend);
        Assert.Equal(@"E:\NOTES_DEVICE", settings.Mount);
        Assert.Equal("ggml-small.bin", settings.WhisperModel);
        Assert.Null(settings.LlamaModel);
    }

    [Fact]
    public void Save_StoresAbsolutePathAndNoTempLeftover()
    {
        using var dir = new TempDir();
        var relative = Path.Combine(dir.Path, "recordings");
        Directory.CreateDirectory(relative);
        AppState.SaveRecordingsDir(relative, dir.Path);
        var state = AppState.LoadRecordingsDir(dir.Path)!;
        Assert.Equal(Path.GetFullPath(relative), state);
        Assert.Equal([Path.Combine(dir.Path, AppState.FileName)], Directory.GetFiles(dir.Path));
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
            File.WriteAllText(Path.Combine(dir.Path, AppState.FileName), content);
        }

        Assert.Null(AppState.LoadRecordingsDir(dir.Path));
    }

    [Fact]
    public void StateFile_DefaultBaseDir_IsUnderAppData()
    {
        Assert.Equal(Path.Combine(AppPaths.BaseDir, AppState.FileName), AppState.StateFile());
    }

    // Exercises the default (AppData) base dir. The real state file is
    // saved/restored around the write, so the machine state is untouched.
    [Fact]
    public void Save_Load_DefaultBaseDir_RoundTrips()
    {
        var stateFile = AppState.StateFile();
        var original = File.Exists(stateFile) ? File.ReadAllText(stateFile) : null;
        try
        {
            using var dir = new TempDir();
            AppState.SaveRecordingsDir(dir.Path);
            Assert.Equal(Path.GetFullPath(dir.Path), AppState.LoadRecordingsDir());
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

    [Fact]
    public void Load_Schema19_HasNoSignInAndNoSearchedModels()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 19, "recordings_dir": "D:\\recordings", "hf_token": "hf_pasted"}""");

        var settings = AppState.Load(dir.Path)!;

        Assert.Equal("hf_pasted", settings.HfToken);
        Assert.Null(settings.HfRefreshToken);
        Assert.Null(settings.HfExpiresAt);
        Assert.Null(settings.HfUser);
        Assert.Empty(settings.HubModels);
    }

    [Fact]
    public void Load_SkipsUnusableSearchedModelsAndToleratesDamagedFields()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """
            {"schema": 20, "recordings_dir": "D:\\recordings", "hub_models": [
              "nope",
              {"name": "no repo", "file": "f.gguf"},
              {"name": "no file", "repo": "o/r"},
              {"name": "M.gguf", "repo": "o/r", "file": "M.gguf", "revision": "", "files": "oops"},
              {"name": "dup.gguf", "repo": "o/r", "file": "dup.gguf", "params_b": "x", "ram_gb": 7},
              {"name": "other", "repo": "o/r", "file": "dup.gguf"},
              {"name": "N.gguf", "repo": "p/q", "file": "N.gguf", "revision": "rev", "params_b": 1.5,
               "files": [{"path": "N.gguf", "sha256": "ff"}, "x", {"path": ""}, {"path": "N-2.gguf"}, {"path": 1}]}
            ]}
            """);

        var settings = AppState.Load(dir.Path)!;
        Assert.Equal(20, AppState.SchemaVersion);

        Assert.Equal(3, settings.HubModels.Count);
        var m = settings.HubModels[0];
        Assert.Equal(("llama", "M.gguf", "o/r", "M.gguf", 0f, 0f, 0f, 0f, ""), (m.Family, m.Name, m.Repo, m.File, m.ParamsB, m.RamGb, m.CpuFactor, m.GpuFactor, m.Note));
        Assert.Equal("main", m.Revision);
        Assert.Empty(m.AdditionalFiles);
        Assert.Empty(m.Hashes);
        Assert.Equal(("dup.gguf", 7f), (settings.HubModels[1].File, settings.HubModels[1].RamGb));

        var n = settings.HubModels[2];
        Assert.Equal("rev", n.Revision);
        Assert.Equal(1.5f, n.ParamsB);
        Assert.Equal(["N-2.gguf"], n.AdditionalFiles);
        Assert.Equal("ff", n.HashOf("N.gguf"));
        Assert.Null(n.HashOf("N-2.gguf"));
    }

    [Fact]
    public void Load_DropsUnreadableSignInFields()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 20, "recordings_dir": "D:\\recordings", "hf_refresh_token": 7, "hf_expires_at": "soon", "hf_user": 9}""");

        var settings = AppState.Load(dir.Path)!;

        Assert.Null(settings.HfRefreshToken);
        Assert.Null(settings.HfExpiresAt);
        Assert.Null(settings.HfUser);
    }

    [Fact]
    public void Save_WritesTheSearchedModelsWithoutNulls()
    {
        using var dir = new TempDir();
        var model = new ModelInfo("llama", "M.gguf", "o/r", "M.gguf", 8f, 7f, 8f, 60f, "note") { Revision = "abc" };

        AppState.Save(new AppSettings(@"D:\recordings", "ble", null, null, null) { HubModels = [model] }, dir.Path);

        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
        var written = document.RootElement.GetProperty("hub_models")[0];
        Assert.Equal("M.gguf", written.GetProperty("name").ToString());
        Assert.Equal("abc", written.GetProperty("revision").ToString());
        Assert.Equal(JsonValueKind.Null, written.GetProperty("files")[0].GetProperty("sha256").ValueKind);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("hf_expires_at").ValueKind);
    }
}
