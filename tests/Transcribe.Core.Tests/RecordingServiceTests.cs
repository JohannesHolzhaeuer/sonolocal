using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class RecordingServiceTests : IDisposable
{
    private static readonly string[] ExpectedListDeviceCommand =
        ["C:\\plaude.exe", "--backend", "ble", "files", "list", "--output", "json"];
    private static readonly string[] ExpectedPullOrder = ["1730000000", "1730000100"];

    private const string DevicePayload = """
        [
          {"id": "1730000000", "kind": "asr", "started_at_unix_seconds": 1730000000, "wav_size": 0, "asr_size": 1600},
          {"id": "1730000001", "kind": "wav", "started_at_unix_seconds": 1730000100, "wav_size": 32512, "asr_size": 0}
        ]
        """;

    private const string LlamaStdout =
        "banner\n> prompt with TRANSCRIPT>>>\nSUMMARY TEXT\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]\n";

    private const string CorrectionStdout =
        "banner\n> prompt with CORRECTION>>>\nCORRECTED TEXT\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]\n";

    /// <summary>Fakes the plaude CLI: list returns the payload, pull-one writes the WAV.</summary>
    private sealed class FakePlaude
    {
        public List<(string[] Command, int TimeoutMs)> Calls { get; } = [];

        /// <summary>What <c>files list --output json</c> prints.</summary>
        public string Payload { get; set; } = DevicePayload;

        /// <summary>When set, the pull-one command writes the WAV and then throws a cancellation.</summary>
        public bool ThrowOnPull { get; set; }

        public (int, string, string) Run(string[] command, int timeoutMs, IDictionary<string, string>? environment, CancellationToken cancellationToken)
        {
            Calls.Add((command, timeoutMs));
            if (command.Any(x => x == "pull-one"))
            {
                var id = command[Array.IndexOf(command, "pull-one") + 1];
                var dest = command[Array.IndexOf(command, "-o") + 1];
                Directory.CreateDirectory(dest);
                File.WriteAllText(Path.Combine(dest, id + ".wav"), "wav");
                if (ThrowOnPull)
                {
                    throw new OperationCanceledException();
                }
            }

            return (Plaud.ExitOk, command.Any(x => x == "list") ? Payload : "", "");
        }
    }

    /// <summary>Fakes whisper-cli, llama-cli, ffmpeg and the pyannote driver: writes the transcript / prints the summary / corrects / converts / writes the RTTM.</summary>
    private sealed class FakeModels
    {
        public List<string[]> Commands { get; } = [];

        /// <summary>The prompts the faked llama-cli received (in run order).</summary>
        public List<string> Prompts { get; } = [];

        /// <summary>When set, llama-cli fails with this output.</summary>
        public string? LlamaError { get; set; }

        /// <summary>What the faked whisper writes as TSV (the per-line times).</summary>
        public const string DefaultTsv =
            "start\tend\tspeaker\ttext\n0.000\t2.000\t\tHallo\n2.000\t4.000\t\tWelt\n";

        public string WhisperTsv { get; set; } = DefaultTsv;

        /// <summary>When set, ffmpeg exits with code 1 and this output.</summary>
        public string? FfmpegError { get; set; }

        /// <summary>When set, the pyannote driver exits with code 1 and this output.</summary>
        public string? PyannoteError { get; set; }

        /// <summary>The latest environment passed to the faked pyannote driver.</summary>
        public IDictionary<string, string>? PyannoteEnvironment { get; private set; }

        /// <summary>What the faked pyannote driver writes as RTTM.</summary>
        public string PyannoteRttm { get; set; } =
            "SPEAKER rec 1 0.000 2.000 <NA> <NA> SPEAKER_00 <NA> <NA>\nSPEAKER rec 1 2.000 2.000 <NA> <NA> SPEAKER_01 <NA> <NA>\n";

        public (int, string) Run(string[] command, IDictionary<string, string>? environment, int timeoutMs)
        {
            Commands.Add(command);
            var name = Path.GetFileNameWithoutExtension(command[0]);
            if (name == "whisper")
            {
                var baseName = command[Array.IndexOf(command, "-of") + 1];
                File.WriteAllText(baseName + ".txt", "TRANSCRIPT");
                File.WriteAllText(baseName + ".tsv", WhisperTsv);
                return (0, "");
            }

            if (name == "python" && command.Any(c => c.EndsWith("diarize.py", StringComparison.Ordinal)))
            {
                PyannoteEnvironment = environment;
                if (PyannoteError is not null)
                {
                    return (1, PyannoteError);
                }

                File.WriteAllText(command[^1], PyannoteRttm);
                return (0, "");
            }

            if (name == "llama")
            {
                var prompt = File.ReadAllText(command[Array.IndexOf(command, "-f") + 1]);
                Prompts.Add(prompt);
                if (LlamaError is not null)
                {
                    return (1, LlamaError);
                }

                // the correction prompt starts with the correction instructions
                return prompt.Contains("Correct the spelling of the transcript below.", StringComparison.Ordinal)
                    ? (0, CorrectionStdout)
                    : (0, LlamaStdout);
            }

            if (name == "ffmpeg")
            {
                if (FfmpegError is not null)
                {
                    return (1, FfmpegError);
                }

                File.WriteAllText(command[^1], "flac");
                return (0, "");
            }

            throw new InvalidOperationException($"unexpected model command {name}");
        }
    }

    /// <summary>Fakes the official plaud cloud CLI: files prints a table, audio prints a URL.</summary>
    private sealed class FakeCloud
    {
        public List<(string[] Command, int TimeoutMs, IDictionary<string, string>? Environment)> Calls { get; } = [];
        public int Exit { get; set; }
        public string FilesStdout { get; set; } = FilesTable;
        public string AudioStdout { get; set; } =
            "Audio Download URL:\nhttps://plaud.test/files/{id}.flac?X-Amz-Signature=abc\n";

        /// <summary>A realistic <c>plaud files</c> table (fixed-width rows, built without raw literals).</summary>
        public static readonly string FilesTable = string.Join("\n",
        [
            " Files on this page: 2",
            " " + "ID".PadRight(34) + " " + "NAME".PadRight(36) + " " + "DATE".PadRight(12) + " DURATION",
            " " + new string('─', 98),
            " " + "7f3a9c2e1b4d5f608192".PadRight(34) + " " + "Q3 planning".PadRight(36) + " " + "2026-11-25".PadRight(12) + " 12m05s",
            " " + "0123456789abcdef012345".PadRight(34) + " " + "Call with vendor".PadRight(36) + " " + "2026-11-20".PadRight(12) + " 1h20m",
            " Page 1",
        ]);

        public (int, string, string) Run(string[] command, int timeoutMs, IDictionary<string, string>? environment, CancellationToken cancellationToken)
        {
            Calls.Add((command, timeoutMs, environment));
            if (Exit != 0)
            {
                return (Exit, "", "");
            }

            if (command.Contains("files"))
            {
                return (PlaudCloud.ExitOk, FilesStdout, "");
            }

            if (command.Contains("audio"))
            {
                var id = command[Array.IndexOf(command, "audio") + 1];
                return (PlaudCloud.ExitOk, AudioStdout.Replace("{id}", id), "");
            }

            if (command.Contains("login"))
            {
                return (PlaudCloud.ExitOk, "Logged in as test@example.com", "");
            }

            return (PlaudCloud.ExitOk, "", "");
        }
    }

    /// <summary>Fakes the cloud audio download: writes the configured bytes to the destination.</summary>
    private sealed class FakeDownload
    {
        public List<Uri> Urls { get; } = [];

        /// <summary>Bytes the "server" sends (default: a FLAC magic header).</summary>
        public byte[] Bytes { get; set; } = { 0x66, 0x4C, 0x61, 0x43, 0, 0, 0, 0 };

        /// <summary>When set, the download fails with this exception.</summary>
        public Exception? Failure { get; set; }

        /// <summary>Progress values the download reports (default: none).</summary>
        public List<(long Done, long? Total)> ProgressReports { get; } = [];

        /// <summary>SHA-256 the download reports (default: "sha").</summary>
        public string Hash { get; set; } = "sha";

        public Task<string> Run(Uri url, string dest, Action<long, long?>? progress, CancellationToken cancellationToken)
        {
            Urls.Add(url);
            if (Failure is not null)
            {
                throw Failure;
            }

            foreach (var (done, total) in ProgressReports)
            {
                progress?.Invoke(done, total);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, Bytes);
            return Task.FromResult(Hash);
        }
    }

    private sealed class Setup : IDisposable
    {
        private readonly TempDir _base;
        private readonly TempDir _recordings;

        public const string CloudNode = "C:\\node.exe";
        public const string CloudCli = "C:\\cli.js";

        public Setup(
            Func<string?>? findPlaud,
            Func<ToolSpec, string>? findTool,
            Action<double?>? progress = null,
            ProcessRunner.StreamingRunner? streaming = null,
            Action<string>? logLine = null,
            ProcessRunner.StreamingRunner? lineStreaming = null)
        {
            _base = new TempDir();
            _recordings = new TempDir();
            Plaude = new FakePlaude();
            Cloud = new FakeCloud();
            Download = new FakeDownload();
            ModelRunner = new FakeModels();
            Milestones = [];
            BaseDir = _base.Path;
            RecordingsDir = _recordings.Path;
            WhisperModel = Models.WhisperModels[0].File;
            LlamaModel = Models.LlamaModels[0].File;
            Service = CreateService(findPlaud, findTool, progress, streaming, logLine, lineStreaming);
        }

        private RecordingService CreateService(
            Func<string?>? findPlaud, Func<ToolSpec, string>? findTool,
            Action<double?>? progress, ProcessRunner.StreamingRunner? streaming,
            Action<string>? logLine, ProcessRunner.StreamingRunner? lineStreaming) =>
            new(
                BaseDir,
                RecordingsDir,
                milestone: Milestones.Add,
                progress: progress,
                logLine: logLine,
                seams: new RecordingService.RecordingServiceSeams
                {
                    FindPlaud = findPlaud ?? (() => "C:\\plaude.exe"),
                    PlaudeCommand = Plaude.Run,
                    Runner = ModelRunner.Run,
                    EnsureModel = (model, _) => Task.FromResult(model.File),
                    FindTool = findTool ?? (spec => spec.Name == "whisper" ? "C:\\tools\\whisper.exe" : "C:\\tools\\llama.exe"),
                    DownloadFile = Download.Run,
                    FindPlaudCloud = () => (CloudNode, CloudCli),
                    CloudCommand = Cloud.Run,
                    FindFfmpeg = () => "C:\\tools\\ffmpeg.exe",
                    EnsureFfmpeg = () => Task.FromResult(new ToolStatus(Tools.Ffmpeg, true)),
                    FindPyannote = _ => PyannoteInstalled
                        ? ("C:\\pyannote\\python.exe", "C:\\pyannote\\diarize.py")
                        : null,
                    EnsurePyannote = _ =>
                    {
                        if (PyannoteEnsureFails)
                        {
                            return Task.FromResult(new ToolStatus(Tools.Pyannote, false, Detail: "boom"));
                        }

                        PyannoteInstalled = true; // the (faked) provisioning succeeds
                        return Task.FromResult(new ToolStatus(Tools.Pyannote, true));
                    },
                    WhisperStreaming = streaming,
                    LineStreaming = lineStreaming,
                });

        public RecordingService Service { get; set; }
        public FakePlaude Plaude { get; }
        public FakeCloud Cloud { get; }
        public FakeDownload Download { get; }
        public FakeModels ModelRunner { get; }
        public List<string> Milestones { get; }
        public string BaseDir { get; }
        public string RecordingsDir { get; }
        public string WhisperModel { get; }
        public string LlamaModel { get; }

        public ModelInfo Whisper => Models.Resolve("whisper", WhisperModel);
        public ModelInfo Llama => Models.Resolve("llama", LlamaModel);

        /// <summary>When set, the pyannote pipeline is reported as already installed.</summary>
        public bool PyannoteInstalled { get; set; }

        /// <summary>When set, the pyannote self-provisioning fails (the tool stays missing).</summary>
        public bool PyannoteEnsureFails { get; set; }

        public void Dispose()
        {
            _base.Dispose();
            _recordings.Dispose();
        }
    }

    private TempDir? _spareBase;

    public void Dispose()
    {
        _spareBase?.Dispose();
        GC.SuppressFinalize(this);
    }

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
        Assert.Equal(ExpectedListDeviceCommand, s.Plaude.Calls[0].Command);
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
        var wav = await s.Service.DownloadAsync("1730000000", "ble", null, cancellationToken: CancellationToken.None);
        Assert.Equal(Path.Combine(s.RecordingsDir, "1730000000", "1730000000.wav"), wav);
        var (cmd, timeout) = s.Plaude.Calls[0];
        Assert.Equal(
            new[]
            {
                "C:\\plaude.exe", "--backend", "ble",
                "--timeout", (Plaud.PullTimeoutMs / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture),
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
            () => s.Service.TranscribeAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None));
        Assert.Contains("no audio", exc.Message);
        Assert.Contains("download", exc.Hint);
    }

    [Fact]
    public async Task TranscribeAsync_RunsWhisperNextToTheAudio()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var transcript = await s.Service.TranscribeAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None);
        Assert.Equal(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), transcript);
        Assert.Equal("TRANSCRIPT", File.ReadAllText(transcript));
        var command = s.ModelRunner.Commands[0];
        Assert.Equal("C:\\tools\\whisper.exe", command[0]);
        Assert.Contains("-l", command);
        Assert.Contains("auto", command);
    }

    [Fact]
    public async Task TranscribeAsync_PassesTheInitialPromptToWhisper()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        await s.Service.TranscribeAsync("1730000000", s.Whisper, "This is a doctor appointment.", cancellationToken: CancellationToken.None);
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal("This is a doctor appointment.", command[Array.IndexOf(command, "--prompt") + 1]);
    }

    // -- audio enhancement ---------------------------------------------------------

    [Fact]
    public async Task EnhanceAudioAsync_MissingAudioThrowsWithHint()
    {
        using var s = new Setup(null, null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None));
        Assert.Contains("no audio", exc.Message);
        Assert.Contains("download", exc.Hint);
    }

    [Fact]
    public async Task EnhanceAudioAsync_WritesTheEnhancedCopyWithTheFilterChain()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var enhanced = await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);
        Assert.Equal(Plaud.EnhancedAudioPath(s.RecordingsDir, "1730000000"), enhanced);
        Assert.True(File.Exists(enhanced));
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.Equal("C:\\tools\\ffmpeg.exe", command[0]);
        Assert.Equal(Plaud.AudioPath(s.RecordingsDir, "1730000000"), command[Array.IndexOf(command, "-i") + 1]);
        Assert.Equal("highpass=f=80,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=16000,aformat=sample_fmts=s16",
            command[Array.IndexOf(command, "-af") + 1]);
        Assert.Equal(enhanced, command[^1]);
        Assert.Contains("improving 1730000000.wav", string.Join('\n', s.Milestones));
        Assert.Contains("1730000000: audio improved", s.Milestones);
    }

    [Fact]
    public async Task EnhanceAudioAsync_UsesTheGivenSettings()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        await s.Service.EnhanceAudioAsync("1730000000", new AudioEnhanceSettings(Denoise: true, HighPassHz: 120), cancellationToken: CancellationToken.None);
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.Equal("highpass=f=120,afftdn=nf=-25,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=16000,aformat=sample_fmts=s16",
            command[Array.IndexOf(command, "-af") + 1]);
    }

    [Fact]
    public async Task EnhanceAudioAsync_SkipsWhenTheEnhancedFileExists()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var first = await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);
        s.ModelRunner.Commands.Clear();
        var second = await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);
        Assert.Equal(first, second);
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.Contains("1730000000: enhanced audio already exists", s.Milestones);
    }

    [Fact]
    public async Task EnhanceAudioAsync_ReEnhancesAnEmptyExistingFile()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.EnhancedAudioPath(s.RecordingsDir, "1730000000"), ""); // leftover of an interrupted run
        var enhanced = await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);
        Assert.True(new FileInfo(enhanced).Length > 0);
        Assert.Single(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
    }

    [Fact]
    public async Task EnhanceAudioAsync_LogsFfmpegLinesWithTheToolPrefix()
    {
        var logLines = new List<string>();
        using var s = new Setup(
            null, null,
            logLine: logLines.Add,
            lineStreaming: (cmd, _, onStdoutLine, onStderrLine, _) =>
            {
                onStderrLine!("size= 11KiB time=00:00:01.00 speed=34.9x");
                File.WriteAllText(cmd[^1], "flac");
                return (0, "", "size= 11KiB time=00:00:01.00 speed=34.9x");
            });
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);

        Assert.Collection(
            logLines,
            line => Assert.Equal("[ffmpeg] size= 11KiB time=00:00:01.00 speed=34.9x", line));
    }

    [Fact]
    public async Task EnhanceAudioAsync_ReportsAnIndeterminateProgress()
    {
        var progress = new List<double?>();
        using var s = new Setup(null, null, progress: progress.Add);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);

        Assert.Contains(null, progress);
    }

    [Fact]
    public async Task TranscribeAsync_PrefersTheEnhancedAudioWhenPresent()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var enhanced = await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);
        s.ModelRunner.Commands.Clear();
        await s.Service.TranscribeAsync("1730000000", s.Whisper, preferEnhanced: true, cancellationToken: CancellationToken.None);
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal(enhanced, command[Array.IndexOf(command, "-f") + 1]);
    }

    [Theory]
    [InlineData(true)]  // preferEnhanced but no enhanced file: fall back to the original
    [InlineData(false)] // no preference: the original
    public async Task TranscribeAsync_FallsBackToTheOriginalAudio(bool preferEnhanced)
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        await s.Service.TranscribeAsync("1730000000", s.Whisper, preferEnhanced: preferEnhanced, cancellationToken: CancellationToken.None);
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal(Plaud.AudioPath(s.RecordingsDir, "1730000000"), command[Array.IndexOf(command, "-f") + 1]);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_PrefersTheEnhancedAudioWhenPresent()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        await s.Service.TranscribeAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None);
        var enhanced = await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);
        s.ModelRunner.Commands.Clear();
        await s.Service.AttributeSpeakersAsync(
            "1730000000", s.Whisper, hfToken: "hf_1", preferEnhanced: true, cancellationToken: CancellationToken.None);
        var pyannote = s.ModelRunner.Commands.Single(
            c => c.Any(x => x.EndsWith("diarize.py", StringComparison.Ordinal)));
        Assert.Contains(enhanced, pyannote);
    }

    // -- spelling correction ---------------------------------------------------------

    [Fact]
    public async Task CorrectTranscriptAsync_MissingTranscriptThrowsWithHint()
    {
        using var s = new Setup(null, null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None));
        Assert.Contains("no transcript", exc.Message);
        Assert.Contains("transcribe the recording first", exc.Hint);
    }

    [Fact]
    public async Task CorrectTranscriptAsync_EmptyTranscriptIsASkip()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "  \n ");
        var path = await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);
        Assert.Equal(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), path);
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Contains("1730000000: the transcript is empty - nothing to correct", s.Milestones);
        Assert.False(File.Exists(Plaud.RawTranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task CorrectTranscriptAsync_FirstRunCapturesTheRawCopyAndCorrects()
    {
        using var s = new Setup(null, null);
        var transcript = Plaud.TranscriptPath(s.RecordingsDir, "1730000000");
        WriteRecordingFile(transcript, "helo wrld");
        var raw = Plaud.RawTranscriptPath(s.RecordingsDir, "1730000000");

        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        // the raw copy keeps the uncorrected text; the transcript is corrected
        Assert.Equal("helo wrld", File.ReadAllText(raw));
        Assert.Equal("CORRECTED TEXT\n", File.ReadAllText(transcript));
        Assert.Contains("correcting the transcript's spelling ...", string.Join('\n', s.Milestones));
        Assert.Contains("1730000000: transcript corrected", s.Milestones);
        // the model worked on the raw copy
        var prompt = s.ModelRunner.Prompts.Single();
        Assert.Contains("helo wrld", prompt);
        Assert.Contains("Correct the spelling of the transcript below.", prompt);
    }

    [Fact]
    public async Task CorrectTranscriptAsync_SecondRunIsASkip()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");
        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);
        s.ModelRunner.Commands.Clear();

        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Contains("1730000000: transcript already corrected", s.Milestones);
    }

    [Fact]
    public async Task CorrectTranscriptAsync_ReCorrectsWhenTheTranscriptChanged()
    {
        using var s = new Setup(null, null);
        var transcript = Plaud.TranscriptPath(s.RecordingsDir, "1730000000");
        var raw = Plaud.RawTranscriptPath(s.RecordingsDir, "1730000000");
        WriteRecordingFile(transcript, "helo wrld");
        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);
        s.ModelRunner.Commands.Clear();
        s.ModelRunner.Prompts.Clear();

        // a re-transcription (or a speaker re-label) rewrites the transcript:
        // it is now newer than the raw copy
        File.WriteAllText(transcript, "new TRANSCRIPT");
        File.SetLastWriteTimeUtc(transcript, DateTime.UtcNow.AddSeconds(5));

        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        // the raw copy was re-captured from the new transcript
        Assert.Equal("new TRANSCRIPT", File.ReadAllText(raw));
        Assert.Equal("CORRECTED TEXT\n", File.ReadAllText(transcript));
        Assert.Contains("new TRANSCRIPT", s.ModelRunner.Prompts.Single());
        Assert.Single(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
    }

    [Fact]
    public async Task CorrectTranscriptAsync_PassesTheDictionaryIntoThePrompt()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");
        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, "Osteochondrom", cancellationToken: CancellationToken.None);
        Assert.Contains("exactly this spelling: Osteochondrom", s.ModelRunner.Prompts.Single());
    }

    [Fact]
    public async Task CorrectTranscriptAsync_UsesTheGivenModel()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");
        var other = Models.Resolve("llama", "Qwen3-8B-Q4_K_M.gguf");
        await s.Service.CorrectTranscriptAsync("1730000000", other, cancellationToken: CancellationToken.None);
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Equal(other.File, command[Array.IndexOf(command, "-m") + 1]);
    }

    [Fact]
    public async Task CorrectTranscriptAsync_LogsLlamaLinesAndReportsProgress()
    {
        var logLines = new List<string>();
        var progress = new List<double?>();
        using var s = new Setup(
            null, null,
            progress: progress.Add,
            logLine: logLines.Add,
            lineStreaming: (cmd, _, onStdoutLine, onStderrLine, _) =>
            {
                onStdoutLine!("generated text line");
                onStderrLine!("llama banner line");
                return (0, CorrectionStdout, "llama banner line");
            });
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");

        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Contains(null, progress);
        Assert.Collection(
            logLines,
            line => Assert.Equal("[llama] generated text line", line),
            line => Assert.Equal("[llama] llama banner line", line));
        Assert.Equal("CORRECTED TEXT\n",
            File.ReadAllText(Plaud.TranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task CorrectTranscriptAsync_FailureLeavesTheTranscriptUntouched()
    {
        using var s = new Setup(null, null);
        var transcript = Plaud.TranscriptPath(s.RecordingsDir, "1730000000");
        WriteRecordingFile(transcript, "helo wrld");
        s.ModelRunner.LlamaError = "model error";
        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None));
        Assert.Contains("llama failed", exc.Message);
        Assert.Contains("model error", exc.Message);
        Assert.Equal("helo wrld", File.ReadAllText(transcript));
    }

    [Fact]
    public async Task SummarizeAsync_MissingTranscriptThrowsWithHint()
    {
        using var s = new Setup(null, null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None));
        Assert.Contains("no transcript", exc.Message);
        Assert.Contains("transcribe", exc.Hint);
    }

    [Fact]
    public async Task SummarizeAsync_WritesTheSummaryNextToTheAudio()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        var summary = await s.Service.SummarizeAsync(
            "1730000000", s.Llama, summaryPrompt: "Only list action items.", cancellationToken: CancellationToken.None);
        Assert.Equal(Plaud.SummaryPath(s.RecordingsDir, "1730000000"), summary);
        Assert.Equal("SUMMARY TEXT\n", File.ReadAllText(summary));
        Assert.Equal("C:\\tools\\llama.exe", s.ModelRunner.Commands[0][0]);
        Assert.Contains("Only list action items.", s.ModelRunner.Prompts.Single());
    }

    [Fact]
    public async Task SummarizeAsync_MissingModelUsesTheCustomDirectoryAndReportsDetails()
    {
        // the default ensureModel (no injection) downloads the missing model through
        // the injected downloadFile and reports milestones and byte-level progress
        _spareBase = new TempDir();
        var recordings = Path.Combine(_spareBase.Path, "recordings");
        var models = Path.Combine(_spareBase.Path, "custom-models");
        var download = new FakeDownload();
        var milestones = new List<string>();
        var details = new List<ModelDownloadProgress>();
        var service = new RecordingService(
            _spareBase.Path,
            recordings,
            milestone: milestones.Add,
            seams: new RecordingService.RecordingServiceSeams
            {
                FindPlaud = () => "C:\\plaude.exe",
                PlaudeCommand = (_, _, _, _) => (Plaud.ExitOk, "[]", ""),
                Runner = new FakeModels().Run,
                FindTool = spec => "C:\\tools\\llama.exe",
                DownloadFile = download.Run,
            },
            modelDownloadProgress: details.Add)
        {
            ModelsDir = models,
        };
        WriteRecordingFile(Plaud.TranscriptPath(recordings, "1730000000"), "TRANSCRIPT");
        var llama = Models.LlamaModels[0];
        download.Hash = llama.Sha256!;
        download.ProgressReports.Add((4, 8));

        var summary = await service.SummarizeAsync("1730000000", llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Plaud.SummaryPath(recordings, "1730000000"), summary);
        Assert.True(File.Exists(Path.Combine(models, "llama", llama.File)));
        Assert.Equal(llama.DownloadUrl, download.Urls.Single());
        Assert.Contains($"downloading model {llama.Name} ({llama.File}) ...", milestones);
        var detail = Assert.Single(details);
        Assert.Same(llama, detail.Model);
        Assert.Equal(4, detail.BytesDownloaded);
        Assert.Equal(8, detail.TotalBytes);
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
            seams: new RecordingService.RecordingServiceSeams
            {
                PlaudeCommand = (_, _, _, _) => (Plaud.ExitOk, "[]", ""),
                EnsureModel = (_, _) => Task.FromResult("m"),
                Runner = (_, _, _) => (0, ""),
            });
        WriteRecordingFile(Plaud.AudioPath(recordings, "1730000000"), "wav");
        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            service.TranscribeAsync("1730000000", Models.WhisperModels[0], cancellationToken: CancellationToken.None));
        Assert.Contains("the whisper tool is not set up", exc.Message);
        Assert.Contains("setup wizard", exc.Hint);
    }

    [Fact]
    public async Task ProcessAllNew_ProcessesOnlyTheNewRecordings()
    {
        using var s = new Setup(null, null);
        // the first recording is already local
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var done = await s.Service.ProcessAllNewAsync("ble", null, s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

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
        Assert.Contains("processing 1 recording(s) ...", log);
        Assert.Contains("processing 1730000001 (Plaud Note, BLE) ...", log);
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

        var done = await s.Service.ProcessAllNewAsync("ble", null, s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(2, done);
        var pulled = s.Plaude.Calls
            .Where(c => c.Command.Any(x => x == "pull-one"))
            .Select(c => c.Command[Array.IndexOf(c.Command, "pull-one") + 1])
            .ToList();
        Assert.Equal(ExpectedPullOrder, pulled);
    }

    [Fact]
    public async Task ProcessAllNew_PassesTheInitialPromptToWhisper()
    {
        using var s = new Setup(null, null);
        await s.Service.ProcessAllNewAsync("ble", null, s.Whisper, s.Llama, "This is a team meeting.", cancellationToken: CancellationToken.None);
        var whispers = s.ModelRunner.Commands.Where(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper").ToList();
        Assert.Equal(2, whispers.Count); // the fake device lists two recordings
        foreach (var whisper in whispers)
        {
            Assert.Equal("This is a team meeting.", whisper[Array.IndexOf(whisper, "--prompt") + 1]);
        }
    }

    // -- ProcessItemsAsync ---------------------------------------------------------

    [Theory]
    [InlineData("ble", true)]
    [InlineData("usb", true)]
    [InlineData("cloud", true)]
    [InlineData("local", false)]
    public void WorkItem_NeedsDownloadOnlyForFetchedSources(string source, bool expected)
    {
        Assert.Equal(expected, new RecordingService.WorkItem("x", source).NeedsDownload);
    }

    [Fact]
    public async Task ProcessItemsAsync_MixedSourcesRunTheFullPipeline()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "local-1"), "flac");
        var items = new[]
        {
            new RecordingService.WorkItem("1730000001", "ble"),
            new RecordingService.WorkItem("7f3a9c2e1b4d5f608192", "cloud"),
            new RecordingService.WorkItem("local-1", "local"),
        };

        var done = await s.Service.ProcessItemsAsync(items, s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(3, done);
        // device pull + cloud fetch happened, whisper + llama ran for every item
        var pulls = s.Plaude.Calls.Where(c => c.Command.Any(x => x == "pull-one")).ToList();
        Assert.Single(pulls);
        Assert.Contains("1730000001", pulls[0].Command);
        Assert.Single(s.Cloud.Calls, c => c.Command.Contains("audio"));
        Assert.Equal(3, s.ModelRunner.Commands.Count(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper"));
        Assert.Equal(3, s.ModelRunner.Commands.Count(c => Path.GetFileNameWithoutExtension(c[0]) == "llama"));
        foreach (var id in new[] { "1730000001", "7f3a9c2e1b4d5f608192", "local-1" })
        {
            Assert.True(File.Exists(Plaud.TranscriptPath(s.RecordingsDir, id)));
            Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, id)));
        }

        var log = string.Join('\n', s.Milestones);
        Assert.Contains("processing 3 recording(s) ...", log);
        Assert.Contains("processing 1730000001 (Plaud Note, BLE) ...", log);
        Assert.Contains("processing 7f3a9c2e1b4d5f608192 (Plaud cloud) ...", log);
        Assert.Contains("processing local-1 (this machine) ...", log);
        Assert.Contains("local-1: done", log);
    }

    [Fact]
    public async Task ProcessItemsAsync_UsbSourcePullsOverUsbWithTheMount()
    {
        using var s = new Setup(null, null);

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000001", "usb", "M:")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        var pulls = s.Plaude.Calls.Where(c => c.Command.Any(x => x == "pull-one")).ToList();
        Assert.Single(pulls);
        var cmd = pulls[0].Command;
        Assert.Equal("usb", cmd[Array.IndexOf(cmd, "--backend") + 1]);
        Assert.Equal("M:", cmd[Array.IndexOf(cmd, "--mount") + 1]);
        Assert.Contains("1730000001", cmd);
        Assert.Contains("processing 1730000001 (Plaud Note, USB) ...", string.Join('\n', s.Milestones));
    }

    [Fact]
    public async Task ProcessItemsAsync_LocalSkipsTheDownload()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "local-1"), "flac");

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("local-1", "local")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        Assert.Empty(s.Plaude.Calls);
        Assert.Empty(s.Cloud.Calls);
        Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, "local-1")));
    }

    [Fact]
    public async Task ProcessItemsAsync_LocalSourceFileIsImportedBeforeProcessing()
    {
        using var s = new Setup(null, null);
        var source = Path.Combine(s.BaseDir, "My Talk (2026).mp3");
        File.WriteAllText(source, "MP3");
        var id = RecordingService.SanitizeId("My Talk (2026)");
        var item = new RecordingService.WorkItem(id, "local", SourceFile: source);

        var done = await s.Service.ProcessItemsAsync([item], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        // imported (converted to FLAC next to the other recordings) and processed
        var flac = Path.Combine(s.RecordingsDir, id, id + ".flac");
        Assert.True(File.Exists(flac));
        var ffmpeg = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.Equal(source, ffmpeg[Array.IndexOf(ffmpeg, "-i") + 1]);
        Assert.True(File.Exists(Plaud.TranscriptPath(s.RecordingsDir, id)));
        Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, id)));
        Assert.Contains($"{id}: done", string.Join('\n', s.Milestones));
    }

    [Fact]
    public async Task ProcessItemsAsync_LocalSourceFileReusesAnExistingImport()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Path.Combine(s.RecordingsDir, "talk", "talk.flac"), "flac");
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");
        var item = new RecordingService.WorkItem(RecordingService.SanitizeId("talk"), "local", SourceFile: source);

        var done = await s.Service.ProcessItemsAsync([item], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        // no conversion needed: the existing import is reused
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, "talk")));
    }

    [Fact]
    public async Task ProcessItemsAsync_EmptyListProcessesNothing()
    {
        using var s = new Setup(null, null);
        var done = await s.Service.ProcessItemsAsync([], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);
        Assert.Equal(0, done);
        Assert.Contains("nothing to process", string.Join('\n', s.Milestones));
        Assert.Empty(s.ModelRunner.Commands);
    }

    [Fact]
    public async Task ProcessItemsAsync_FailureStopsTheRun()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "local-1"), "flac");
        // local-2 has no audio: its transcription fails and the run stops there
        var items = new[]
        {
            new RecordingService.WorkItem("local-1", "local"),
            new RecordingService.WorkItem("local-2", "local"),
        };

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ProcessItemsAsync(items, s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.Contains("no audio for local-2", exc.Message);
        Assert.Single(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Contains("local-1: done", string.Join('\n', s.Milestones));
        Assert.DoesNotContain("local-2: done", string.Join('\n', s.Milestones));
    }

    [Theory]
    [InlineData(null, null, true)]               // no environment state, no manifest backend
    [InlineData("cpu", "cpu", true)]             // backends match
    [InlineData("vulkan", "cpu", false)]         // mismatch: the tool is not usable
    [InlineData("no-backend-key", "cpu", true)]  // state without a "backend" property
    public async Task TranscribeAsync_DefaultToolLookup_ChecksTheEnvironmentBackend(
        string? envBackend, string? manifestBackend, bool expectedOk)
    {
        _spareBase = new TempDir();
        var recordings = Path.Combine(_spareBase.Path, "recordings");
        var whisperDir = Path.Combine(_spareBase.Path, "tools", "whisper");
        Directory.CreateDirectory(Path.Combine(whisperDir, "bin"));
        File.WriteAllText(Path.Combine(whisperDir, "bin", "whisper-cli.exe"), "x");
        File.WriteAllText(
            Path.Combine(whisperDir, "manifest.json"),
            manifestBackend is null
                ? """{"tool": "whisper", "version": "b520"}"""
                : """{"tool": "whisper", "version": "b520", "backend": "cpu"}""");
        if (envBackend is not null)
        {
            File.WriteAllText(
                Path.Combine(_spareBase.Path, "environment.json"),
                envBackend == "no-backend-key"
                    ? """{"schema": 1, "tools": {}}"""
                    : "{\"schema\": 1, \"backend\": \"" + envBackend + "\", \"tools\": {}}");
        }

        var commands = new List<string[]>();
        var service = new RecordingService(
            _spareBase.Path,
            recordings,
            seams: new RecordingService.RecordingServiceSeams
            {
                PlaudeCommand = (_, _, _, _) => (Plaud.ExitOk, "[]", ""),
                EnsureModel = (_, _) => Task.FromResult("m"),
                Runner = (cmd, _, _) =>
                {
                    commands.Add(cmd);
                    var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
                    File.WriteAllText(baseName + ".txt", "T");
                    return (0, "");
                },
            });
        WriteRecordingFile(Plaud.AudioPath(recordings, "1730000000"), "wav");

        if (expectedOk is false)
        {
            var exc = await Assert.ThrowsAsync<ProcessingException>(
                () => service.TranscribeAsync("1730000000", Models.WhisperModels[0], cancellationToken: CancellationToken.None));
            Assert.Contains("installed for 'cpu', but 'vulkan' is selected", exc.Message);
            Assert.Equal("re-run the setup wizard", exc.Hint);
            return;
        }

        var transcript = await service.TranscribeAsync("1730000000", Models.WhisperModels[0], cancellationToken: CancellationToken.None);

        Assert.Equal(Plaud.TranscriptPath(recordings, "1730000000"), transcript);
        Assert.Equal(Path.Combine(whisperDir, "bin", "whisper-cli.exe"), commands[0][0]);
    }

    [Fact]
    public async Task ProcessAllNew_NothingNew()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        var done = await s.Service.ProcessAllNewAsync("ble", null, s.Whisper, s.Llama, cancellationToken: CancellationToken.None);
        Assert.Equal(0, done);
        Assert.Contains("no new recordings on the device", string.Join('\n', s.Milestones));
    }

    [Fact]
    public async Task ProcessAllNew_WithoutPlaudeThrows()
    {
        using var s = new Setup(() => null, null);
        await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ProcessAllNewAsync("ble", null, s.Whisper, s.Llama, cancellationToken: CancellationToken.None));
    }

    // -- local file import ---------------------------------------------------------

    [Fact]
    public async Task ImportAsync_MovesFlacFilesAsIs()
    {
        using var s = new Setup(null, null);
        var source = Path.Combine(s.BaseDir, "Q3 review.flac");
        File.WriteAllText(source, "FLACDATA");

        var audio = await s.Service.ImportAsync(source, cancellationToken: CancellationToken.None);

        Assert.Equal(Path.Combine(s.RecordingsDir, "Q3 review", "Q3 review.flac"), audio);
        Assert.Equal("FLACDATA", File.ReadAllText(audio));
        Assert.False(File.Exists(source));
        // already-FLAC files do not touch ffmpeg
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
    }

    [Fact]
    public async Task ImportAsync_ConvertsOtherFormatsAndMovesThemToFlac()
    {
        using var s = new Setup(null, null);
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var audio = await s.Service.ImportAsync(source, cancellationToken: CancellationToken.None);

        Assert.Equal(Path.Combine(s.RecordingsDir, "talk", "talk.flac"), audio);
        Assert.Equal("flac", File.ReadAllText(audio));
        Assert.False(File.Exists(source));
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.Equal("C:\\tools\\ffmpeg.exe", command[0]);
        Assert.Equal(source, command[Array.IndexOf(command, "-i") + 1]);
        Assert.Equal(Path.Combine(s.RecordingsDir, "talk", "talk.flac"), command[^1]);
    }

    [Fact]
    public async Task ImportAsync_ExistingRecordingIsASkip()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Path.Combine(s.RecordingsDir, "talk", "talk.flac"), "flac");
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var audio = await s.Service.ImportAsync(source, cancellationToken: CancellationToken.None);

        Assert.Equal("flac", File.ReadAllText(audio));
        Assert.Empty(s.ModelRunner.Commands);
        Assert.Contains("talk: already imported", string.Join('\n', s.Milestones));
    }

    [Fact]
    public async Task ImportAsync_MissingSourceThrows()
    {
        using var s = new Setup(null, null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ImportAsync("nope.mp3", cancellationToken: CancellationToken.None));
        Assert.Contains("no such file", exc.Message);
    }

    [Fact]
    public async Task ImportAsync_FfmpegFailureSurfaces()
    {
        using var s = new Setup(null, null);
        s.ModelRunner.FfmpegError = "invalid data";
        var source = Path.Combine(s.BaseDir, "bad.mp3");
        File.WriteAllText(source, "MP3");

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ImportAsync(source, cancellationToken: CancellationToken.None));

        Assert.Contains("ffmpeg failed", exc.Message);
        Assert.Contains("invalid data", exc.Message);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(Path.Combine(s.RecordingsDir, "bad", "bad.flac")));
    }

    [Fact]
    public async Task ImportAsync_AutoProvisionsFfmpegWhenMissing()
    {
        using var s = new Setup(null, null);
        s.Service = new RecordingService(
            s.BaseDir,
            s.RecordingsDir,
            milestone: s.Milestones.Add,
            seams: new RecordingService.RecordingServiceSeams
            {
                PlaudeCommand = s.Plaude.Run,
                Runner = s.ModelRunner.Run,
                EnsureModel = (model, _) => Task.FromResult(model.File),
                DownloadFile = s.Download.Run,
                FindPlaudCloud = () => (Setup.CloudNode, Setup.CloudCli),
                CloudCommand = s.Cloud.Run,
                // FindFfmpeg left at the default (the real Provisioner check against s.BaseDir)
                EnsureFfmpeg = () =>
                {
                    var dir = Path.Combine(s.BaseDir, "tools", "ffmpeg", "bin");
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "ffmpeg.exe"), "ffmpeg");
                    File.WriteAllText(
                        Path.Combine(s.BaseDir, "tools", "ffmpeg", "manifest.json"),
                        """{"version": "autobuild"}""");
                    return Task.FromResult(new ToolStatus(Tools.Ffmpeg, true));
                },
            });
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var audio = await s.Service.ImportAsync(source, cancellationToken: CancellationToken.None);

        Assert.Equal(Path.Combine(s.RecordingsDir, "talk", "talk.flac"), audio);
        Assert.Contains("ffmpeg is not installed yet", string.Join('\n', s.Milestones));
        // the conversion ran with the freshly installed binary
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.Equal(Path.Combine(s.BaseDir, "tools", "ffmpeg", "bin", "ffmpeg.exe"), command[0]);
    }

    [Fact]
    public async Task ImportAsync_FfmpegProvisioningFailureThrowsWithHint()
    {
        using var s = new Setup(null, null);
        s.Service = new RecordingService(
            s.BaseDir,
            s.RecordingsDir,
            seams: new RecordingService.RecordingServiceSeams
            {
                PlaudeCommand = s.Plaude.Run,
                Runner = s.ModelRunner.Run,
                // the "provisioning" does not install anything
                EnsureFfmpeg = () => Task.FromResult(new ToolStatus(Tools.Ffmpeg, false)),
            });
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ImportAsync(source, cancellationToken: CancellationToken.None));

        Assert.Contains("ffmpeg could not be installed", exc.Message);
        Assert.NotEmpty(exc.Hint);
    }

    [Fact]
    public async Task ImportAndProcessAsync_ConvertsTranscribesAndSummarizes()
    {
        using var s = new Setup(null, null);
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var id = await s.Service.ImportAndProcessAsync(source, s.Whisper, s.Llama, "This is a team meeting.", cancellationToken: CancellationToken.None);

        Assert.Equal("talk", id);
        Assert.True(File.Exists(Path.Combine(s.RecordingsDir, "talk", "talk.flac")));
        Assert.True(File.Exists(Plaud.TranscriptPath(s.RecordingsDir, "talk")));
        Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, "talk")));
        // all three tools ran, and the prompt reached whisper
        var whisper = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal("This is a team meeting.", whisper[Array.IndexOf(whisper, "--prompt") + 1]);
        Assert.Contains(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.Contains(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Contains("talk: done", string.Join('\n', s.Milestones));
    }

    [Fact]
    public async Task ImportAndProcessAsync_MissingSourceThrowsBeforeAnyProcessing()
    {
        using var s = new Setup(null, null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ImportAndProcessAsync("nope.mp3", s.Whisper, s.Llama, cancellationToken: CancellationToken.None));
        Assert.Contains("no such file", exc.Message);
        Assert.Empty(s.ModelRunner.Commands);
    }

    [Fact]
    public async Task ImportAndProcessAsync_ConversionFailureStopsBeforeTranscription()
    {
        using var s = new Setup(null, null);
        s.ModelRunner.FfmpegError = "invalid data";
        var source = Path.Combine(s.BaseDir, "bad.mp3");
        File.WriteAllText(source, "MP3");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ImportAndProcessAsync(source, s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.Contains("ffmpeg failed", exc.Message);
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
    }

    // -- Plaud cloud -------------------------------------------------------------------

    [Fact]
    public async Task ListCloud_ParsesTheCliTable()
    {
        using var s = new Setup(null, null);
        var files = await s.Service.ListCloud(cancellationToken: CancellationToken.None);
        Assert.Equal(2, files.Count);
        Assert.Equal("7f3a9c2e1b4d5f608192", files[0].Id);
        Assert.Equal("Q3 planning", files[0].Name);
        Assert.Equal(12 * 60_000 + 5_000, files[0].DurationMs);
        Assert.Equal(
            new[] { Setup.CloudNode, Setup.CloudCli, "files", "-p", "1", "-s", "100" },
            s.Cloud.Calls[0].Command);
    }

    [Fact]
    public async Task ListCloud_RunsWithTheCliEnvironment()
    {
        using var s = new Setup(null, null);
        await s.Service.ListCloud(cancellationToken: CancellationToken.None);
        var environment = s.Cloud.Calls[0].Environment!;
        Assert.Equal(Path.Combine(s.BaseDir, "tools", "plaud-cloud", "home"), environment["USERPROFILE"]);
        Assert.Equal("1", environment["PLAUD_TELEMETRY_DISABLED"]);
    }

    [Fact]
    public async Task ListCloud_WithoutTheCloudCliThrowsWithHint()
    {
        using var s = new Setup(null, null);
        s.Service = new RecordingService(
            s.BaseDir, s.RecordingsDir,
            seams: new RecordingService.RecordingServiceSeams
            {
                PlaudeCommand = s.Plaude.Run,
                Runner = s.ModelRunner.Run,
                FindPlaudCloud = () => null,
            });
        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ListCloud(cancellationToken: CancellationToken.None));
        Assert.Contains("Plaud cloud CLI is not set up", exc.Message);
        Assert.Contains("Set up", exc.Hint);
    }

    [Fact]
    public async Task RunCloud_PassesTheCommandAndEnvironmentThrough()
    {
        using var s = new Setup(null, null);
        var (rc, stdout, _) = await s.Service.RunCloudAsync(
            PlaudCloud.LoginCommand(Setup.CloudNode, Setup.CloudCli), PlaudCloud.LoginTimeoutMs, cancellationToken: CancellationToken.None);
        Assert.Equal(PlaudCloud.ExitOk, rc);
        Assert.Contains("Logged in", stdout);
        Assert.Equal(PlaudCloud.LoginTimeoutMs, s.Cloud.Calls[0].TimeoutMs);
        Assert.Equal(
            Path.Combine(s.BaseDir, "tools", "plaud-cloud", "home"),
            s.Cloud.Calls[0].Environment!["USERPROFILE"]);
    }

    [Fact]
    public async Task DownloadCloud_DownloadsTheAudioIntoTheRecordingSubdirectory()
    {
        using var s = new Setup(null, null);
        var audio = await s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cancellationToken: CancellationToken.None);
        Assert.Equal(
            Path.Combine(s.RecordingsDir, "7f3a9c2e1b4d5f608192", "7f3a9c2e1b4d5f608192.flac"),
            audio);
        Assert.Equal(
            PlaudCloud.AudioUrlCommand(Setup.CloudNode, Setup.CloudCli, "7f3a9c2e1b4d5f608192"),
            s.Cloud.Calls[0].Command);
        Assert.Single(s.Download.Urls);
        Assert.StartsWith("https://plaud.test/files/7f3a9c2e1b4d5f608192.flac", s.Download.Urls[0].AbsoluteUri);
    }

    [Fact]
    public async Task DownloadCloud_UsesTheSniffedExtension()
    {
        using var s = new Setup(null, null);
        // the URL says .flac, the bytes say WAV
        s.Download.Bytes = [0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0];
        var audio = await s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cancellationToken: CancellationToken.None);
        Assert.EndsWith(".wav", audio);
    }

    [Fact]
    public async Task DownloadCloud_UnknownBytesFallBackToTheUrlExtension()
    {
        using var s = new Setup(null, null);
        s.Download.Bytes = [0x01, 0x02, 0x03, 0x04];
        var audio = await s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cancellationToken: CancellationToken.None);
        Assert.EndsWith(".flac", audio);
    }

    [Fact]
    public async Task DownloadCloud_ExistingAudioIsASkip()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(
            Path.Combine(Plaud.RecordingDir(s.RecordingsDir, "7f3a9c2e1b4d5f608192"), "7f3a9c2e1b4d5f608192.flac"),
            "flac");
        var audio = await s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cancellationToken: CancellationToken.None);
        Assert.Empty(s.Cloud.Calls);
        Assert.Empty(s.Download.Urls);
        Assert.Contains("already downloaded", string.Join('\n', s.Milestones));
    }

    [Fact]
    public async Task DownloadCloud_AuthFailureSurfacesTheHint()
    {
        using var s = new Setup(null, null);
        s.Cloud.Exit = PlaudCloud.ExitAuthFailed;
        var exc = await Assert.ThrowsAsync<PlaudException>(() => s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cancellationToken: CancellationToken.None));
        Assert.Contains("login is missing", exc.Message);
    }

    [Fact]
    public async Task DownloadCloud_DownloadFailureThrowsWithHintAndCleansUp()
    {
        using var s = new Setup(null, null);
        s.Download.Failure = new HttpRequestException("offline");
        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cancellationToken: CancellationToken.None));
        Assert.Contains("the cloud download failed", exc.Message);
        Assert.Contains("24 hours", exc.Hint);
        var dir = Plaud.RecordingDir(s.RecordingsDir, "7f3a9c2e1b4d5f608192");
        Assert.Empty(Directory.EnumerateFiles(dir));
    }

    [Fact]
    public async Task ProcessCloud_DownloadsTranscribesAndSummarizes()
    {
        using var s = new Setup(null, null);
        await s.Service.ProcessCloudAsync("7f3a9c2e1b4d5f608192", s.Whisper, s.Llama, cancellationToken: CancellationToken.None);
        Assert.True(File.Exists(Plaud.TranscriptPath(s.RecordingsDir, "7f3a9c2e1b4d5f608192")));
        Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, "7f3a9c2e1b4d5f608192")));
        var log = string.Join('\n', s.Milestones);
        Assert.Contains("processing 7f3a9c2e1b4d5f608192 (Plaud cloud)", log);
        Assert.Contains("7f3a9c2e1b4d5f608192: done", log);
    }

    [Fact]
    public async Task ProcessCloud_PassesTheInitialPromptToWhisper()
    {
        using var s = new Setup(null, null);
        await s.Service.ProcessCloudAsync("7f3a9c2e1b4d5f608192", s.Whisper, s.Llama, "This is a phone call.", cancellationToken: CancellationToken.None);
        var whisper = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal("This is a phone call.", whisper[Array.IndexOf(whisper, "--prompt") + 1]);
    }

    // -- progress ------------------------------------------------------------------------

    [Fact]
    public async Task TranscribeAsync_ReportsWhisperProgressToTheCallback()
    {
        var seen = new List<double?>();
        var streamingCommands = new List<string[]>();
        using var s = new Setup(null, null, progress: seen.Add, streaming: (cmd, _, _, line, _) =>
        {
            streamingCommands.Add(cmd);
            line!("read_audio_data: reading audio data ...");
            line!("whisper_print_progress_callback: progress =  35%");
            line!("whisper_print_progress_callback: progress = 100%");
            var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
            File.WriteAllText(baseName + ".txt", "TRANSCRIPT");
            return (0, "", "");
        });
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");

        await s.Service.TranscribeAsync("1730000001", s.Whisper, cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null, 35, 100 }, seen);
        Assert.Single(streamingCommands);
        Assert.Equal("--print-progress", streamingCommands[0][^1]);
        Assert.Empty(s.ModelRunner.Commands); // the plain runner never saw whisper
    }

    [Fact]
    public async Task SummarizeAsync_ReportsAnIndeterminateProgress()
    {
        var seen = new List<double?>();
        using var s = new Setup(null, null, progress: seen.Add);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000001"), "text");

        await s.Service.SummarizeAsync("1730000001", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null }, seen);
    }

    [Fact]
    public async Task DownloadAsync_ReportsAnIndeterminateProgress()
    {
        var seen = new List<double?>();
        using var s = new Setup(null, null, progress: seen.Add);

        await s.Service.DownloadAsync("1730000001", "ble", null, cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null }, seen);
    }

    [Fact]
    public async Task DownloadCloudAsync_ReportsAnIndeterminateProgress()
    {
        var seen = new List<double?>();
        using var s = new Setup(null, null, progress: seen.Add);

        await s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null }, seen);
    }

    [Fact]
    public async Task DownloadCloudAsync_ReportsDownloadProgressOnlyOnIntegerChange()
    {
        var seen = new List<double?>();
        using var s = new Setup(null, null, progress: seen.Add);
        s.Download.ProgressReports.Add((50, 100));
        s.Download.ProgressReports.Add((50, 100)); // same integer percent → deduped
        s.Download.ProgressReports.Add((100, 100));

        await s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null, 50, 100 }, seen);
    }

    [Fact]
    public async Task DownloadCloudAsync_ReportsNullWhenTheTotalBecomesUnknown()
    {
        var seen = new List<double?>();
        using var s = new Setup(null, null, progress: seen.Add);
        s.Download.ProgressReports.Add((50, 100));
        s.Download.ProgressReports.Add((10, null)); // total unknown → null
        s.Download.ProgressReports.Add((10, null)); // still null → deduped

        await s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null, 50, null }, seen);
    }

    [Fact]
    public async Task ImportAsync_ReportsAnIndeterminateProgress()
    {
        var seen = new List<double?>();
        using var s = new Setup(null, null, progress: seen.Add);
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        await s.Service.ImportAsync(source, cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null }, seen);
    }

    [Fact]
    public async Task TranscribeAsync_LogsWhisperLinesWithTheToolPrefix()
    {
        var logLines = new List<string>();
        using var s = new Setup(
            null, null,
            streaming: (cmd, _, _, line, _) =>
            {
                line!("read_audio_data: reading audio data ...");
                line!("whisper_print_progress_callback: progress =  42%");
                var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
                File.WriteAllText(baseName + ".txt", "TRANSCRIPT");
                return (0, "", "");
            },
            logLine: logLines.Add);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");

        await s.Service.TranscribeAsync("1730000001", s.Whisper, cancellationToken: CancellationToken.None);

        Assert.Collection(
            logLines,
            line => Assert.Equal("[whisper] read_audio_data: reading audio data ...", line),
            line => Assert.Equal("[whisper] whisper_print_progress_callback: progress =  42%", line));
        Assert.Empty(s.ModelRunner.Commands); // whisper went through the streaming seam
    }

    [Fact]
    public async Task SummarizeAsync_LogsLlamaLinesWithTheToolPrefix()
    {
        var logLines = new List<string>();
        using var s = new Setup(
            null, null,
            logLine: logLines.Add,
            lineStreaming: (_, _, onStdoutLine, onStderrLine, _) =>
            {
                onStdoutLine!("generated summary line");
                onStderrLine!("llama banner line");
                return (0, LlamaStdout, "llama banner line");
            });
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000001"), "TRANSCRIPT");

        var summary = await s.Service.SummarizeAsync("1730000001", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Plaud.SummaryPath(s.RecordingsDir, "1730000001"), summary);
        Assert.Collection(
            logLines,
            line => Assert.Equal("[llama] generated summary line", line),
            line => Assert.Equal("[llama] llama banner line", line));
    }

    [Fact]
    public async Task ImportAsync_LogsFfmpegLinesWithTheToolPrefix()
    {
        var logLines = new List<string>();
        using var s = new Setup(
            null, null,
            logLine: logLines.Add,
            lineStreaming: (cmd, _, onStdoutLine, onStderrLine, _) =>
            {
                onStderrLine!("Stream #0:0 -> #0:0 (pcm_s16le (native) -> flac (native))");
                File.WriteAllText(cmd[^1], "flac");
                return (0, "", "Stream #0:0 -> #0:0 (pcm_s16le (native) -> flac (native))");
            });
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        await s.Service.ImportAsync(source, cancellationToken: CancellationToken.None);

        Assert.Collection(
            logLines,
            line => Assert.Equal("[ffmpeg] Stream #0:0 -> #0:0 (pcm_s16le (native) -> flac (native))", line));
    }

    [Fact]
    public async Task TranscribeAsync_SkipsWhenTheTranscriptAlreadyExists()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var transcript = await s.Service.TranscribeAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None);

        Assert.Equal(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), transcript);
        Assert.Empty(s.ModelRunner.Commands);
        Assert.Contains("1730000000: transcript already exists", s.Milestones);
    }

    [Fact]
    public async Task SummarizeAsync_SkipsWhenTheSummaryAlreadyExists()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(Plaud.SummaryPath(s.RecordingsDir, "1730000000"), "SUMMARY");

        var summary = await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Plaud.SummaryPath(s.RecordingsDir, "1730000000"), summary);
        Assert.Empty(s.ModelRunner.Commands);
        Assert.Contains("1730000000: summary already exists", s.Milestones);
    }

    [Fact]
    public async Task TranscribeAsync_AnEmptyTranscriptIsNotASkip()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "");

        var transcript = await s.Service.TranscribeAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None);

        Assert.Equal(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), transcript);
        Assert.Single(s.ModelRunner.Commands); // a leftover of an interrupted run is redone
        Assert.Equal("TRANSCRIPT", File.ReadAllText(transcript));
    }

    [Fact]
    public async Task SummarizeAsync_AnEmptySummaryIsNotASkip()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(Plaud.SummaryPath(s.RecordingsDir, "1730000000"), "");

        var summary = await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Plaud.SummaryPath(s.RecordingsDir, "1730000000"), summary);
        Assert.Single(s.ModelRunner.Commands);
        Assert.Equal("SUMMARY TEXT\n", File.ReadAllText(summary));
    }

    [Fact]
    public async Task ProcessItemsAsync_SkipsExistingTranscriptAndSummary()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(Plaud.SummaryPath(s.RecordingsDir, "1730000000"), "SUMMARY");

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        Assert.Empty(s.ModelRunner.Commands);
        Assert.Contains("1730000000: transcript already exists", s.Milestones);
        Assert.Contains("1730000000: summary already exists", s.Milestones);
    }

    // -- speaker attribution --------------------------------------------------------------

    private const string AttributedTranscript = "Speaker 1: Hallo\nSpeaker 2: Welt\n";

    /// <summary>The whisper TSV next to a transcript (the per-line times).</summary>
    private static string TsvPath(string recordingsDir, string id) =>
        Path.ChangeExtension(Plaud.TranscriptPath(recordingsDir, id), null) + ".tsv";

    [Fact]
    public async Task AttributeSpeakersAsync_WithoutATranscriptThrows()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None));

        Assert.Equal("transcribe the recording first", exc.Hint);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_WithoutATokenThrows()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None));

        Assert.Equal("no Hugging Face token for the speaker attribution", exc.Message);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_WithoutAudioThrows()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None));

        Assert.Equal("download the recording first", exc.Hint);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_RerunsWhisperWhenTheTsvIsMissing()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, "a prompt", "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Equal("C:\\tools\\whisper.exe", s.ModelRunner.Commands[0][0]); // the re-transcription
        Assert.Contains(s.ModelRunner.Commands[1], c => c.EndsWith("diarize.py", StringComparison.Ordinal)); // then the driver
        Assert.Equal("--prompt", s.ModelRunner.Commands[0][^2]); // the prompt carries over
        Assert.Contains("1730000000: the transcript predates the timing output - re-transcribing ...", s.Milestones);
        Assert.Contains("1730000000: speakers attributed", s.Milestones);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_RerunsWhisperWhenTheTsvHasNoLines()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), "start\tend\tspeaker\ttext\n"); // header only

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Equal("C:\\tools\\whisper.exe", s.ModelRunner.Commands[0][0]); // the re-transcription
        Assert.Contains(s.ModelRunner.Commands[1], c => c.EndsWith("diarize.py", StringComparison.Ordinal)); // then the driver
    }

    [Fact]
    public async Task AttributeSpeakersAsync_AReTranscriptionWithALogLineStreams()
    {
        var logLines = new List<string>();
        using var s = new Setup(null, null, streaming: (cmd, _, _, line, _) =>
        {
            line!("whisper_print_progress_callback: progress = 100%");
            var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
            File.WriteAllText(baseName + ".txt", "TRANSCRIPT");
            File.WriteAllText(baseName + ".tsv", FakeModels.DefaultTsv);
            return (0, "", "");
        }, logLine: logLines.Add);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Contains("[whisper] whisper_print_progress_callback: progress = 100%", logLines);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_UsesTheExistingTsv()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Single(s.ModelRunner.Commands); // the driver only, no whisper
        Assert.Equal("C:\\pyannote\\python.exe", s.ModelRunner.Commands[0][0]);
        Assert.Equal("cpu", s.ModelRunner.PyannoteEnvironment!["PYANNOTE_DEVICE"]);
    }

    [Theory]
    [InlineData("cuda", true, false, false)]
    [InlineData("directml", false, true, false)]
    [InlineData("directml", false, false, true)]
    public async Task AttributeSpeakersAsync_UsesTheSelectedGpu(
        string expected, bool nvidia, bool amd, bool intel)
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        var system = new SystemInfo(
            "windows", "x86_64", 8, 0, nvidia ? [new Gpu("NVIDIA")] : [],
            IntelGpu: intel ? "Intel Arc" : null,
            AmdGpu: amd ? "AMD Radeon RX 7900 XTX" : null);

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", AttributeSpeakers: true)],
            s.Whisper, s.Llama, attributeSpeakers: true, hfToken: "hf_1", system: system,
            cancellationToken: CancellationToken.None);

        Assert.Equal(expected, s.ModelRunner.PyannoteEnvironment!["PYANNOTE_DEVICE"]);
        Assert.DoesNotContain("PYANNOTE_MODEL_ID", s.ModelRunner.PyannoteEnvironment.Keys);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_WithVadEnsuresTheVadModel()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        var transcript = await s.Service.AttributeSpeakersAsync(
            "1730000000", s.Whisper, null, "hf_1", vad: new VadSettings(), cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Single(s.ModelRunner.Commands); // the TSV is present: the driver only, no whisper
    }

    [Fact]
    public async Task AttributeSpeakersAsync_UsesTheExistingDiarization()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Empty(s.ModelRunner.Commands); // the relabeling needs no model at all
        Assert.Contains("1730000000: diarization already present - relabeling the transcript ...", s.Milestones);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_AppliesTheSavedSpeakerNames()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);
        PlaudState.SaveFileSettings("1730000000", new FileSettings()
        {
            Speakers = new Dictionary<string, string>
            {
                ["SPEAKER_00"] = "Anna",
                ["SPEAKER_01"] = "Ben",
            },
        }, s.BaseDir);

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal("Anna: Hallo\nBen: Welt\n", File.ReadAllText(transcript));
        Assert.Empty(s.ModelRunner.Commands);
    }

    [Fact]
    public void SpeakerNames_ReturnsTheSavedNamesOrNull()
    {
        using var s = new Setup(null, null);
        Assert.Null(s.Service.SpeakerNames("1730000000"));
        PlaudState.SaveFileSettings("1730000000", new FileSettings()
        {
            Speakers = new Dictionary<string, string> { ["SPEAKER_00"] = "Anna" },
        }, s.BaseDir);
        Assert.Equal("Anna", s.Service.SpeakerNames("1730000000")!["SPEAKER_00"]);
    }

    [Fact]
    public void SpeakerProfiles_ReturnsTheProfilesOfAnAttributedRecording()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);

        var profiles = s.Service.SpeakerProfiles("1730000000");

        Assert.Equal(["SPEAKER_00", "SPEAKER_01"], profiles.Select(p => p.SpeakerId).ToArray());
        Assert.Equal(["Speaker 1", "Speaker 2"], profiles.Select(p => p.Label).ToArray());
        Assert.Equal(2.0, profiles[0].TotalSeconds);
        Assert.Equal(["Hallo"], profiles[0].SampleLines);
        Assert.Equal(["Welt"], profiles[1].SampleLines);
    }

    [Fact]
    public void SpeakerProfiles_EmptyWithoutSidecars()
    {
        using var s = new Setup(null, null);
        Assert.Empty(s.Service.SpeakerProfiles("1730000000"));
    }

    [Fact]
    public void RelabelSpeakers_RewritesTheTranscriptWithTheSavedNames()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "Speaker 1: Hallo\nSpeaker 2: Welt\n");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);
        PlaudState.SaveFileSettings("1730000000", new FileSettings()
        {
            Speakers = new Dictionary<string, string> { ["SPEAKER_00"] = "Anna" },
        }, s.BaseDir);

        var transcript = s.Service.RelabelSpeakers("1730000000");

        Assert.Equal("Anna: Hallo\nSpeaker 2: Welt\n", File.ReadAllText(transcript));
        Assert.Empty(s.ModelRunner.Commands); // no model involved
    }

    [Fact]
    public void RelabelSpeakers_WithoutSidecarsThrows()
    {
        using var s = new Setup(null, null);
        var exc = Assert.Throws<ProcessingException>(() => s.Service.RelabelSpeakers("1730000000"));
        Assert.Equal("run the transcription with speaker attribution first", exc.Hint);
    }

    [Theory]
    [InlineData("cpu", Diarization.ModelId)]
    [InlineData("directml", Diarization.ModelId)]
    public async Task AttributeSpeakersAsync_AFailedDriverRunThrowsWithTheTokenHint(string device, string model)
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        s.ModelRunner.PyannoteError = "401 Unauthorized: token rejected";
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.AttributeSpeakersAsync(
                "1730000000", s.Whisper, null, "hf_1", pyannoteDevice: device,
                cancellationToken: CancellationToken.None));

        Assert.Contains("401 Unauthorized", exc.Message);
        Assert.Contains(model, exc.Hint);
        Assert.DoesNotContain("pyannote/segmentation-3.0", exc.Hint);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_DefaultLookupChecksTheDeviceAndProvisions()
    {
        using var dir = new TempDir();
        var models = new FakeModels();
        void InstallPyannote()
        {
            var toolDir = Path.Combine(dir.Path, "tools", "pyannote");
            Directory.CreateDirectory(Path.Combine(toolDir, "venv", "Scripts"));
            File.WriteAllText(Path.Combine(toolDir, "venv", "Scripts", "python.exe"), "python");
            File.WriteAllText(Path.Combine(toolDir, "diarize.py"), "script");
            File.WriteAllText(
                Path.Combine(toolDir, "manifest.json"),
                $$"""{"version": "{{PyannoteToolchain.PyannoteVersion}}", "engine": "{{PyannoteToolchain.Engine}}", "python": "{{PyannoteToolchain.ModernPythonVersion}}"}""");
        }

        var service = new RecordingService(dir.Path, dir.Path, seams: new RecordingService.RecordingServiceSeams
        {
            Runner = models.Run,
            EnsurePyannote = device =>
            {
                Assert.Equal("cpu", device);
                InstallPyannote();
                return Task.FromResult(new ToolStatus(Tools.Pyannote, true));
            },
        });
        var audio = Plaud.AudioPath(dir.Path, "1730000000");
        WriteRecordingFile(audio, "wav");
        WriteRecordingFile(Plaud.TranscriptPath(dir.Path, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(dir.Path, "1730000000"), models.WhisperTsv);

        var transcript = await service.AttributeSpeakersAsync(
            "1730000000", Models.WhisperModels[0], null, "hf", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
    }

    [Fact]
    public async Task AttributeSpeakersAsync_ProvisionsTheToolchainWhenMissing()
    {
        using var s = new Setup(null, null, progress: _ => { });
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Contains(s.Milestones, m => m.StartsWith("pyannote is not installed yet - setting it up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AttributeSpeakersAsync_AFailedProvisioningThrows()
    {
        using var s = new Setup(null, null);
        s.PyannoteEnsureFails = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None));

        Assert.Equal("pyannote could not be installed", exc.Message);
    }

    [Fact]
    public async Task ProcessItemsAsync_AttributesSpeakersWhenEnabled()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama,
            attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        Assert.Equal(AttributedTranscript, File.ReadAllText(Plaud.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task ProcessItemsAsync_NamesSpeakersBeforeCorrectionAndSummary()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var named = new List<string>();

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem(
                "1730000000", "local",
                Spelling: new RecordingService.SpellingSettings(s.Llama, null))],
            s.Whisper, s.Llama,
            attributeSpeakers: true, hfToken: "hf_1",
            nameSpeakers: async (id, cancellationToken) =>
            {
                named.Add(id);
                Assert.Equal(AttributedTranscript, File.ReadAllText(Plaud.TranscriptPath(s.RecordingsDir, id)));
                Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
                File.WriteAllText(Plaud.TranscriptPath(s.RecordingsDir, id), "NAMED TRANSCRIPT");
                await Task.Yield();
            }, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        Assert.Equal("1730000000", Assert.Single(named));
        Assert.Equal(2, s.ModelRunner.Prompts.Count);
        Assert.Contains("NAMED TRANSCRIPT", s.ModelRunner.Prompts[0]);
        Assert.Contains("CORRECTED TEXT", s.ModelRunner.Prompts[1]);
        Assert.Contains("1730000000: assign speaker names", s.Milestones);
    }

    [Fact]
    public async Task ProcessItemsAsync_DoesNotAttributeByDefault()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        Assert.Equal("TRANSCRIPT", File.ReadAllText(Plaud.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.DoesNotContain(s.ModelRunner.Commands, c => c.Contains("diarize.py"));
    }

    [Fact]
    public async Task ProcessItemsAsync_UsesThePerItemLanguage()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Language: "de")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        var whisperCommand = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal("de", whisperCommand[Array.IndexOf(whisperCommand, "-l") + 1]);
    }

    [Fact]
    public async Task ProcessItemsAsync_WithoutALanguageUsesAuto()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        var whisperCommand = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal("auto", whisperCommand[Array.IndexOf(whisperCommand, "-l") + 1]);
    }

    [Fact]
    public async Task ProcessItemsAsync_PassesThePerItemVadSettings()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem(
                "1730000000", "local",
                Vad: new VadSettings(0.75, 300, 700, 400, 0.35))],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        var whisperCommand = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Contains("--vad", whisperCommand);
        Assert.Equal("0.75", whisperCommand[Array.IndexOf(whisperCommand, "--vad-threshold") + 1]);
        Assert.Equal("300", whisperCommand[Array.IndexOf(whisperCommand, "--vad-min-speech-duration-ms") + 1]);
        Assert.Equal("700", whisperCommand[Array.IndexOf(whisperCommand, "--vad-min-silence-duration-ms") + 1]);
        Assert.Equal("400", whisperCommand[Array.IndexOf(whisperCommand, "--vad-speech-pad-ms") + 1]);
        Assert.Equal("0.35", whisperCommand[Array.IndexOf(whisperCommand, "--vad-samples-overlap") + 1]);
        // the VAD model goes through the model store (the fake ensureModel returns model.File)
        Assert.Equal("ggml-silero-v6.2.0.bin", whisperCommand[Array.IndexOf(whisperCommand, "--vad-model") + 1]);
    }

    [Fact]
    public async Task ProcessItemsAsync_WithoutVadLeavesTheFlagsOut()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        var whisperCommand = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.DoesNotContain("--vad", whisperCommand);
        Assert.DoesNotContain("--vad-model", whisperCommand);
    }

    [Fact]
    public async Task ProcessItemsAsync_NonEnglishItemSummarizesWithTheMultilingualModel()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var system = new SystemInfo("windows", "x86_64", 8, 16L * 1024 * 1024 * 1024, []);

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Language: "de")],
            s.Whisper, s.Llama, system: system, cancellationToken: CancellationToken.None);

        // 16 GiB RAM -> the biggest Qwen3 that fits (8B); s.Llama is the English-centric default
        var llamaCommand = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Contains("Qwen3-8B-Q4_K_M.gguf", llamaCommand);
    }

    [Fact]
    public async Task ProcessItemsAsync_EnglishAndAutoItemsKeepTheRunWideLlama()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000002"), "wav");
        var system = new SystemInfo("windows", "x86_64", 8, 16L * 1024 * 1024 * 1024, []);

        await s.Service.ProcessItemsAsync(
            [
                new RecordingService.WorkItem("1730000001", "local", Language: "en"),
                new RecordingService.WorkItem("1730000002", "local"),
            ],
            s.Whisper, s.Llama, system: system, cancellationToken: CancellationToken.None);

        foreach (var llamaCommand in s.ModelRunner.Commands.Where(c => Path.GetFileNameWithoutExtension(c[0]) == "llama"))
        {
            Assert.Contains(s.Llama.File, llamaCommand);
        }
    }

    [Fact]
    public async Task ProcessItemsAsync_PerItemModelOverridesApplyToThatItemOnly()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000002"), "wav");
        var itemWhisper = Models.Resolve("whisper", "ggml-small.bin");
        var itemLlama = Models.Resolve("llama", "Qwen3-8B-Q4_K_M.gguf");

        await s.Service.ProcessItemsAsync(
            [
                new RecordingService.WorkItem(
                    "1730000001", "local", WhisperModel: itemWhisper, LlamaModel: itemLlama),
                new RecordingService.WorkItem("1730000002", "local"),
            ],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        var whisperCommands = s.ModelRunner.Commands
            .Where(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper").ToList();
        Assert.Contains(itemWhisper.File, whisperCommands[0]); // the item model
        Assert.Contains(s.Whisper.File, whisperCommands[1]); // the run-wide model

        var llamaCommands = s.ModelRunner.Commands
            .Where(c => Path.GetFileNameWithoutExtension(c[0]) == "llama").ToList();
        Assert.Contains(itemLlama.File, llamaCommands[0]); // the item model
        Assert.Contains(s.Llama.File, llamaCommands[1]); // the run-wide model
    }

    [Fact]
    public async Task ProcessItemsAsync_PerItemPromptsAreExplicit()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000002"), "wav");

        await s.Service.ProcessItemsAsync(
            [
                // the profile has no hint: an explicit empty prompt, the
                // run-wide prompt must NOT leak in
                new RecordingService.WorkItem("1730000001", "local", InitialPrompt: ""),
                // the profile's own hint
                new RecordingService.WorkItem(
                    "1730000002", "local", InitialPrompt: "Frequently used terms: Osteochondrom.",
                    SummaryPrompt: "Summarize only the decisions."),
            ],
            s.Whisper, s.Llama, initialPrompt: "This is a recording of a doctor appointment. ", cancellationToken: CancellationToken.None);

        var whisperCommands = s.ModelRunner.Commands
            .Where(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper").ToList();
        Assert.DoesNotContain("--prompt", whisperCommands[0]); // explicit no-hint
        var prompt = whisperCommands[1][Array.IndexOf(whisperCommands[1], "--prompt") + 1];
        Assert.Equal("Frequently used terms: Osteochondrom.", prompt);
        Assert.Contains(Summarizer.DefaultPrompt, s.ModelRunner.Prompts[0]);
        Assert.Contains("Summarize only the decisions.", s.ModelRunner.Prompts[1]);
        Assert.DoesNotContain(Summarizer.DefaultPrompt, s.ModelRunner.Prompts[1]);
    }

    [Fact]
    public async Task ProcessItemsAsync_PerItemAttributionOverridesTheRunWideFlag()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000002"), "wav");

        // the run says no, the item says yes -> attribute
        await s.Service.ProcessItemsAsync(
            [
                new RecordingService.WorkItem("1730000001", "local", AttributeSpeakers: true),
                new RecordingService.WorkItem("1730000002", "local", AttributeSpeakers: false),
            ],
            s.Whisper, s.Llama, attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(Plaud.TranscriptPath(s.RecordingsDir, "1730000001")));
        Assert.Equal("TRANSCRIPT", File.ReadAllText(Plaud.TranscriptPath(s.RecordingsDir, "1730000002")));
        var diarizations = s.ModelRunner.Commands
            .Where(c => c.Any(x => x.EndsWith("diarize.py", StringComparison.Ordinal))).ToList();
        Assert.Single(diarizations);
    }

    [Fact]
    public async Task ProcessItemsAsync_EnhancesOnlyTheItemsThatAskAndTranscribesTheEnhancedCopy()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000002"), "wav");

        var done = await s.Service.ProcessItemsAsync(
            [
                new RecordingService.WorkItem("1730000001", "local", AudioEnhance: true),
                new RecordingService.WorkItem("1730000002", "local"),
            ],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(2, done);
        var enhanced = Plaud.EnhancedAudioPath(s.RecordingsDir, "1730000001");
        Assert.True(File.Exists(enhanced));
        Assert.False(File.Exists(Plaud.EnhancedAudioPath(s.RecordingsDir, "1730000002")));
        var enhance = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        var whisperCommands = s.ModelRunner.Commands
            .Where(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper").ToList();
        Assert.Equal(enhanced, whisperCommands[0][Array.IndexOf(whisperCommands[0], "-f") + 1]);
        Assert.Equal(Plaud.AudioPath(s.RecordingsDir, "1730000002"),
            whisperCommands[1][Array.IndexOf(whisperCommands[1], "-f") + 1]); // the original
        // the enhancement ran before the transcription
        Assert.True(s.ModelRunner.Commands.IndexOf(enhance)
            < s.ModelRunner.Commands.IndexOf(whisperCommands[0]));
    }

    [Fact]
    public async Task ProcessItemsAsync_AttributionRunsOnTheEnhancedAudio()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem(
                "1730000000", "local", AttributeSpeakers: true, AudioEnhance: true)],
            s.Whisper, s.Llama, attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        var pyannote = s.ModelRunner.Commands.Single(
            c => c.Any(x => x.EndsWith("diarize.py", StringComparison.Ordinal)));
        Assert.Contains(Plaud.EnhancedAudioPath(s.RecordingsDir, "1730000000"), pyannote);
    }

    [Fact]
    public async Task ProcessItemsAsync_CorrectsTheSpellingBetweenAttributionAndSummary()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem(
                "1730000000", "local", AttributeSpeakers: true,
                Spelling: new RecordingService.SpellingSettings(s.Llama, "Osteochondrom"))],
            s.Whisper, s.Llama, attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        // the step order: whisper, attribution, correction, summary
        var whisper = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        var pyannote = s.ModelRunner.Commands
            .Single(c => c.Any(x => x.EndsWith("diarize.py", StringComparison.Ordinal)));
        var llamaCommands = s.ModelRunner.Commands
            .Where(c => Path.GetFileNameWithoutExtension(c[0]) == "llama").ToList();
        Assert.Equal(2, llamaCommands.Count);
        Assert.True(s.ModelRunner.Commands.IndexOf(whisper)
            < s.ModelRunner.Commands.IndexOf(pyannote));
        Assert.True(s.ModelRunner.Commands.IndexOf(pyannote)
            < s.ModelRunner.Commands.IndexOf(llamaCommands[0]));
        Assert.True(s.ModelRunner.Commands.IndexOf(llamaCommands[0])
            < s.ModelRunner.Commands.IndexOf(llamaCommands[1]));

        // the correction worked on the (attributed) transcript and kept the
        // dictionary's terms; the summary got the corrected transcript
        var correctionPrompt = s.ModelRunner.Prompts[0];
        var summaryPrompt = s.ModelRunner.Prompts[1];
        Assert.Contains("Speaker 1:", correctionPrompt);
        Assert.Contains("exactly this spelling: Osteochondrom", correctionPrompt);
        Assert.Contains("CORRECTED TEXT", summaryPrompt);
        Assert.Equal("CORRECTED TEXT\n",
            File.ReadAllText(Plaud.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.Contains("1730000000: transcript corrected", s.Milestones);
    }

    [Fact]
    public async Task ProcessItemsAsync_WithoutSpellingRunsNoCorrection()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        // only the summary ran llama
        Assert.Single(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.DoesNotContain(s.ModelRunner.Prompts, p => p.Contains("Correct the spelling", StringComparison.Ordinal));
        Assert.False(File.Exists(Plaud.RawTranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task ProcessItemsAsync_CorrectionUsesTheItemModelAndTheSummaryTheRunModel()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var correctionModel = Models.Resolve("llama", "Qwen3-8B-Q4_K_M.gguf");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem(
                "1730000000", "local",
                Spelling: new RecordingService.SpellingSettings(correctionModel, null))],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        var llamaCommands = s.ModelRunner.Commands
            .Where(c => Path.GetFileNameWithoutExtension(c[0]) == "llama").ToList();
        Assert.Equal(2, llamaCommands.Count);
        Assert.Equal(correctionModel.File, llamaCommands[0][Array.IndexOf(llamaCommands[0], "-m") + 1]);
        Assert.Equal(s.Llama.File, llamaCommands[1][Array.IndexOf(llamaCommands[1], "-m") + 1]);
    }

    [Fact]
    public async Task ProcessItemsAsync_EnhanceFailureStopsTheRun()
    {
        using var s = new Setup(null, null);
        s.ModelRunner.FfmpegError = "invalid data";
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ProcessItemsAsync(
                [new RecordingService.WorkItem("1730000000", "local", AudioEnhance: true)],
                s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.Contains("ffmpeg failed", exc.Message);
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
    }

    [Fact]
    public async Task ProcessCloudAsync_AttributesSpeakersWhenEnabled()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        var id = "7f3a9c2e1b4d5f608192";

        await s.Service.ProcessCloudAsync(id, s.Whisper, s.Llama, attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(Plaud.TranscriptPath(s.RecordingsDir, id)));
        Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, id)));
    }

    [Fact]
    public async Task ImportAndProcessAsync_AttributesSpeakersWhenEnabled()
    {
        using var s = new Setup(null, null);
        s.PyannoteInstalled = true;
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var id = await s.Service.ImportAndProcessAsync(source, s.Whisper, s.Llama,
            attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal("talk", id);
        Assert.Equal(AttributedTranscript, File.ReadAllText(Plaud.TranscriptPath(s.RecordingsDir, id)));
        Assert.True(File.Exists(Plaud.SummaryPath(s.RecordingsDir, id)));
    }

    [Fact]
    public async Task ProcessCloudAsync_EnhancesTheAudioWhenRequested()
    {
        using var s = new Setup(null, null);
        var id = "7f3a9c2e1b4d5f608192";
        var enhanced = Plaud.EnhancedAudioPath(s.RecordingsDir, id);

        await s.Service.ProcessCloudAsync(id, s.Whisper, s.Llama, audioEnhance: true, cancellationToken: CancellationToken.None);

        Assert.True(File.Exists(enhanced));
        var whisper = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal(enhanced, whisper[Array.IndexOf(whisper, "-f") + 1]);
    }

    [Fact]
    public async Task ImportAndProcessAsync_EnhancesTheAudioWhenRequested()
    {
        using var s = new Setup(null, null);
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var id = await s.Service.ImportAndProcessAsync(source, s.Whisper, s.Llama, audioEnhance: true, cancellationToken: CancellationToken.None);

        var enhanced = Plaud.EnhancedAudioPath(s.RecordingsDir, id);
        Assert.True(File.Exists(enhanced));
        var whisper = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal(enhanced, whisper[Array.IndexOf(whisper, "-f") + 1]);
    }

    // -- id / url / magic-byte helpers ---------------------------------------------------

    [Theory]
    [InlineData("Q3 review", "Q3 review")]
    [InlineData("a/b:c*d?", "a-b-c-d-")]
    [InlineData("  spaced  ", "spaced")]
    [InlineData("dots..", "dots")]
    [InlineData("x", "x")]
    public void SanitizeId_CleansFileNames(string stem, string expected)
    {
        Assert.Equal(expected, RecordingService.SanitizeId(stem));
    }

    [Theory]
    [InlineData("...")]
    [InlineData("")]
    public void SanitizeId_EmptyYieldsANamedImport(string stem)
    {
        Assert.StartsWith("import-", RecordingService.SanitizeId(stem));
    }

    [Fact]
    public void SanitizeId_CapsLongNames()
    {
        Assert.Equal(80, RecordingService.SanitizeId(new string('a', 200)).Length);
    }

    [Theory]
    [InlineData("https://host/bucket/rec.flac?X-Amz-Signature=abc", ".flac")]
    [InlineData("https://host/bucket/rec.WAV", ".wav")]
    [InlineData("https://host/bucket/rec.mp3", ".mp3")]
    [InlineData("https://host/bucket/rec", ".flac")]
    [InlineData("https://host/bucket/rec.xyz", ".flac")]
    public void ExtensionFor_ReadsTheUrlPath(string url, string expected)
    {
        Assert.Equal(expected, RecordingService.ExtensionFor(url));
    }

    [Theory]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46 }, ".wav")]     // RIFF
    [InlineData(new byte[] { 0x66, 0x4C, 0x61, 0x43 }, ".flac")]     // fLaC
    [InlineData(new byte[] { 0x4F, 0x67, 0x67, 0x53 }, ".ogg")]      // OggS
    [InlineData(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }, ".m4a")]      // ftyp
    [InlineData(new byte[] { 0x49, 0x44, 0x33, 0x03 }, ".mp3")]      // ID3
    [InlineData(new byte[] { 0xFF, 0xE0, 0x00, 0x10 }, ".mp3")]      // MPEG frame sync
    [InlineData(new byte[] { 0x01, 0x02, 0x03, 0x04 }, null)]
    [InlineData(new byte[] { 0x01, 0x02 }, null)]
    public void SniffExtension_ReadsTheMagicBytes(byte[] head, string? expected)
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "x.bin");
        File.WriteAllBytes(file, head);
        Assert.Equal(expected, RecordingService.SniffExtension(file));
    }

    [Fact]
    public void SniffExtension_MissingFileIsNull()
    {
        Assert.Null(RecordingService.SniffExtension("does-not-exist"));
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

    // -- cancellation -------------------------------------------------------------------

    [Fact]
    public async Task DownloadAsync_CancellationLeavesNoPartialAudio()
    {
        using var s = new Setup(null, null);
        s.Plaude.ThrowOnPull = true;
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.DownloadAsync("1730000000", "ble", null, cts.Token));
        Assert.False(File.Exists(Plaud.AudioPath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Plaud.AsrPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task TranscribeAsync_CancellationLeavesNoTranscriptAndARerunProcessesIt()
    {
        var cancel = true;
        using var s = new Setup(null, null, streaming: (cmd, _, _, line, _) =>
        {
            var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
            File.WriteAllText(baseName + ".txt", "PARTIAL");
            if (cancel)
            {
                throw new OperationCanceledException();
            }

            File.WriteAllText(baseName + ".txt", "TRANSCRIPT");
            return (0, "", "");
        });
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000001"), "wav");

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.TranscribeAsync("1730000001", s.Whisper, cancellationToken: cts.Token));
        Assert.False(File.Exists(Plaud.TranscriptPath(s.RecordingsDir, "1730000001")));

        cancel = false;
        var transcript = await s.Service.TranscribeAsync("1730000001", s.Whisper, cancellationToken: cts.Token);
        Assert.Equal("TRANSCRIPT", File.ReadAllText(transcript));
    }

    [Fact]
    public async Task EnhanceAudioAsync_CancellationLeavesNoEnhancedAudio()
    {
        using var s = new Setup(null, null, lineStreaming: (cmd, _, _, _, _) =>
        {
            File.WriteAllText(cmd[^1], "flac");
            throw new OperationCanceledException();
        });
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.EnhanceAudioAsync("1730000000", cancellationToken: cts.Token));
        Assert.False(File.Exists(Plaud.EnhancedAudioPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task SummarizeAsync_CancellationLeavesNoSummary()
    {
        using var s = new Setup(null, null, lineStreaming: (_, _, _, _, _) => throw new OperationCanceledException());
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: cts.Token));
        Assert.False(File.Exists(Plaud.SummaryPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task CorrectTranscriptAsync_CancellationLeavesNoRawCopy()
    {
        using var s = new Setup(null, null, lineStreaming: (_, _, _, _, _) => throw new OperationCanceledException());
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: cts.Token));
        Assert.False(File.Exists(Plaud.RawTranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task AttributeSpeakersAsync_CancellationLeavesNoRttm()
    {
        using var s = new Setup(null, null, lineStreaming: (cmd, _, _, _, _) =>
        {
            File.WriteAllText(cmd[^1], "SPEAKER rec 1 0.000 2.000 <NA> <NA> SPEAKER_00 <NA> <NA>\n");
            throw new OperationCanceledException();
        });
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: cts.Token));
        Assert.False(File.Exists(Diarization.RtFileFor(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task AttributeSpeakersAsync_WithACancellableTokenUsesTheStreamingSeam()
    {
        var rttm = "SPEAKER rec 1 0.000 2.000 <NA> <NA> SPEAKER_00 <NA> <NA>\nSPEAKER rec 1 2.000 2.000 <NA> <NA> SPEAKER_01 <NA> <NA>\n";
        using var s = new Setup(null, null, lineStreaming: (cmd, _, _, _, _) =>
        {
            File.WriteAllText(cmd[^1], rttm);
            return (0, "", "");
        });
        s.PyannoteInstalled = true;
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Plaud.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        using var cts = new CancellationTokenSource();
        var transcript = await s.Service.AttributeSpeakersAsync(
            "1730000000", s.Whisper, null, "hf_1", cancellationToken: cts.Token);
        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
    }

    [Fact]
    public async Task DownloadCloudAsync_CancellationLeavesNoPart()
    {
        using var s = new Setup(null, null);
        s.Download.Failure = new OperationCanceledException();
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.DownloadCloudAsync("7f3a9c2e1b4d5f608192", cts.Token));
        Assert.Empty(Directory.GetFiles(Plaud.RecordingDir(s.RecordingsDir, "7f3a9c2e1b4d5f608192")));
    }

    [Fact]
    public async Task ImportAsync_CancellationLeavesNoFlac()
    {
        using var s = new Setup(null, null, lineStreaming: (cmd, _, _, _, _) =>
        {
            File.WriteAllText(cmd[^1], "flac");
            throw new OperationCanceledException();
        });
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.ImportAsync(source, cts.Token));
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(Path.Combine(s.RecordingsDir, "talk", "talk.flac")));
    }

    [Fact]
    public async Task ProcessItemsAsync_CancelledTokenStopsBeforeTheFirstItem()
    {
        using var s = new Setup(null, null);
        WriteRecordingFile(Plaud.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.ProcessItemsAsync(
                [new RecordingService.WorkItem("1730000000", "local")],
                s.Whisper, s.Llama, cancellationToken: cts.Token));
        Assert.Empty(s.ModelRunner.Commands);
    }
}
