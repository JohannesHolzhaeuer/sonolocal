using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class RecordingServiceTests : IDisposable
{
    private const string DevicePayload = """
        [
          {"id": "1730000000", "kind": "asr", "started_at_unix_seconds": 1730000000, "wav_size": 0, "asr_size": 1600},
          {"id": "1730000001", "kind": "wav", "started_at_unix_seconds": 1730000100, "wav_size": 32512, "asr_size": 0}
        ]
        """;

    private const string LlamaStdout =
        "banner\n> prompt with TRANSCRIPT>>>\nSUMMARY TEXT\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]\n";

    /// <summary>Fakes the plaude CLI: list returns the payload, pull-one writes the WAV.</summary>
    private sealed class FakePlaude
    {
        public List<(string[] Command, int TimeoutMs)> Calls { get; } = [];

        /// <summary>What <c>files list --output json</c> prints.</summary>
        public string Payload { get; set; } = DevicePayload;

        public (int, string, string) Run(string[] command, int timeoutMs)
        {
            Calls.Add((command, timeoutMs));
            if (command.Any(x => x == "pull-one"))
            {
                var id = command[Array.IndexOf(command, "pull-one") + 1];
                var dest = command[Array.IndexOf(command, "-o") + 1];
                Directory.CreateDirectory(dest);
                File.WriteAllText(Path.Combine(dest, id + ".wav"), "wav");
            }

            return (Plaud.ExitOk, command.Any(x => x == "list") ? Payload : "", "");
        }
    }

    /// <summary>Fakes whisper-cli and llama-cli: writes the transcript / prints the summary.</summary>
    private sealed class FakeModels
    {
        public List<string[]> Commands { get; } = [];

        public (int, string) Run(string[] command, IDictionary<string, string>? environment, int timeoutMs)
        {
            Commands.Add(command);
            var name = Path.GetFileNameWithoutExtension(command[0]);
            if (name == "whisper")
            {
                var baseName = command[Array.IndexOf(command, "-of") + 1];
                File.WriteAllText(baseName + ".txt", "TRANSCRIPT");
                return (0, "");
            }

            if (name == "llama")
            {
                return (0, LlamaStdout);
            }

            throw new InvalidOperationException($"unexpected model command {name}");
        }
    }

    private sealed class Setup : IDisposable
    {
        private readonly TempDir _base;
        private readonly TempDir _recordings;

        public Setup(Func<string?>? findPlaud, Func<ToolSpec, string>? findTool)
        {
            _base = new TempDir();
            _recordings = new TempDir();
            Plaude = new FakePlaude();
            ModelRunner = new FakeModels();
            Milestones = [];
            Service = new RecordingService(
                _base.Path,
                _recordings.Path,
                milestone: Milestones.Add,
                findPlaud: findPlaud ?? (() => "C:\\plaude.exe"),
                plaudeCommand: Plaude.Run,
                runner: ModelRunner.Run,
                ensureModel: model => Task.FromResult(model.File),
                findTool: findTool ?? (spec => spec.Name == "whisper" ? "C:\\tools\\whisper.exe" : "C:\\tools\\llama.exe"));
            BaseDir = _base.Path;
            RecordingsDir = _recordings.Path;
            WhisperModel = Models.WhisperModels[0].File;
            LlamaModel = Models.LlamaModels[0].File;
        }

        public RecordingService Service { get; }
        public FakePlaude Plaude { get; }
        public FakeModels ModelRunner { get; }
        public List<string> Milestones { get; }
        public string BaseDir { get; }
        public string RecordingsDir { get; }
        public string WhisperModel { get; }
        public string LlamaModel { get; }

        public ModelInfo Whisper => Models.Resolve("whisper", WhisperModel);
        public ModelInfo Llama => Models.Resolve("llama", LlamaModel);

        public void Dispose()
        {
            _base.Dispose();
            _recordings.Dispose();
        }
    }

    private TempDir? _spareBase;

    public void Dispose() => _spareBase?.Dispose();

    private static void WriteRecordingFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void FindPlaud_UsesTheInjectedLookup()
    {
        using var s = new Setup(null, null);
        Assert.Equal("C:\\plaude.exe", s.Service.FindPlaud());
    }

    [Fact]
    public void FindPlaud_DefaultPrefersTheProvisionedBinary()
    {
        _spareBase = new TempDir();
        Directory.CreateDirectory(Path.Combine(_spareBase.Path, "tools", "plaud"));
        File.WriteAllText(Path.Combine(_spareBase.Path, "tools", "plaud", "plaude.exe"), "plaude");
        var service = new RecordingService(_spareBase.Path, _spareBase.Path);
        Assert.Equal(Path.Combine(_spareBase.Path, "tools", "plaud", "plaude.exe"), service.FindPlaud());
    }

    [Fact]
    public void FindPlaud_DefaultFallsBackToPathWhenNotProvisioned()
    {
        _spareBase = new TempDir();
        using var fake = new TempDir("bin");
        var exe = Path.Combine(fake.Path, "plaude.exe");
        File.WriteAllBytes(exe, [0x00]);
        var original = Environment.GetEnvironmentVariable("PATH")!;
        Environment.SetEnvironmentVariable("PATH", fake.Path + Path.PathSeparator + original);
        try
        {
            var service = new RecordingService(_spareBase.Path, _spareBase.Path);
            Assert.Equal(exe, service.FindPlaud());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    [Fact]
    public async Task ListDevice_BuildsCommandAndParses()
    {
        using var s = new Setup(null, null);
        var recordings = s.Service.ListDevice("ble", null);
        Assert.Equal(2, recordings.Count);
        Assert.Equal(
            new[] { "C:\\plaude.exe", "--backend", "ble", "files", "list", "--output", "json" },
            s.Plaude.Calls[0].Command);
        Assert.Equal(Plaud.ListTimeoutMs, s.Plaude.Calls[0].TimeoutMs);
    }

    [Fact]
    public void ListDevice_WithoutPlaudeThrowsWithHint()
    {
        using var s = new Setup(() => null, null);
        var exc = Assert.Throws<ProcessingException>(() => s.Service.ListDevice("ble", null));
        Assert.Contains("plaude is not available", exc.Message);
        Assert.Contains("setup wizard", exc.Hint);
    }

    [Fact]
    public void ListLocal_ScansTheRecordingsDirectory()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var local = s.Service.ListLocal();
        Assert.Single(local);
        Assert.Equal("1730000000", local[0].Id);
    }

    [Fact]
    public async Task DownloadAsync_WritesIntoTheRecordingSubdirectory()
    {
        using var s = new Setup(null, null);
        var wav = await s.Service.DownloadAsync("1730000000", "ble", null);
        Assert.Equal(Path.Combine(s.RecordingsDir, "1730000000", "1730000000.wav"), wav);
        var (cmd, timeout) = s.Plaude.Calls[0];
        Assert.Equal(
            new[]
            {
                "C:\\plaude.exe", "--backend", "ble",
                "--timeout", (Plaud.PullTimeoutMs / 1000).ToString(),
                "files", "pull-one", "1730000000",
                "-o", Path.Combine(s.RecordingsDir, "1730000000"),
                "--resume",
            },
            cmd);
        Assert.Equal(Plaud.PullTimeoutMs, timeout);
        Assert.Contains("downloading 1730000000 (ble)", string.Join('\n', s.Milestones));
    }

    [Fact]
    public async Task TranscribeAsync_MissingAudioThrowsWithHint()
    {
        using var s = new Setup(null, null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.TranscribeAsync("1730000000", s.Whisper));
        Assert.Contains("no audio", exc.Message);
        Assert.Contains("download", exc.Hint);
    }

    [Fact]
    public async Task TranscribeAsync_RunsWhisperNextToTheAudio()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var transcript = await s.Service.TranscribeAsync("1730000000", s.Whisper);
        Assert.Equal(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), transcript);
        Assert.Equal("TRANSCRIPT", File.ReadAllText(transcript));
        var command = s.ModelRunner.Commands[0];
        Assert.Equal("C:\\tools\\whisper.exe", command[0]);
        Assert.Contains("-l", command);
        Assert.Contains("auto", command);
    }

    [Fact]
    public async Task SummarizeAsync_MissingTranscriptThrowsWithHint()
    {
        using var s = new Setup(null, null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.SummarizeAsync("1730000000", s.Llama));
        Assert.Contains("no transcript", exc.Message);
        Assert.Contains("transcribe", exc.Hint);
    }

    [Fact]
    public async Task SummarizeAsync_WritesTheSummaryNextToTheAudio()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        var summary = await s.Service.SummarizeAsync("1730000000", s.Llama);
        Assert.Equal(Plaud.SummaryPath(s.RecordingsDir, "1730000000"), summary);
        Assert.Equal("SUMMARY TEXT\n", File.ReadAllText(summary));
        Assert.Equal("C:\\tools\\llama.exe", s.ModelRunner.Commands[0][0]);
    }

    [Fact]
    public async Task TranscribeAsync_MissingWhisperToolUsesTheDefaultLookup()
    {
        // no injected findTool and no whisper tool installed: the default lookup must fail clearly
        _spareBase = new TempDir();
        var recordings = Path.Combine(_spareBase.Path, "recordings");
        var service = new RecordingService(
            _spareBase.Path,
            recordings,
            plaudeCommand: (_, _) => (Plaud.ExitOk, "[]", ""),
            ensureModel: _ => Task.FromResult("m"),
            runner: (_, _, _) => (0, ""));
        WriteRecordingFile(Plaud.AudioPath(recordings, "1730000000"), "wav");
        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            service.TranscribeAsync("1730000000", Models.WhisperModels[0]));
        Assert.Contains("the whisper tool is not set up", exc.Message);
        Assert.Contains("setup wizard", exc.Hint);
    }

    [Fact]
    public async Task ProcessAllNew_ProcessesOnlyTheNewRecordings()
    {
        using var s = new Setup(null, null);
        // the first recording is already local
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var done = await s.Service.ProcessAllNewAsync("ble", null, s.Whisper, s.Llama);

        Assert.Equal(1, done);
        var pulls = s.Plaude.Calls.Where(c => c.Command.Any(x => x == "pull-one")).ToList();
        Assert.Single(pulls);
        Assert.Contains("1730000001", pulls[0].Command);
        // one transcription + one summarization for the new recording
        Assert.Single(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Single(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.True(Plaud.IsDownloaded(s.RecordingsDir, "1730000001"));
        Assert.True(File.Exists(Plaud.TranscriptPath(s.RecordingsDir, "1730000001")));
        Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, "1730000001")));
        var log = string.Join('\n', s.Milestones);
        Assert.Contains("1 new recording(s) to process", log);
        Assert.Contains("1730000001: done", log);
    }

    [Fact]
    public async Task ProcessAllNew_ProcessesInStartedAtOrder()
    {
        using var s = new Setup(null, null);
        // the device lists the newer recording first; processing must sort by start time
        s.Plaude.Payload = """
            [
              {"id": "1730000100", "kind": "wav", "started_at_unix_seconds": 1730000100, "wav_size": 32512, "asr_size": 0},
              {"id": "1730000000", "kind": "wav", "started_at_unix_seconds": 1730000000, "wav_size": 32512, "asr_size": 0}
            ]
            """;

        var done = await s.Service.ProcessAllNewAsync("ble", null, s.Whisper, s.Llama);

        Assert.Equal(2, done);
        var pulled = s.Plaude.Calls
            .Where(c => c.Command.Any(x => x == "pull-one"))
            .Select(c => c.Command[Array.IndexOf(c.Command, "pull-one") + 1])
            .ToList();
        Assert.Equal(new[] { "1730000000", "1730000100" }, pulled);
    }

    [Fact]
    public async Task TranscribeAsync_DefaultToolLookupUsesTheProvisionedBinary()
    {
        _spareBase = new TempDir();
        var recordings = Path.Combine(_spareBase.Path, "recordings");
        var whisperDir = Path.Combine(_spareBase.Path, "tools", "whisper");
        Directory.CreateDirectory(Path.Combine(whisperDir, "bin"));
        File.WriteAllText(Path.Combine(whisperDir, "bin", "whisper-cli.exe"), "x");
        File.WriteAllText(Path.Combine(whisperDir, "manifest.json"), """{"tool": "whisper", "version": "b520"}""");
        var commands = new List<string[]>();
        var service = new RecordingService(
            _spareBase.Path,
            recordings,
            plaudeCommand: (_, _) => (Plaud.ExitOk, "[]", ""),
            ensureModel: _ => Task.FromResult("m"),
            runner: (cmd, _, _) =>
            {
                commands.Add(cmd);
                var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
                File.WriteAllText(baseName + ".txt", "T");
                return (0, "");
            });
        WriteRecordingFile(Plaud.AudioPath(recordings, "1730000000"), "wav");

        var transcript = await service.TranscribeAsync("1730000000", Models.WhisperModels[0]);

        Assert.Equal(Plaud.TranscriptPath(recordings, "1730000000"), transcript);
        Assert.Equal(Path.Combine(whisperDir, "bin", "whisper-cli.exe"), commands[0][0]);
    }

    [Fact]
    public async Task ProcessAllNew_NothingNew()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        var done = await s.Service.ProcessAllNewAsync("ble", null, s.Whisper, s.Llama);
        Assert.Equal(0, done);
        Assert.Contains("no new recordings on the device", string.Join('\n', s.Milestones));
    }

    [Fact]
    public async Task ProcessAllNew_WithoutPlaudeThrows()
    {
        using var s = new Setup(() => null, null);
        await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ProcessAllNewAsync("ble", null, s.Whisper, s.Llama));
    }

    [Theory]
    [InlineData(0, "length unknown")]
    [InlineData(180, "~3 min")]
    [InlineData(3600, "~1 h 0 min")]
    [InlineData(5400, "~1 h 30 min")]
    public void DescribeDuration_Formats(double seconds, string expected)
    {
        Assert.Equal(expected, RecordingService.DescribeDuration(seconds));
    }
}
