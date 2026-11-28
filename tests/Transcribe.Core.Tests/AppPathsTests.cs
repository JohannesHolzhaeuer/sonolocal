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
            "osteochondroma, pain therapy", true, "hf_abc123", "de"), dir.Path);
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
        Assert.Empty(settings.Files);
        Assert.Equal(7, PlaudState.SchemaVersion);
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
        var settings = new PlaudSettings(@"D:\recordings", "ble", null, null, null)
        {
            Files = new Dictionary<string, FileSettings>
            {
                ["rec1"] = new FileSettings("de", true, 0.75, 300, 700, 400, 0.35),
                ["rec2"] = new FileSettings("auto", false),
            },
        };
        PlaudState.Save(settings, dir.Path);
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Equal(2, loaded.Files.Count);
        Assert.Equal(new FileSettings("de", true, 0.75, 300, 700, 400, 0.35), loaded.Files["rec1"]);
        Assert.Equal(new FileSettings("auto", false), loaded.Files["rec2"]);
    }

    [Fact]
    public void SaveFileSettings_UpdatesOnlyThatRecording()
    {
        using var dir = new TempDir();
        PlaudState.SaveRecordingsDir(@"D:\recordings", dir.Path);
        PlaudState.SaveFileSettings("rec1", new FileSettings("de"), dir.Path);
        PlaudState.SaveFileSettings("rec2", new FileSettings("fr", false), dir.Path);
        PlaudState.SaveFileSettings("rec1", new FileSettings("ja", true, 0.8), dir.Path);
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Equal(@"D:\recordings", loaded.RecordingsDir); // the other settings survive
        Assert.Equal(2, loaded.Files.Count);
        Assert.Equal("ja", loaded.Files["rec1"].Language);
        Assert.Equal(0.8, loaded.Files["rec1"].VadThreshold);
        Assert.Equal("fr", loaded.Files["rec2"].Language);
        Assert.False(loaded.Files["rec2"].VadEnabled);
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
        PlaudState.SaveFileSettings("rec1", new FileSettings("de") with { Speakers = names }, dir.Path);
        var loaded = PlaudState.LoadFileSettings("rec1", dir.Path)!;
        Assert.Equal("de", loaded.Language);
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
        Assert.Equal("auto", PlaudState.LoadFileSettings("rec1", dir.Path)!.Language);
    }

    [Fact]
    public void LoadFileSettings_MissingStateFileReturnsNull()
    {
        using var dir = new TempDir();
        Assert.Null(PlaudState.LoadFileSettings("rec1", dir.Path));
    }

    [Fact]
    public void Load_FileSettingsFallBackToTheirDefaults()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, PlaudState.FileName),
            """
            {"schema": 6, "recordings_dir": "D:\\recordings", "files": {
                "known": {"language": "de"},
                "badlang": {"language": "xx"},
                "badnums": {"vad_threshold": "nope", "vad_min_speech_ms": 42.5, "vad_min_silence_ms": true},
                "notanobject": "de",
                "empty": {}
            }}
            """);
        var loaded = PlaudState.Load(dir.Path)!;
        Assert.Equal("de", loaded.Files["known"].Language);
        Assert.True(loaded.Files["known"].VadEnabled); // VAD is on by default
        Assert.Equal("auto", loaded.Files["badlang"].Language);
        Assert.Equal(0.50, loaded.Files["badnums"].VadThreshold);
        Assert.Equal(200, loaded.Files["badnums"].VadMinSpeechMs);
        Assert.Equal(500, loaded.Files["badnums"].VadMinSilenceMs);
        Assert.True(loaded.Files["empty"].VadEnabled);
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
        Assert.Equal("de", loaded.Files["rec1"].Language);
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
