using System.Globalization;
using System.IO.Compression;
using System.Text;
using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

public class RecordingServiceTests : IDisposable
{
    private const string LlamaStdout =
        "banner\n> prompt with TRANSCRIPT>>>\nSUMMARY TEXT\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]\n";

    private const string CorrectionStdout =
        "banner\n> prompt with CORRECTION>>>\nCORRECTED TEXT\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]\n";

    /// <summary>Fakes whisper-cli, llama-cli, ffmpeg and the pyannote driver: writes the transcript / prints the summary / corrects / converts / writes the RTTM.</summary>
    private sealed class FakeModels
    {
        public List<string[]> Commands { get; } = [];

        /// <summary>The prompts the faked llama-cli received (in run order).</summary>
        public List<string> Prompts { get; } = [];

        /// <summary>When set, llama-cli fails with this output.</summary>
        public string? LlamaError { get; set; }

        /// <summary>What the faked llama-cli prints for the summary (default: the plain summary).</summary>
        public string LlamaOutput { get; set; } = LlamaStdout;

        /// <summary>What the faked whisper writes as TSV (the per-line times).</summary>
        public const string DefaultTsv =
            "start\tend\tspeaker\ttext\n0.000\t2.000\t\tHallo\n2.000\t4.000\t\tWelt\n";

        public string WhisperTsv { get; set; } = DefaultTsv;

        /// <summary>When set, ffmpeg exits with code 1 and this output.</summary>
        public string? FfmpegError { get; set; }

        /// <summary>When set, the audio decode for Transcribe 2 fails with this output.</summary>
        public string? DecodeError { get; set; }

        /// <summary>The raw 16 kHz mono PCM the faked decode writes: half a second of silence, 2.1 s of tone, half a second of silence, 2.1 s of tone, half a second of silence.</summary>
        public byte[] Pcm { get; set; } = TestPcm(16, 70, 16, 70, 16);

        /// <summary>Builds raw 16 kHz mono 16-bit PCM of runs of 30 ms frames (loud frames at ±4000, quiet frames silent).</summary>
        public static byte[] TestPcm(params int[] frameCounts)
        {
            var bytes = new List<byte>();
            for (var part = 0; part < frameCounts.Length; part++)
            {
                for (var frame = 0; frame < frameCounts[part]; frame++)
                {
                    var sample = (short)(part % 2 == 1 ? (frame % 2 == 0 ? 4000 : -4000) : 0);
                    for (var i = 0; i < Transcribe2.FrameSamples; i++)
                    {
                        bytes.AddRange(BitConverter.GetBytes(sample));
                    }
                }
            }

            return [.. bytes];
        }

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
                    : (0, LlamaOutput);
            }

            if (name == "ffmpeg")
            {
                if (FfmpegError is not null)
                {
                    return (1, FfmpegError);
                }

                // the Transcribe 2 decode (raw 16 kHz PCM): the configured audio
                if (command.Contains("s16le"))
                {
                    if (DecodeError is not null)
                    {
                        return (1, DecodeError);
                    }

                    File.WriteAllBytes(command[^1], Pcm);
                    return (0, "");
                }

                File.WriteAllText(command[^1], "flac");
                return (0, "");
            }

            throw new InvalidOperationException($"unexpected model command {name}");
        }
    }

    /// <summary>Fakes the model/tool download: writes the configured bytes to the destination.</summary>
    private sealed class FakeDownload
    {
        public List<Uri> Urls { get; } = [];

        /// <summary>Progress values the download reports (default: none).</summary>
        public List<(long Done, long? Total)> ProgressReports { get; } = [];

        /// <summary>SHA-256 the download reports (default: "sha").</summary>
        public string Hash { get; set; } = "sha";

        public Task<string> Run(Uri url, string dest, Action<long, long?>? progress, CancellationToken cancellationToken)
        {
            Urls.Add(url);
            foreach (var (done, total) in ProgressReports)
            {
                progress?.Invoke(done, total);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, [0x01, 0x02, 0x03, 0x04]);
            return Task.FromResult(Hash);
        }
    }

    private sealed class Setup : IDisposable
    {
        private readonly TempDir _base;
        private readonly TempDir _recordings;

        public Setup(
            Func<ToolSpec, string>? findTool,
            Action<double?>? progress = null,
            ProcessRunner.StreamingRunner? streaming = null,
            Action<string>? logLine = null,
            ProcessRunner.StreamingRunner? lineStreaming = null,
            Action<LiveOutputUpdate>? liveOutput = null,
            ProcessRunner.ChunkStreamingRunner? chunkStreaming = null,
            Func<ToolSpec, ToolStatus>? checkTool = null,
            CardImageRenderer? cardImageRenderer = null,
            Action<ProcessingStepUpdate>? stepStarted = null,
            Transcribe2Seams? transcribe2 = null)
        {
            _base = new TempDir();
            _recordings = new TempDir();
            // the driver script lives on disk so the self-healing rewrite can be checked
            PyannoteScript = System.IO.Path.Combine(_base.Path, "pyannote", "diarize.py");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PyannoteScript)!);
            File.WriteAllText(PyannoteScript, "# an older driver version");
            Download = new FakeDownload();
            ModelRunner = new FakeModels();
            Milestones = [];
            BaseDir = _base.Path;
            RecordingsDir = _recordings.Path;
            WhisperModel = Models.WhisperModels[0].File;
            LlamaModel = Models.LlamaModels[0].File;
            Service = CreateService(
                findTool, progress, streaming, logLine, lineStreaming, liveOutput, chunkStreaming, checkTool,
                cardImageRenderer, stepStarted, transcribe2);
        }

        private RecordingService CreateService(
            Func<ToolSpec, string>? findTool,
            Action<double?>? progress, ProcessRunner.StreamingRunner? streaming,
            Action<string>? logLine, ProcessRunner.StreamingRunner? lineStreaming,
            Action<LiveOutputUpdate>? liveOutput, ProcessRunner.ChunkStreamingRunner? chunkStreaming,
            Func<ToolSpec, ToolStatus>? checkTool, CardImageRenderer? cardImageRenderer,
            Action<ProcessingStepUpdate>? stepStarted, Transcribe2Seams? transcribe2) =>
            new(
                BaseDir,
                RecordingsDir,
                milestone: Milestones.Add,
                progress: progress,
                logLine: logLine,
                liveOutput: liveOutput,
                cardImageRenderer: cardImageRenderer,
                stepStarted: stepStarted,
                seams: new RecordingService.RecordingServiceSeams
                {
                    Runner = ModelRunner.Run,
                    EnsureModel = (model, _) => Task.FromResult(model.File),
                    FindTool = findTool ?? (spec => spec.Name == "whisper" ? "C:\\tools\\whisper.exe" : "C:\\tools\\llama.exe"),
                    DownloadFile = Download.Run,
                    FindFfmpeg = () => "C:\\tools\\ffmpeg.exe",
                    EnsureFfmpeg = () => Task.FromResult(new ToolStatus(Tools.Ffmpeg, true)),
                    FindPyannote = _ => PyannoteInstalled
                        ? ("C:\\pyannote\\python.exe", PyannoteScript)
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
                    ChunkStreaming = chunkStreaming,
                    CheckTool = checkTool,
                    Transcribe2 = transcribe2,
                });

        public RecordingService Service { get; set; }
        public FakeDownload Download { get; }
        public FakeModels ModelRunner { get; }
        public List<string> Milestones { get; }
        public string BaseDir { get; }
        public string RecordingsDir { get; }
        public string WhisperModel { get; }
        public string LlamaModel { get; }

        /// <summary>The driver script path the faked pyannote installation reports.</summary>
        public string PyannoteScript { get; }

        public ModelInfo Whisper => Models.Resolve("whisper", WhisperModel);
        public ModelInfo Llama => Models.Resolve("llama", LlamaModel);

        /// <summary>The Transcribe 2 model of the catalog (the run's, for the profiles that select the engine).</summary>
        public static ModelInfo Transcribe => Models.TranscribeModels[0];

        /// <summary>When set, the pyannote pipeline is reported as already installed.</summary>
        public bool PyannoteInstalled { get; set; }

        /// <summary>Puts the llama.cpp server (<c>llama-server.exe</c>) next to the faked llama-cli's install directory.</summary>
        public void InstallLlamaServer()
        {
            var server = Path.Combine(BaseDir, "tools", Tools.Llama.Name, "llama-server.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(server)!);
            File.WriteAllText(server, "llama-server");
        }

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
    public void ListLocal_ScansTheRecordingsDirectory()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var local = s.Service.ListLocal();
        Assert.Single(local);
        Assert.Equal("1730000000", local[0].Id);
    }

    [Fact]
    public async Task TranscribeAsync_MissingAudioThrowsWithHint()
    {
        using var s = new Setup(null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.TranscribeAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None));
        Assert.Contains("no audio", exc.Message);
        Assert.Contains("import", exc.Hint);
    }

    [Fact]
    public async Task TranscribeAsync_RunsWhisperNextToTheAudio()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var transcript = await s.Service.TranscribeAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None);
        Assert.Equal(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), transcript);
        Assert.Equal("TRANSCRIPT", File.ReadAllText(transcript));
        var command = s.ModelRunner.Commands[0];
        Assert.Equal("C:\\tools\\whisper.exe", command[0]);
        Assert.Contains("-l", command);
        Assert.Contains("auto", command);
    }

    [Fact]
    public async Task TranscribeAsync_PassesTheInitialPromptToWhisper()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        await s.Service.TranscribeAsync("1730000000", s.Whisper, "This is a doctor appointment.", cancellationToken: CancellationToken.None);
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal("This is a doctor appointment.", command[Array.IndexOf(command, "--prompt") + 1]);
    }

    // -- audio enhancement ---------------------------------------------------------

    [Fact]
    public async Task EnhanceAudioAsync_MissingAudioThrowsWithHint()
    {
        using var s = new Setup(null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None));
        Assert.Contains("no audio", exc.Message);
        Assert.Contains("import", exc.Hint);
    }

    [Fact]
    public async Task EnhanceAudioAsync_WritesTheEnhancedCopyWithTheFilterChain()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var enhanced = await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);
        Assert.Equal(Recordings.EnhancedAudioPath(s.RecordingsDir, "1730000000"), enhanced);
        Assert.True(File.Exists(enhanced));
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.Equal("C:\\tools\\ffmpeg.exe", command[0]);
        Assert.Equal(Recordings.AudioPath(s.RecordingsDir, "1730000000"), command[Array.IndexOf(command, "-i") + 1]);
        Assert.Equal("highpass=f=80,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=16000,aformat=sample_fmts=s16",
            command[Array.IndexOf(command, "-af") + 1]);
        Assert.Equal(enhanced, command[^1]);
        Assert.Contains("improving 1730000000.wav", string.Join('\n', s.Milestones));
        Assert.Contains("1730000000: audio improved", s.Milestones);
    }

    [Fact]
    public async Task EnhanceAudioAsync_UsesTheGivenSettings()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        await s.Service.EnhanceAudioAsync("1730000000", new AudioEnhanceSettings(Denoise: true, HighPassHz: 120), cancellationToken: CancellationToken.None);
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.Equal("highpass=f=120,afftdn=nf=-25,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=16000,aformat=sample_fmts=s16",
            command[Array.IndexOf(command, "-af") + 1]);
    }

    [Fact]
    public async Task EnhanceAudioAsync_SkipsWhenTheEnhancedFileExists()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.EnhancedAudioPath(s.RecordingsDir, "1730000000"), ""); // leftover of an interrupted run
        var enhanced = await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);
        Assert.True(new FileInfo(enhanced).Length > 0);
        Assert.Single(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
    }

    [Fact]
    public async Task EnhanceAudioAsync_LogsFfmpegLinesWithTheToolPrefix()
    {
        var logLines = new List<string>();
        using var s = new Setup(
            null,
            logLine: logLines.Add,
            lineStreaming: (cmd, _, onStdoutLine, onStderrLine, _) =>
            {
                onStderrLine!("size= 11KiB time=00:00:01.00 speed=34.9x");
                File.WriteAllText(cmd[^1], "flac");
                return (0, "", "size= 11KiB time=00:00:01.00 speed=34.9x");
            });
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);

        Assert.Collection(
            logLines,
            line => Assert.Equal("[ffmpeg] size= 11KiB time=00:00:01.00 speed=34.9x", line));
    }

    [Fact]
    public async Task EnhanceAudioAsync_ReportsTheConversionProgress()
    {
        var seen = new List<double?>();
        using var s = new Setup(
            null,
            progress: seen.Add,
            lineStreaming: (cmd, _, onStdoutLine, onStderrLine, _) =>
            {
                onStderrLine!("  Duration: 00:00:10.00, start: 0.000000, bitrate: 705 kb/s");
                onStdoutLine!("out_time_us=2500000");
                onStdoutLine!("out_time_us=20000000"); // beyond the duration: the cap holds it at 99
                File.WriteAllText(cmd[^1], "flac");
                return (0, "out_time_us=2500000\nout_time_us=20000000", "  Duration: 00:00:10.00");
            });
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.EnhanceAudioAsync("1730000000", cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null, 25, 99, 100 }, seen);
    }

    [Fact]
    public async Task TranscribeAsync_PrefersTheEnhancedAudioWhenPresent()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        await s.Service.TranscribeAsync("1730000000", s.Whisper, preferEnhanced: preferEnhanced, cancellationToken: CancellationToken.None);
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal(Recordings.AudioPath(s.RecordingsDir, "1730000000"), command[Array.IndexOf(command, "-f") + 1]);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_PrefersTheEnhancedAudioWhenPresent()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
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
        using var s = new Setup(null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None));
        Assert.Contains("no transcript", exc.Message);
        Assert.Contains("transcribe the recording first", exc.Hint);
    }

    [Fact]
    public async Task CorrectTranscriptAsync_EmptyTranscriptIsASkip()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "  \n ");
        var path = await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);
        Assert.Equal(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), path);
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Contains("1730000000: the transcript is empty - nothing to correct", s.Milestones);
        Assert.False(File.Exists(Recordings.RawTranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task CorrectTranscriptAsync_FirstRunCapturesTheRawCopyAndCorrects()
    {
        using var s = new Setup(null);
        var transcript = Recordings.TranscriptPath(s.RecordingsDir, "1730000000");
        WriteRecordingFile(transcript, "helo wrld");
        var raw = Recordings.RawTranscriptPath(s.RecordingsDir, "1730000000");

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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");
        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);
        s.ModelRunner.Commands.Clear();

        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Contains("1730000000: transcript already corrected", s.Milestones);
    }

    [Fact]
    public async Task CorrectTranscriptAsync_ReCorrectsWhenTheTranscriptChanged()
    {
        using var s = new Setup(null);
        var transcript = Recordings.TranscriptPath(s.RecordingsDir, "1730000000");
        var raw = Recordings.RawTranscriptPath(s.RecordingsDir, "1730000000");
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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");
        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, "Osteochondrom", cancellationToken: CancellationToken.None);
        Assert.Contains("exactly this spelling: Osteochondrom", s.ModelRunner.Prompts.Single());
    }

    [Fact]
    public async Task CorrectTranscriptAsync_UsesTheGivenModel()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");
        var other = Models.Resolve("llama", "Qwen3-8B-Q4_K_M.gguf");
        await s.Service.CorrectTranscriptAsync("1730000000", other, cancellationToken: CancellationToken.None);
        var command = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Equal(other.File, command[Array.IndexOf(command, "-m") + 1]);
    }

    [Fact]
    public async Task CorrectTranscriptAsync_ReportsTheCorrectionProgress()
    {
        var logLines = new List<string>();
        var progress = new List<double?>();
        using var s = new Setup(
            null,
            progress: progress.Add,
            logLine: logLines.Add,
            lineStreaming: (cmd, _, onStdoutLine, onStderrLine, _) =>
            {
                onStdoutLine!("generated text line");
                onStderrLine!("llama banner line");
                return (0, CorrectionStdout, "llama banner line");
            },
            chunkStreaming: (cmd, _, onStdoutChunk, onStderrLine, _) =>
            {
                onStdoutChunk!("banner\n> prompt with CORRECTION>>>");
                onStdoutChunk!("\nCORRECTED TEXT");
                onStderrLine!("llama banner line");
                return (0, CorrectionStdout, "llama banner line");
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");

        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        // indeterminate while the model loads, then the corrected characters
        // over the transcript's length ("helo wrld", 9 chars): empty preview,
        // 14 generated chars are already past the end (capped), done
        Assert.Equal(new List<double?> { null, 0, 99, 100 }, progress);
        // the streaming generation goes out as chunks, so only stderr is logged line by line
        Assert.Collection(
            logLines,
            line => Assert.Equal("[llama] llama banner line", line));
        Assert.Equal("CORRECTED TEXT\n",
            File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task CorrectTranscriptAsync_ShowsTheCorrectedPartWhileCorrecting()
    {
        var updates = new List<LiveOutputUpdate>();
        using var s = new Setup(
            null,
            liveOutput: updates.Add,
            chunkStreaming: (cmd, _, onStdoutChunk, _, _) =>
            {
                onStdoutChunk!("banner\n> prompt with CORRECTION>>>");
                onStdoutChunk!("\nHel");
                onStdoutChunk!("lo Welt");
                return (0, CorrectionStdout, "");
            });
        // "hallo welt" (10 chars) is the input the model re-emits
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "hallo welt");

        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        // the transcript being corrected, the empty start, the two growing
        // corrected parts over the rest of the input, then the whole
        // corrected transcript
        Assert.Equal(
            [
                ("hallo welt", null),
                ("hallo welt", 0),
                ("Hello welt", 3),
                ("Hello Welt", 10),
                ("CORRECTED TEXT\n", 15),
            ],
            updates.Select(u => (u.Text, u.FinishedLength)));
        Assert.All(updates, u => Assert.Equal(LiveOutputKind.Transcript, u.Kind));
        // the errors are the words the correction changed: none before the
        // model writes, none while the changed word is the last one (it may
        // still be growing), "hallo" once "Welt" follows, and all of them in
        // the finished transcript
        Assert.Equal(
            [
                null,
                Array.Empty<SpellingCorrection>(),
                Array.Empty<SpellingCorrection>(),
                new[] { new SpellingCorrection("hallo", "Hello") },
                [new SpellingCorrection("hallo", "CORRECTED"), new SpellingCorrection("welt", "TEXT")],
            ],
            updates.Select(u => u.Corrections));
    }

    [Fact]
    public async Task CorrectTranscriptAsync_GpuRetryRestartsTheProgress()
    {
        var seen = new List<double?>();
        var attempts = 0;
        using var s = new Setup(
            null,
            progress: seen.Add,
            chunkStreaming: (cmd, _, onStdoutChunk, _, _) =>
            {
                attempts++;
                onStdoutChunk!("banner\n> prompt with CORRECTION>>>");
                return attempts == 1
                    ? (1, "banner\n> prompt with CORRECTION>>>\nggml_backend_buft_alloc_buffer_n_default: failed to allocate Vulkan0 buffer", "")
                    : (0, CorrectionStdout, "");
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");

        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        // the GPU attempt reports the generated characters; the CPU retry
        // generates the text from scratch, so the bar restarts at zero
        Assert.Equal(new List<double?> { null, 0, 0, 0, 100 }, seen);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task CorrectTranscriptAsync_FailureLeavesTheTranscriptUntouched()
    {
        using var s = new Setup(null);
        var transcript = Recordings.TranscriptPath(s.RecordingsDir, "1730000000");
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
        using var s = new Setup(null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None));
        Assert.Contains("no transcript", exc.Message);
        Assert.Contains("transcribe", exc.Hint);
    }

    [Fact]
    public async Task SummarizeAsync_WritesTheSummaryNextToTheAudio()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        var summary = await s.Service.SummarizeAsync(
            "1730000000", s.Llama, summaryPrompt: "Only list action items.", cancellationToken: CancellationToken.None);
        Assert.Equal(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), summary);
        Assert.Equal("SUMMARY TEXT\n", File.ReadAllText(summary));
        Assert.Equal("C:\\tools\\llama.exe", s.ModelRunner.Commands[0][0]);
        Assert.Contains("Only list action items.", s.ModelRunner.Prompts.Single());
        Assert.False(File.Exists(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000")));
    }

    private const string CardStdout =
        "banner\n> prompt with TRANSCRIPT>>>\n" +
        "{\n" +
        "  \"title\": \"Kurztest\",\n" +
        "  \"subtitle\": \"Kontext\",\n" +
        "  \"overview\": \"Die Uebersicht.\",\n" +
        "  \"sections\": [ {\n" +
        "    \"heading\": \"Thema A\",\n" +
        "    \"tone\": \"info\",\n" +
        "    \"text\": \"Details zu A.\",\n" +
        "    \"badges\": [ \"Status A\" ],\n" +
        "    \"items\": [ { \"heading\": \"Z1\", \"text\": \"Item eins.\" } ]\n" +
        "  } ],\n" +
        "  \"stats\": [ { \"value\": \"3\", \"label\": \"Pflegegrad\", \"note\": \"empfohlen\" } ],\n" +
        "  \"tasks\": [ { \"assignee\": \"Team\", \"text\": \"Blut abnehmen\" } ]\n" +
        "}\n" +
        "[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]\n";

    [Fact]
    public async Task SummarizeAsync_RendersTheSummaryFromTheCardAndKeepsTheCardJson()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        s.ModelRunner.LlamaOutput = CardStdout;

        var summary = await s.Service.SummarizeAsync(
            "1730000000", s.Llama, cancellationToken: CancellationToken.None);

        var cardPath = Recordings.SummaryCardPath(s.RecordingsDir, "1730000000");
        var card = SummaryCardParser.Parse(File.ReadAllText(cardPath));
        Assert.NotNull(card);
        Assert.Equal("Kurztest", card.Title);
        Assert.Equal(SummaryCardMarkdown.Render(card) + "\n", File.ReadAllText(summary));
        Assert.False(File.Exists(Recordings.SummaryImagePath(s.RecordingsDir, "1730000000"))); // nobody renders

        // the editable slide needs no renderer: it is written from the card directly
        var slide = Recordings.SummarySlidePath(s.RecordingsDir, "1730000000");
        using var package = new ZipArchive(new MemoryStream(File.ReadAllBytes(slide)), ZipArchiveMode.Read);
        Assert.NotNull(package.GetEntry("ppt/slides/slide1.xml"));
        Assert.False(File.Exists(Recordings.SummaryPdfPath(s.RecordingsDir, "1730000000"))); // nobody renders
    }

    [Fact]
    public async Task SummarizeAsync_RendersTheCardImageAfterTheCard()
    {
        var rendered = new List<(string Card, string Image, string Pdf)>();
        using var s = new Setup(
            null,
            cardImageRenderer: (cardPath, imagePath, pdfPath, stage, _) =>
            {
                // a stage without a progress listener: its milestone shows, nothing is reported
                stage(new CardRenderStage(50, "capturing the picture ..."));
                rendered.Add((cardPath, imagePath, pdfPath));
                WriteRecordingFile(imagePath, "png");
                WriteRecordingFile(pdfPath, "pdf");
                return Task.CompletedTask;
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        s.ModelRunner.LlamaOutput = CardStdout;

        await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        var cardPath = Recordings.SummaryCardPath(s.RecordingsDir, "1730000000");
        var imagePath = Recordings.SummaryImagePath(s.RecordingsDir, "1730000000");
        var pdfPath = Recordings.SummaryPdfPath(s.RecordingsDir, "1730000000");
        Assert.Equal([(cardPath, imagePath, pdfPath)], rendered);
        Assert.Equal("png", File.ReadAllText(imagePath));
        Assert.Equal("pdf", File.ReadAllText(pdfPath));
        Assert.Contains("1730000000: capturing the picture ...", s.Milestones);
        Assert.Contains("1730000000: summary card image and PDF written (summary.png, summary.pdf)", s.Milestones);
        Assert.DoesNotContain(s.Milestones, m => m.Contains("summary card image/PDF skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SummarizeAsync_ACardImageFailureIsAMilestoneNotAFailure()
    {
        using var s = new Setup(
            null,
            cardImageRenderer: (_, imagePath, pdfPath, _, _) =>
            {
                WriteRecordingFile(imagePath, "partial");
                WriteRecordingFile(pdfPath, "partial");
                throw new InvalidOperationException("no webview");
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        s.ModelRunner.LlamaOutput = CardStdout;

        var summary = await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.True(File.Exists(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000")));
        Assert.StartsWith("# Kurztest", File.ReadAllText(summary)); // the summary itself stays valid
        Assert.False(File.Exists(Recordings.SummaryImagePath(s.RecordingsDir, "1730000000"))); // no partial image
        Assert.False(File.Exists(Recordings.SummaryPdfPath(s.RecordingsDir, "1730000000"))); // no partial PDF
        Assert.Contains("1730000000: summary card image/PDF skipped: no webview", s.Milestones);
    }

    [Fact]
    public async Task SummarizeAsync_ReportsTheCardRenderingStagesAsMilestonesAndProgress()
    {
        var progress = new List<double?>();
        var stages = new List<CardRenderStage>();
        using var s = new Setup(
            null,
            progress: progress.Add,
            cardImageRenderer: (cardPath, imagePath, pdfPath, stage, _) =>
            {
                foreach (var reported in new[] { new CardRenderStage(25, "loading the card page ..."), new CardRenderStage(85, "printing the PDF ...") })
                {
                    stage(reported);
                    stages.Add(reported);
                }

                WriteRecordingFile(imagePath, "png");
                WriteRecordingFile(pdfPath, "pdf");
                return Task.CompletedTask;
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        s.ModelRunner.LlamaOutput = CardStdout;

        await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        // every stage is a milestone of the recording and fills the bar; the written outputs complete it
        Assert.Contains("1730000000: loading the card page ...", s.Milestones);
        Assert.Contains("1730000000: printing the PDF ...", s.Milestones);
        Assert.Equal([null, 25, 85, 100], progress); // indeterminate while the model generates, then the stages
        Assert.Equal(new CardRenderStage(25, "loading the card page ..."), stages[0]); // a value type: equal by content
        Assert.NotEqual(new CardRenderStage(25, "capturing the picture ..."), stages[0]);
        Assert.True(stages[1] == new CardRenderStage(85, "printing the PDF ..."));
        Assert.True(stages[1] != new CardRenderStage(85, "loading the card page ..."));
    }

    [Fact]
    public async Task SummarizeAsync_ACancellationDuringTheCardRenderingEndsTheRun()
    {
        var cancelled = new CancellationTokenSource();
        using var s = new Setup(
            null,
            // a cancellable token routes the model through the streaming runner: it answers the card
            lineStreaming: (_, _, _, _, _) => (0, CardStdout, ""),
            cardImageRenderer: (_, imagePath, pdfPath, _, _) =>
            {
                cancelled.Cancel();
                WriteRecordingFile(imagePath, "partial");
                WriteRecordingFile(pdfPath, "partial");
                return Task.FromException(new OperationCanceledException(cancelled.Token));
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        s.ModelRunner.LlamaOutput = CardStdout;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: cancelled.Token));

        // the cancelled run leaves nothing half-made behind
        Assert.False(File.Exists(Recordings.SummaryPath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummaryImagePath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummaryPdfPath(s.RecordingsDir, "1730000000")));
        Assert.DoesNotContain(s.Milestones, m => m.Contains("summary card image/PDF skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SummarizeAsync_DoesNotRenderAnImageForAPlainSummary()
    {
        var rendered = 0;
        using var s = new Setup(
            null,
            cardImageRenderer: (_, _, _, _, _) =>
            {
                rendered++;
                return Task.CompletedTask;
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(0, rendered);
    }

    [Fact]
    public async Task SummarizeAsync_KeepsThePlainSummaryAndRemovesTheStaleCardOutputs()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000"),
            """{"title": "stale"}""");
        WriteRecordingFile(Recordings.SummarySlidePath(s.RecordingsDir, "1730000000"), "stale slide");
        WriteRecordingFile(Recordings.SummaryImagePath(s.RecordingsDir, "1730000000"), "stale image");
        WriteRecordingFile(Recordings.SummaryPdfPath(s.RecordingsDir, "1730000000"), "stale pdf");

        var summary = await s.Service.SummarizeAsync(
            "1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal("SUMMARY TEXT\n", File.ReadAllText(summary));
        Assert.False(File.Exists(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummarySlidePath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummaryImagePath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummaryPdfPath(s.RecordingsDir, "1730000000")));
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
                Runner = new FakeModels().Run,
                FindTool = spec => "C:\\tools\\llama.exe",
                DownloadFile = download.Run,
            },
            modelDownloadProgress: details.Add)
        {
            ModelsDir = models,
        };
        WriteRecordingFile(Recordings.TranscriptPath(recordings, "1730000000"), "TRANSCRIPT");
        var llama = Models.LlamaModels[0];
        download.Hash = llama.Sha256!;
        download.ProgressReports.Add((4, 8));

        var summary = await service.SummarizeAsync("1730000000", llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Recordings.SummaryPath(recordings, "1730000000"), summary);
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
                EnsureModel = (_, _) => Task.FromResult("m"),
                Runner = (_, _, _) => (0, ""),
            });
        WriteRecordingFile(Recordings.AudioPath(recordings, "1730000000"), "wav");
        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            service.TranscribeAsync("1730000000", Models.WhisperModels[0], cancellationToken: CancellationToken.None));
        Assert.Contains("the whisper tool is not set up", exc.Message);
        Assert.Contains("setup wizard", exc.Hint);
    }

    // -- ProcessItemsAsync ---------------------------------------------------------

    [Fact]
    public async Task ProcessItemsAsync_LocalSourceFileIsImportedBeforeProcessing()
    {
        using var s = new Setup(null);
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
        Assert.True(File.Exists(Recordings.TranscriptPath(s.RecordingsDir, id)));
        Assert.True(File.Exists(Recordings.SummaryPath(s.RecordingsDir, id)));
        Assert.Contains($"{id}: done", string.Join('\n', s.Milestones));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // conversion already removed the source; this is the Retry path
    public async Task ProcessItemsAsync_LocalSourceFileReusesAnExistingImport(bool sourceExists)
    {
        using var s = new Setup(null);
        WriteRecordingFile(Path.Combine(s.RecordingsDir, "talk", "talk.flac"), "flac");
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        if (sourceExists)
        {
            File.WriteAllText(source, "MP3");
        }

        var item = new RecordingService.WorkItem(RecordingService.SanitizeId("talk"), "local", SourceFile: source);

        var done = await s.Service.ProcessItemsAsync([item], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        // no conversion needed: the existing import is reused
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        Assert.True(File.Exists(Recordings.SummaryPath(s.RecordingsDir, "talk")));
    }

    [Fact]
    public async Task ProcessItemsAsync_EmptyListProcessesNothing()
    {
        using var s = new Setup(null);
        var done = await s.Service.ProcessItemsAsync([], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);
        Assert.Equal(0, done);
        Assert.Contains("nothing to process", string.Join('\n', s.Milestones));
        Assert.Empty(s.ModelRunner.Commands);
    }

    [Fact]
    public async Task ProcessItemsAsync_LocalItemsRunThePipelineAndLog()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "local-1"), "wav");
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "local-2"), "wav");
        var items = new[]
        {
            new RecordingService.WorkItem("local-1", "local"),
            new RecordingService.WorkItem("local-2"), // the source defaults to local
        };

        var done = await s.Service.ProcessItemsAsync(items, s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(2, done);
        Assert.Equal(2, s.ModelRunner.Commands.Count(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper"));
        Assert.Equal(2, s.ModelRunner.Commands.Count(c => Path.GetFileNameWithoutExtension(c[0]) == "llama"));
        foreach (var id in new[] { "local-1", "local-2" })
        {
            Assert.True(File.Exists(Recordings.TranscriptPath(s.RecordingsDir, id)));
            Assert.True(File.Exists(Recordings.SummaryPath(s.RecordingsDir, id)));
        }

        var log = string.Join('\n', s.Milestones);
        Assert.Contains("processing 2 recording(s) ...", log);
        Assert.Contains("processing local-1 ...", log);
        Assert.Contains("local-1: done", log);
        Assert.Contains("local-2: done", log);
    }

    [Fact]
    public async Task ProcessItemsAsync_PublishesIncrementalAndFinalLiveOutput()
    {
        var updates = new List<LiveOutputUpdate>();
        const string summaryPrefix = "banner\n> prompt TRANSCRIPT>>>";
        const string summaryTiming = "[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]";
        using var s = new Setup(
            null,
            streaming: (_, _, stdout, _, _) =>
            {
                stdout!("[00:00:00.000 --> 00:00:01.000]  Hello.");
                stdout!("[00:00:01.000 --> 00:00:02.000]  World.");
                return (0, "whisper stdout", "");
            },
            liveOutput: updates.Add,
            chunkStreaming: (_, _, chunk, _, _) =>
            {
                chunk!(summaryPrefix + "\nSUM");
                chunk("MARY");
                chunk(" TEXT\n" + summaryTiming);
                return (0, summaryPrefix + "\nSUMMARY TEXT\n" + summaryTiming, "");
            });
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000")], s.Whisper, s.Llama,
            cancellationToken: CancellationToken.None);

        Assert.Contains(updates, u => u.Kind == LiveOutputKind.Transcript && u.Text == "Hello.\n");
        Assert.Contains(updates, u => u.Kind == LiveOutputKind.Summary && u.Text == "SUM");
        Assert.Contains(updates, u => u.Kind == LiveOutputKind.Summary && u.Text == "SUMMARY");
        Assert.All(updates, u => Assert.Equal("1730000000", u.RecordingId));
        Assert.Equal("Hello.\nWorld.\n", updates.Last(u => u.Kind == LiveOutputKind.Transcript).Text);
        Assert.Equal("SUMMARY TEXT\n", updates.Last(u => u.Kind == LiveOutputKind.Summary).Text);
    }

    [Fact]
    public async Task TranscribeAsync_CancellationDeletesThePartialLiveTranscript()
    {
        using var cts = new CancellationTokenSource();
        var updates = new List<LiveOutputUpdate>();
        using var s = new Setup(
            null,
            liveOutput: updates.Add,
            streaming: (_, _, stdout, _, _) =>
            {
                stdout!("[00:00:00.000 --> 00:00:01.000]  incomplete");
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Service.TranscribeAsync(
            "1730000000", s.Whisper, cancellationToken: cts.Token));

        Assert.False(File.Exists(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.Equal("", updates.Last(u => u.Kind == LiveOutputKind.Transcript).Text);
    }

    [Fact]
    public async Task SummarizeAsync_CancellationDeletesThePartialLiveSummary()
    {
        using var cts = new CancellationTokenSource();
        var updates = new List<LiveOutputUpdate>();
        using var s = new Setup(
            null,
            liveOutput: updates.Add,
            chunkStreaming: (_, _, chunk, _, _) =>
            {
                chunk!("banner\nTRANSCRIPT>>>\nincomplete");
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000"), "{}"); // a card from an earlier run
        WriteRecordingFile(Recordings.SummarySlidePath(s.RecordingsDir, "1730000000"), "stale slide");
        WriteRecordingFile(Recordings.SummaryImagePath(s.RecordingsDir, "1730000000"), "stale image");
        WriteRecordingFile(Recordings.SummaryPdfPath(s.RecordingsDir, "1730000000"), "stale pdf");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Service.SummarizeAsync(
            "1730000000", s.Llama, cancellationToken: cts.Token));

        Assert.False(File.Exists(Recordings.SummaryPath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummarySlidePath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummaryImagePath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(Recordings.SummaryPdfPath(s.RecordingsDir, "1730000000")));
        Assert.Equal("", updates.Last(u => u.Kind == LiveOutputKind.Summary).Text);
    }

    [Fact]
    public async Task ProcessItemsAsync_RejectsANonLocalSource()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "other"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ProcessItemsAsync(
                [new RecordingService.WorkItem("other", "remote")],
                s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.Contains("unsupported source 'remote' for other", exc.Message);
        Assert.Equal("only local audio files can be processed", exc.Hint);
        Assert.Empty(s.ModelRunner.Commands);
    }

    [Fact]
    public async Task ProcessItemsAsync_FailureStopsTheRun()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "local-1"), "flac");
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
                EnsureModel = (_, _) => Task.FromResult("m"),
                Runner = (cmd, _, _) =>
                {
                    commands.Add(cmd);
                    var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
                    File.WriteAllText(baseName + ".txt", "T");
                    return (0, "");
                },
            });
        WriteRecordingFile(Recordings.AudioPath(recordings, "1730000000"), "wav");

        if (expectedOk is false)
        {
            var exc = await Assert.ThrowsAsync<ProcessingException>(
                () => service.TranscribeAsync("1730000000", Models.WhisperModels[0], cancellationToken: CancellationToken.None));
            Assert.Contains("installed for 'cpu', but 'vulkan' is selected", exc.Message);
            Assert.Equal("re-run the setup wizard", exc.Hint);
            return;
        }

        var transcript = await service.TranscribeAsync("1730000000", Models.WhisperModels[0], cancellationToken: CancellationToken.None);

        Assert.Equal(Recordings.TranscriptPath(recordings, "1730000000"), transcript);
        Assert.Equal(Path.Combine(whisperDir, "bin", "whisper-cli.exe"), commands[0][0]);
    }

    // -- local file import ---------------------------------------------------------

    [Fact]
    public async Task ImportAsync_MovesFlacFilesAsIs()
    {
        using var s = new Setup(null);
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
        using var s = new Setup(null);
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
        using var s = new Setup(null);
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
        using var s = new Setup(null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ImportAsync("nope.mp3", cancellationToken: CancellationToken.None));
        Assert.Contains("no such file", exc.Message);
    }

    [Fact]
    public async Task ImportAsync_FfmpegFailureSurfaces()
    {
        using var s = new Setup(null);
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
        using var s = new Setup(null);
        s.Service = new RecordingService(
            s.BaseDir,
            s.RecordingsDir,
            milestone: s.Milestones.Add,
            seams: new RecordingService.RecordingServiceSeams
            {
                Runner = s.ModelRunner.Run,
                EnsureModel = (model, _) => Task.FromResult(model.File),
                DownloadFile = s.Download.Run,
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
        using var s = new Setup(null);
        s.Service = new RecordingService(
            s.BaseDir,
            s.RecordingsDir,
            seams: new RecordingService.RecordingServiceSeams
            {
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
        using var s = new Setup(null);
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var id = await s.Service.ImportAndProcessAsync(source, s.Whisper, s.Llama, "This is a team meeting.", cancellationToken: CancellationToken.None);

        Assert.Equal("talk", id);
        Assert.True(File.Exists(Path.Combine(s.RecordingsDir, "talk", "talk.flac")));
        Assert.True(File.Exists(Recordings.TranscriptPath(s.RecordingsDir, "talk")));
        Assert.True(File.Exists(Recordings.SummaryPath(s.RecordingsDir, "talk")));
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
        using var s = new Setup(null);
        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ImportAndProcessAsync("nope.mp3", s.Whisper, s.Llama, cancellationToken: CancellationToken.None));
        Assert.Contains("no such file", exc.Message);
        Assert.Empty(s.ModelRunner.Commands);
    }

    [Fact]
    public async Task ImportAndProcessAsync_ConversionFailureStopsBeforeTranscription()
    {
        using var s = new Setup(null);
        s.ModelRunner.FfmpegError = "invalid data";
        var source = Path.Combine(s.BaseDir, "bad.mp3");
        File.WriteAllText(source, "MP3");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ImportAndProcessAsync(source, s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.Contains("ffmpeg failed", exc.Message);
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
    }

    // -- progress ------------------------------------------------------------------------

    [Fact]
    public async Task TranscribeAsync_ReportsWhisperProgressToTheCallback()
    {
        var seen = new List<double?>();
        var streamingCommands = new List<string[]>();
        using var s = new Setup(null, progress: seen.Add, streaming: (cmd, _, _, line, _) =>
        {
            streamingCommands.Add(cmd);
            line!("read_audio_data: reading audio data ...");
            line!("whisper_print_progress_callback: progress =  35%");
            line!("whisper_print_progress_callback: progress = 100%");
            var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
            File.WriteAllText(baseName + ".txt", "TRANSCRIPT");
            return (0, "", "");
        });
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000001"), "wav");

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
        using var s = new Setup(null, progress: seen.Add);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000001"), "text");

        await s.Service.SummarizeAsync("1730000001", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null }, seen);
    }

    [Fact]
    public async Task ImportAsync_ReportsTheConversionProgress()
    {
        var seen = new List<double?>();
        using var s = new Setup(
            null,
            progress: seen.Add,
            lineStreaming: (cmd, _, onStdoutLine, onStderrLine, _) =>
            {
                onStderrLine!("  Duration: 00:00:04.00, start: 0.000000, bitrate: 96 kb/s");
                onStdoutLine!("out_time_us=1000000");
                File.WriteAllText(cmd[^1], "flac");
                return (0, "out_time_us=1000000", "  Duration: 00:00:04.00");
            });
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        await s.Service.ImportAsync(source, cancellationToken: CancellationToken.None);

        Assert.Equal(new List<double?> { null, 25, 100 }, seen);
    }

    [Fact]
    public async Task TranscribeAsync_LogsWhisperLinesWithTheToolPrefix()
    {
        var logLines = new List<string>();
        using var s = new Setup(
            null,
            streaming: (cmd, _, _, line, _) =>
            {
                line!("read_audio_data: reading audio data ...");
                line!("whisper_print_progress_callback: progress =  42%");
                var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
                File.WriteAllText(baseName + ".txt", "TRANSCRIPT");
                return (0, "", "");
            },
            logLine: logLines.Add);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000001"), "wav");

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
            null,
            logLine: logLines.Add,
            lineStreaming: (_, _, onStdoutLine, onStderrLine, _) =>
            {
                onStdoutLine!("generated summary line");
                onStderrLine!("llama banner line");
                return (0, LlamaStdout, "llama banner line");
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000001"), "TRANSCRIPT");

        var summary = await s.Service.SummarizeAsync("1730000001", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Recordings.SummaryPath(s.RecordingsDir, "1730000001"), summary);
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
            null,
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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var transcript = await s.Service.TranscribeAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None);

        Assert.Equal(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), transcript);
        Assert.Empty(s.ModelRunner.Commands);
        Assert.Contains("1730000000: transcript already exists", s.Milestones);
    }

    [Fact]
    public async Task SummarizeAsync_SkipsWhenTheSummaryAlreadyExists()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), "SUMMARY");

        var summary = await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), summary);
        Assert.Empty(s.ModelRunner.Commands);
        Assert.Contains("1730000000: summary already exists", s.Milestones);
    }

    [Fact]
    public async Task TranscribeAsync_AnEmptyTranscriptIsNotASkip()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "");

        var transcript = await s.Service.TranscribeAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None);

        Assert.Equal(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), transcript);
        Assert.Single(s.ModelRunner.Commands); // a leftover of an interrupted run is redone
        Assert.Equal("TRANSCRIPT", File.ReadAllText(transcript));
    }

    [Fact]
    public async Task SummarizeAsync_AnEmptySummaryIsNotASkip()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), "");

        var summary = await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), summary);
        Assert.Single(s.ModelRunner.Commands);
        Assert.Equal("SUMMARY TEXT\n", File.ReadAllText(summary));
    }

    [Fact]
    public async Task SummarizeAsync_CompletesAnExistingCardWithoutItsOutputs()
    {
        // an older version (or an interrupted run) left the model's card JSON
        // as the summary, without the card outputs
        using var s = new Setup(
            null,
            cardImageRenderer: (_, imagePath, pdfPath, _, _) =>
            {
                WriteRecordingFile(imagePath, "png");
                WriteRecordingFile(pdfPath, "pdf");
                return Task.CompletedTask;
            });
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        var cardJson = CardStdout[CardStdout.IndexOf('{')..(CardStdout.LastIndexOf('}') + 1)];
        WriteRecordingFile(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), cardJson);

        var summary = await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), summary);
        Assert.Empty(s.ModelRunner.Commands); // the card is there: no model run
        Assert.Contains("1730000000: completing the summary card outputs", s.Milestones);
        var card = SummaryCardParser.Parse(File.ReadAllText(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000")));
        Assert.NotNull(card);
        Assert.Equal("Kurztest", card.Title);
        Assert.Equal(SummaryCardMarkdown.Render(card) + "\n", File.ReadAllText(summary));
        Assert.Equal("png", File.ReadAllText(Recordings.SummaryImagePath(s.RecordingsDir, "1730000000")));
        Assert.Equal("pdf", File.ReadAllText(Recordings.SummaryPdfPath(s.RecordingsDir, "1730000000")));
    }

    [Theory]
    [InlineData("{\"title\": \"Kurztest\",\n  \"tasks\": [\n    { \"assignee\": \"Team\", \"text\": \"Blut abnehmen\" }\n")] // cut off after the last complete task
    [InlineData("{\"title\": \"Kurztest\",\n  \"tasks\": [\n    { \"assignee\"")] // cut off inside a task: only the card's start is complete
    public async Task SummarizeAsync_SummarizesAgainWhenTheExistingSummaryIsAnIncompleteCard(string incomplete)
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), incomplete);
        s.ModelRunner.LlamaOutput = CardStdout;

        var summary = await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), summary);
        Assert.Single(s.ModelRunner.Commands); // the model ran again
        Assert.Contains("1730000000: the existing summary is an incomplete card - summarizing again", s.Milestones);
        Assert.StartsWith("# Kurztest", File.ReadAllText(summary));
        Assert.True(File.Exists(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task SummarizeAsync_KeepsTheCompletePartOfACardTheGenerationCutOff()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        // the generation ran out of tokens right after the task: the task
        // list and the object stay open
        s.ModelRunner.LlamaOutput = CardStdout.Replace(" } ]\n}\n", " }\n", StringComparison.Ordinal);

        var summary = await s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Single(s.ModelRunner.Commands);
        Assert.Contains("1730000000: the summary card was cut off - keeping its complete part", s.Milestones);
        var card = SummaryCardParser.Parse(File.ReadAllText(Recordings.SummaryCardPath(s.RecordingsDir, "1730000000")));
        Assert.NotNull(card);
        Assert.Equal("Kurztest", card.Title);
        Assert.Equal("Blut abnehmen", Assert.Single(card.Tasks).Text);
        Assert.StartsWith("# Kurztest", File.ReadAllText(summary));
    }

    [Fact]
    public async Task ProcessItemsAsync_SkipsExistingTranscriptAndSummary()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(Recordings.SummaryPath(s.RecordingsDir, "1730000000"), "SUMMARY");

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        Assert.Empty(s.ModelRunner.Commands);
        Assert.Contains("1730000000: transcript already exists", s.Milestones);
        Assert.Contains("1730000000: summary already exists", s.Milestones);
    }

    // -- speaker attribution --------------------------------------------------------------

    private const string AttributedTranscript = "Speaker 1: Hallo\nSpeaker 2: Welt\n";

    /// <summary>The attributed transcript after its spelling correction (the correction fixed "Hallo" and "Welt").</summary>
    private const string CorrectedTranscript = "Speaker 1: Hello\nSpeaker 2: World\n";

    /// <summary>The whisper TSV next to a transcript (the per-line times).</summary>
    private static string TsvPath(string recordingsDir, string id) =>
        Path.ChangeExtension(Recordings.TranscriptPath(recordingsDir, id), null) + ".tsv";

    [Fact]
    public async Task AttributeSpeakersAsync_WithoutATranscriptThrows()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None));

        Assert.Equal("transcribe the recording first", exc.Hint);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_WithoutATokenThrows()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, cancellationToken: CancellationToken.None));

        Assert.Equal("no Hugging Face token for the speaker attribution", exc.Message);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_WithoutAudioThrows()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None));

        Assert.Equal("import the audio file first", exc.Hint);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_RerunsWhisperWhenTheTsvIsMissing()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, "a prompt", "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Equal("C:\\tools\\whisper.exe", s.ModelRunner.Commands[0][0]); // the re-transcription
        Assert.Contains(s.ModelRunner.Commands[1], c => c.EndsWith("diarize.py", StringComparison.Ordinal)); // then the driver
        Assert.Equal("--prompt", s.ModelRunner.Commands[0][^2]); // the prompt carries over
        Assert.Contains("1730000000: the transcript predates the timing output - re-transcribing ...", s.Milestones);
        Assert.Contains("1730000000: speakers attributed", s.Milestones);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_CancelledLiveRetranscriptionRestoresTheOriginalTranscript()
    {
        using var cts = new CancellationTokenSource();
        var updates = new List<LiveOutputUpdate>();
        using var s = new Setup(
            null,
            liveOutput: updates.Add,
            streaming: (_, _, stdout, _, _) =>
            {
                stdout!("[00:00:00.000 --> 00:00:01.000]  incomplete replacement");
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "ORIGINAL TRANSCRIPT");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Service.AttributeSpeakersAsync(
            "1730000000", s.Whisper, hfToken: "hf_1", cancellationToken: cts.Token));

        Assert.Equal(
            "ORIGINAL TRANSCRIPT",
            File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.Equal("ORIGINAL TRANSCRIPT", updates.Last(u => u.Kind == LiveOutputKind.Transcript).Text);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_RerunsWhisperWhenTheTsvHasNoLines()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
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
        using var s = new Setup(null, streaming: (cmd, _, _, line, _) =>
        {
            line!("whisper_print_progress_callback: progress = 100%");
            var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
            File.WriteAllText(baseName + ".txt", "TRANSCRIPT");
            File.WriteAllText(baseName + ".tsv", FakeModels.DefaultTsv);
            return (0, "", "");
        }, logLine: logLines.Add);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Contains("[whisper] whisper_print_progress_callback: progress = 100%", logLines);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_UsesTheExistingTsv()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Single(s.ModelRunner.Commands); // the driver only, no whisper
        Assert.Equal("C:\\pyannote\\python.exe", s.ModelRunner.Commands[0][0]);
        Assert.Equal("cpu", s.ModelRunner.PyannoteEnvironment!["PYANNOTE_DEVICE"]);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_PassesTheSpeakerCountToTheDriver()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        await s.Service.AttributeSpeakersAsync(
            "1730000000", s.Whisper, null, "hf_1", numSpeakers: 3, cancellationToken: CancellationToken.None);

        Assert.Equal("3", s.ModelRunner.PyannoteEnvironment!["PYANNOTE_NUM_SPEAKERS"]);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_RefreshesAnOutdatedDriverScript()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        // the Setup wrote an older driver; the run must bring it up to date
        Assert.NotEqual(Diarization.DriverScript, File.ReadAllText(s.PyannoteScript));

        await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(Diarization.DriverScript, File.ReadAllText(s.PyannoteScript));
        Assert.Contains("1730000000: updated the speaker attribution driver", s.Milestones);
    }

    [Theory]
    [InlineData("cuda", true, false, false)]
    [InlineData("directml", false, true, false)]
    [InlineData("directml", false, false, true)]
    public async Task AttributeSpeakersAsync_UsesTheSelectedGpu(
        string expected, bool nvidia, bool amd, bool intel)
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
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
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        var transcript = await s.Service.AttributeSpeakersAsync(
            "1730000000", s.Whisper, null, "hf_1", vad: new VadSettings(), cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Single(s.ModelRunner.Commands); // the TSV is present: the driver only, no whisper
    }

    [Fact]
    public async Task AttributeSpeakersAsync_UsesTheExistingDiarization()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);
        AppState.SaveFileSettings("1730000000", new FileSettings()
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
    public async Task AttributeSpeakersAsync_KeepsTheCorrectedTranscriptOnAResumedRun()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);
        // the transcript was attributed and then corrected: its raw copy holds
        // the attributed text the correction started from
        MarkCorrected(s.RecordingsDir, "1730000000", CorrectedTranscript);

        await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);
        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        // the relabel reproduces the raw copy: the corrected transcript is its newer version and stays
        Assert.Equal(CorrectedTranscript, File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.Empty(s.ModelRunner.Commands); // a resumed run does not correct the same text again
        Assert.Contains("1730000000: transcript already corrected", s.Milestones);
    }

    /// <summary>
    /// Gives the recording the files of an attributed and spelling-corrected
    /// transcript: the corrected text as the transcript (two minutes ago) and
    /// the attributed text it started from as the raw copy (one minute ago).
    /// </summary>
    private static void MarkCorrected(string recordingsDir, string id, string corrected)
    {
        var transcript = Recordings.TranscriptPath(recordingsDir, id);
        var raw = Recordings.RawTranscriptPath(recordingsDir, id);
        WriteRecordingFile(transcript, corrected);
        WriteRecordingFile(raw, AttributedTranscript);
        File.SetLastWriteTimeUtc(transcript, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(raw, DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task RelabelSpeakers_CorrectsTheRelabeledTranscriptAgainWhenTheNamesChanged()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);
        MarkCorrected(s.RecordingsDir, "1730000000", CorrectedTranscript);
        AppState.SaveFileSettings("1730000000", new FileSettings()
        {
            Speakers = new Dictionary<string, string>
            {
                ["SPEAKER_00"] = "Anna",
                ["SPEAKER_01"] = "Ben",
            },
        }, s.BaseDir);

        s.Service.RelabelSpeakers("1730000000");
        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        // the new names differ from the ones the correction started from: the
        // uncorrected text with them is written and corrected again
        Assert.Single(s.ModelRunner.Commands);
        Assert.Contains("1730000000: transcript corrected", s.Milestones);
    }

    [Fact]
    public async Task RelabelSpeakers_KeepsTheCorrectedTranscriptWhenTheNamesDidNotChange()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);
        MarkCorrected(s.RecordingsDir, "1730000000", CorrectedTranscript);

        s.Service.RelabelSpeakers("1730000000");
        await s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(CorrectedTranscript, File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.Empty(s.ModelRunner.Commands);
        Assert.Contains("1730000000: transcript already corrected", s.Milestones);
    }

    [Fact]
    public void RelabelSpeakers_WritesAMissingTranscript()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);
        WriteRecordingFile(Recordings.RawTranscriptPath(s.RecordingsDir, "1730000000"), AttributedTranscript);

        var transcript = s.Service.RelabelSpeakers("1730000000");

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
    }

    [Fact]
    public void SpeakerNames_ReturnsTheSavedNamesOrNull()
    {
        using var s = new Setup(null);
        Assert.Null(s.Service.SpeakerNames("1730000000"));
        AppState.SaveFileSettings("1730000000", new FileSettings()
        {
            Speakers = new Dictionary<string, string> { ["SPEAKER_00"] = "Anna" },
        }, s.BaseDir);
        Assert.Equal("Anna", s.Service.SpeakerNames("1730000000")!["SPEAKER_00"]);
    }

    [Fact]
    public void SpeakersNeedNames_OnlyWhenASpeakerHasNoSavedName()
    {
        using var s = new Setup(null);
        // no attribution sidecars: nothing to name
        Assert.False(s.Service.SpeakersNeedNames("1730000000"));

        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);

        // attributed, but nothing saved yet
        Assert.True(s.Service.SpeakersNeedNames("1730000000"));

        // only one of the two speakers named
        AppState.SaveFileSettings("1730000000", new FileSettings()
        {
            Speakers = new Dictionary<string, string> { ["SPEAKER_00"] = "Anna" },
        }, s.BaseDir);
        Assert.True(s.Service.SpeakersNeedNames("1730000000"));

        // every speaker named
        AppState.SaveFileSettings("1730000000", new FileSettings()
        {
            Speakers = new Dictionary<string, string>
            {
                ["SPEAKER_00"] = "Anna",
                ["SPEAKER_01"] = "Ben",
            },
        }, s.BaseDir);
        Assert.False(s.Service.SpeakersNeedNames("1730000000"));
    }

    [Fact]
    public void SpeakerProfiles_ReturnsTheProfilesOfAnAttributedRecording()
    {
        using var s = new Setup(null);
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
        using var s = new Setup(null);
        Assert.Empty(s.Service.SpeakerProfiles("1730000000"));
    }

    [Fact]
    public void RelabelSpeakers_RewritesTheTranscriptWithTheSavedNames()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "Speaker 1: Hallo\nSpeaker 2: Welt\n");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        WriteRecordingFile(Diarization.RtFileFor(s.RecordingsDir, "1730000000"), s.ModelRunner.PyannoteRttm);
        AppState.SaveFileSettings("1730000000", new FileSettings()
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
        using var s = new Setup(null);
        var exc = Assert.Throws<ProcessingException>(() => s.Service.RelabelSpeakers("1730000000"));
        Assert.Equal("run the transcription with speaker attribution first", exc.Hint);
    }

    [Theory]
    [InlineData("cpu", Diarization.ModelId)]
    [InlineData("directml", Diarization.ModelId)]
    public async Task AttributeSpeakersAsync_AFailedDriverRunThrowsWithTheTokenHint(string device, string model)
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        s.ModelRunner.PyannoteError = "401 Unauthorized: token rejected";
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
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
        var audio = Recordings.AudioPath(dir.Path, "1730000000");
        WriteRecordingFile(audio, "wav");
        WriteRecordingFile(Recordings.TranscriptPath(dir.Path, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(dir.Path, "1730000000"), models.WhisperTsv);

        var transcript = await service.AttributeSpeakersAsync(
            "1730000000", Models.WhisperModels[0], null, "hf", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
    }

    [Fact]
    public async Task AttributeSpeakersAsync_ProvisionsTheToolchainWhenMissing()
    {
        // a progress listener makes the run stream its stage lines, so the
        // streaming seam (not the plain runner) serves the driver
        using var s = new Setup(
            null,
            progress: _ => { },
            lineStreaming: (cmd, _, _, _, _) =>
            {
                File.WriteAllText(
                    cmd[^1],
                    "SPEAKER rec 1 0.000 2.000 <NA> <NA> SPEAKER_00 <NA> <NA>\n" +
                    "SPEAKER rec 1 2.000 2.000 <NA> <NA> SPEAKER_01 <NA> <NA>\n");
                return (0, "", "");
            });
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        var transcript = await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Contains(s.Milestones, m => m.StartsWith("pyannote is not installed yet - setting it up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AttributeSpeakersAsync_AFailedProvisioningThrows()
    {
        using var s = new Setup(null);
        s.PyannoteEnsureFails = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None));

        Assert.Equal("pyannote could not be installed", exc.Message);
    }

    [Fact]
    public async Task ProcessItemsAsync_AttributesSpeakersWhenEnabled()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama,
            attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        Assert.Equal(AttributedTranscript, File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.True(File.Exists(Recordings.SummaryPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task ProcessItemsAsync_NamesSpeakersBeforeCorrectionAndSummary()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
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
                Assert.Equal(AttributedTranscript, File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, id)));
                Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
                File.WriteAllText(Recordings.TranscriptPath(s.RecordingsDir, id), "NAMED TRANSCRIPT");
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
    public async Task ProcessItemsAsync_DoesNotAskAgainWhenEverySpeakerIsNamed()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        AppState.SaveFileSettings("1730000000", new FileSettings()
        {
            Speakers = new Dictionary<string, string>
            {
                ["SPEAKER_00"] = "Anna",
                ["SPEAKER_01"] = "Ben",
            },
        }, s.BaseDir);
        var asked = false;

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama,
            attributeSpeakers: true, hfToken: "hf_1",
            nameSpeakers: (_, _) =>
            {
                asked = true;
                return Task.CompletedTask;
            },
            cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        Assert.False(asked); // the attribution step relabeled with the saved names
        Assert.Equal("Anna: Hallo\nBen: Welt\n", File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.Contains("1730000000: speakers already named - keeping the saved names", s.Milestones);
        Assert.DoesNotContain("1730000000: assign speaker names", s.Milestones);
    }

    [Fact]
    public async Task ProcessItemsAsync_AsksAgainWhileASpeakerIsStillUnnamed()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        AppState.SaveFileSettings("1730000000", new FileSettings()
        {
            Speakers = new Dictionary<string, string> { ["SPEAKER_00"] = "Anna" },
        }, s.BaseDir);
        var named = new List<string>();

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama,
            attributeSpeakers: true, hfToken: "hf_1",
            nameSpeakers: (id, _) =>
            {
                named.Add(id);
                return Task.CompletedTask;
            },
            cancellationToken: CancellationToken.None);

        Assert.Equal("1730000000", Assert.Single(named));
        Assert.Contains("1730000000: assign speaker names", s.Milestones);
        Assert.Equal("Anna: Hallo\nSpeaker 2: Welt\n", File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task ProcessItemsAsync_DoesNotAttributeByDefault()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var done = await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(1, done);
        Assert.Equal("TRANSCRIPT", File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.DoesNotContain(s.ModelRunner.Commands, c => c.Contains("diarize.py"));
    }

    [Fact]
    public async Task ProcessItemsAsync_UsesThePerItemLanguage()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Language: "de")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        var whisperCommand = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal("de", whisperCommand[Array.IndexOf(whisperCommand, "-l") + 1]);
    }

    [Fact]
    public async Task ProcessItemsAsync_WithoutALanguageUsesAuto()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        var whisperCommand = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal("auto", whisperCommand[Array.IndexOf(whisperCommand, "-l") + 1]);
    }

    [Fact]
    public async Task ProcessItemsAsync_PassesThePerItemVadSettings()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")], s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        var whisperCommand = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.DoesNotContain("--vad", whisperCommand);
        Assert.DoesNotContain("--vad-model", whisperCommand);
    }

    [Fact]
    public async Task ProcessItemsAsync_NonEnglishItemSummarizesWithTheMultilingualModel()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var system = new SystemInfo("windows", "x86_64", 8, 16L * 1024 * 1024 * 1024, []);

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Language: "de")],
            s.Whisper, s.Llama, system: system, cancellationToken: CancellationToken.None);

        // 16 GiB RAM -> the biggest Qwen3 that fits (8B); s.Llama is the English-centric default
        var llamaCommand = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Contains("Qwen3-8B-Q4_K_M.gguf", llamaCommand);
    }

    [Fact]
    public async Task ProcessItemsAsync_NonEnglishItemKeepsTheSelectedQwenQuantization()
    {
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "b12969"));
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var system = new SystemInfo("windows", "x86_64", 8, 32L * 1024 * 1024 * 1024, []);
        var selected = Models.LlamaModels.Single(m => m.Name.EndsWith("IQ3_XXS", StringComparison.Ordinal));
        var recommendedInstead = Models.LlamaForLanguage(system, "cpu", "de");
        Assert.NotNull(recommendedInstead);
        Assert.NotEqual(selected.File, recommendedInstead.File);

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Language: "de")],
            s.Whisper, selected, system: system, cancellationToken: CancellationToken.None);

        var llamaCommand = s.ModelRunner.Commands.Single(c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.Contains(selected.File, llamaCommand);
        Assert.DoesNotContain(recommendedInstead.File, llamaCommand);
    }

    [Fact]
    public async Task ProcessItemsAsync_EnglishAndAutoItemsKeepTheRunWideLlama()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000002"), "wav");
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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000002"), "wav");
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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000002"), "wav");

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
        // both runs get the fixed card schema (in the default summary language);
        // only the second adds its instructions
        var defaultPrompt = SummaryCardPrompt.Build(
            language: SummaryCardPrompt.LanguageName(null, CultureInfo.CurrentUICulture));
        Assert.Contains(defaultPrompt, s.ModelRunner.Prompts[0]);
        Assert.DoesNotContain("Additional instructions:", s.ModelRunner.Prompts[0]);
        Assert.Contains(defaultPrompt, s.ModelRunner.Prompts[1]);
        Assert.Contains("Summarize only the decisions.", s.ModelRunner.Prompts[1]);
    }

    [Fact]
    public async Task ProcessItemsAsync_WritesTheCardInTheChosenSummaryLanguage()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000002"), "wav");

        await s.Service.ProcessItemsAsync(
            [
                new RecordingService.WorkItem("1730000001", "local", SummaryLanguage: "en"),
                new RecordingService.WorkItem("1730000002", "local"),
            ],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Contains(SummaryCardPrompt.Schema("English"), s.ModelRunner.Prompts[0]);
        Assert.Contains("- Write the card in English (including the two headings).", s.ModelRunner.Prompts[0]);
        Assert.Contains("\"next_steps_heading\": \"short heading for the next steps, in English\"", s.ModelRunner.Prompts[0]);
        // without a choice the default applies: the operating system's language
        Assert.Contains(
            SummaryCardPrompt.Schema(SummaryCardPrompt.LanguageName(null, CultureInfo.CurrentUICulture)),
            s.ModelRunner.Prompts[1]);
    }

    [Fact]
    public async Task ProcessItemsAsync_PerItemAttributionOverridesTheRunWideFlag()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000002"), "wav");

        // the run says no, the item says yes -> attribute
        await s.Service.ProcessItemsAsync(
            [
                new RecordingService.WorkItem("1730000001", "local", AttributeSpeakers: true),
                new RecordingService.WorkItem("1730000002", "local", AttributeSpeakers: false),
            ],
            s.Whisper, s.Llama, attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000001")));
        Assert.Equal("TRANSCRIPT", File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000002")));
        var diarizations = s.ModelRunner.Commands
            .Where(c => c.Any(x => x.EndsWith("diarize.py", StringComparison.Ordinal))).ToList();
        Assert.Single(diarizations);
    }

    [Fact]
    public async Task ProcessItemsAsync_EnhancesOnlyTheItemsThatAskAndTranscribesTheEnhancedCopy()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000001"), "wav");
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000002"), "wav");

        var done = await s.Service.ProcessItemsAsync(
            [
                new RecordingService.WorkItem("1730000001", "local", AudioEnhance: true),
                new RecordingService.WorkItem("1730000002", "local"),
            ],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.Equal(2, done);
        var enhanced = Recordings.EnhancedAudioPath(s.RecordingsDir, "1730000001");
        Assert.True(File.Exists(enhanced));
        Assert.False(File.Exists(Recordings.EnhancedAudioPath(s.RecordingsDir, "1730000002")));
        var enhance = s.ModelRunner.Commands.First(c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
        var whisperCommands = s.ModelRunner.Commands
            .Where(c => Path.GetFileNameWithoutExtension(c[0]) == "whisper").ToList();
        Assert.Equal(enhanced, whisperCommands[0][Array.IndexOf(whisperCommands[0], "-f") + 1]);
        Assert.Equal(Recordings.AudioPath(s.RecordingsDir, "1730000002"),
            whisperCommands[1][Array.IndexOf(whisperCommands[1], "-f") + 1]); // the original
        // the enhancement ran before the transcription
        Assert.True(s.ModelRunner.Commands.IndexOf(enhance)
            < s.ModelRunner.Commands.IndexOf(whisperCommands[0]));
    }

    [Fact]
    public async Task ProcessItemsAsync_AttributionRunsOnTheEnhancedAudio()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem(
                "1730000000", "local", AttributeSpeakers: true, AudioEnhance: true)],
            s.Whisper, s.Llama, attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        var pyannote = s.ModelRunner.Commands.Single(
            c => c.Any(x => x.EndsWith("diarize.py", StringComparison.Ordinal)));
        Assert.Contains(Recordings.EnhancedAudioPath(s.RecordingsDir, "1730000000"), pyannote);
    }

    [Fact]
    public async Task ProcessItemsAsync_CorrectsTheSpellingBetweenAttributionAndSummary()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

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
            File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.Contains("1730000000: transcript corrected", s.Milestones);
    }

    [Fact]
    public async Task ProcessItemsAsync_WithoutSpellingRunsNoCorrection()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local")],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        // only the summary ran llama
        Assert.Single(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "llama");
        Assert.DoesNotContain(s.ModelRunner.Prompts, p => p.Contains("Correct the spelling", StringComparison.Ordinal));
        Assert.False(File.Exists(Recordings.RawTranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task ProcessItemsAsync_ReportsEveryStepBeforeItRuns()
    {
        List<ProcessingStepUpdate> steps = [];
        using var s = new Setup(null, stepStarted: steps.Add);
        s.PyannoteInstalled = true;
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "mp3");
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [
                new RecordingService.WorkItem("talk", "local", SourceFile: source, AudioEnhance: true,
                    AttributeSpeakers: true, Spelling: new RecordingService.SpellingSettings(s.Llama, "Osteochondrom")),
                new RecordingService.WorkItem("1730000000", "local"),
            ],
            s.Whisper, s.Llama, attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        // every optional step of the first recording (the import with the id
        // the file name implies), then the second one without the item
        // overrides (the run-wide attribution still applies to it)
        Assert.Equal(
            [
                ("talk", ProcessingStep.Import),
                ("talk", ProcessingStep.Enhance),
                ("talk", ProcessingStep.Transcribe),
                ("talk", ProcessingStep.Attribute),
                ("talk", ProcessingStep.Correct),
                ("talk", ProcessingStep.Summarize),
                ("1730000000", ProcessingStep.Transcribe),
                ("1730000000", ProcessingStep.Attribute),
                ("1730000000", ProcessingStep.Summarize),
            ],
            steps.Select(u => (u.RecordingId, u.Step)));
    }

    [Fact]
    public void ProcessItemsAsync_ReportsNoStepsWithoutAListener()
    {
        // the default service has no step listener: the run stays silent
        using var s = new Setup(null);
        Assert.Null(s.Service.StepStarted);
    }

    [Fact]
    public async Task ProcessItemsAsync_CorrectionUsesTheItemModelAndTheSummaryTheRunModel()
    {
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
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
        using var s = new Setup(null);
        s.ModelRunner.FfmpegError = "invalid data";
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(
            () => s.Service.ProcessItemsAsync(
                [new RecordingService.WorkItem("1730000000", "local", AudioEnhance: true)],
                s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.Contains("ffmpeg failed", exc.Message);
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
    }

    [Fact]
    public async Task ImportAndProcessAsync_AttributesSpeakersWhenEnabled()
    {
        using var s = new Setup(null);
        s.PyannoteInstalled = true;
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var id = await s.Service.ImportAndProcessAsync(source, s.Whisper, s.Llama,
            attributeSpeakers: true, hfToken: "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal("talk", id);
        Assert.Equal(AttributedTranscript, File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, id)));
        Assert.True(File.Exists(Recordings.SummaryPath(s.RecordingsDir, id)));
    }

    [Fact]
    public async Task ImportAndProcessAsync_EnhancesTheAudioWhenRequested()
    {
        using var s = new Setup(null);
        var source = Path.Combine(s.BaseDir, "talk.mp3");
        File.WriteAllText(source, "MP3");

        var id = await s.Service.ImportAndProcessAsync(source, s.Whisper, s.Llama, audioEnhance: true, cancellationToken: CancellationToken.None);

        var enhanced = Recordings.EnhancedAudioPath(s.RecordingsDir, id);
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
    public async Task TranscribeAsync_CancellationLeavesNoTranscriptAndARerunProcessesIt()
    {
        var cancel = true;
        using var s = new Setup(null, streaming: (cmd, _, _, line, _) =>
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
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000001"), "wav");

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.TranscribeAsync("1730000001", s.Whisper, cancellationToken: cts.Token));
        Assert.False(File.Exists(Recordings.TranscriptPath(s.RecordingsDir, "1730000001")));

        cancel = false;
        var transcript = await s.Service.TranscribeAsync("1730000001", s.Whisper, cancellationToken: cts.Token);
        Assert.Equal("TRANSCRIPT", File.ReadAllText(transcript));
    }

    [Fact]
    public async Task EnhanceAudioAsync_CancellationLeavesNoEnhancedAudio()
    {
        using var s = new Setup(null, lineStreaming: (cmd, _, _, _, _) =>
        {
            File.WriteAllText(cmd[^1], "flac");
            throw new OperationCanceledException();
        });
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.EnhanceAudioAsync("1730000000", cancellationToken: cts.Token));
        Assert.False(File.Exists(Recordings.EnhancedAudioPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task SummarizeAsync_CancellationLeavesNoSummary()
    {
        using var s = new Setup(null, lineStreaming: (_, _, _, _, _) => throw new OperationCanceledException());
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.SummarizeAsync("1730000000", s.Llama, cancellationToken: cts.Token));
        Assert.False(File.Exists(Recordings.SummaryPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task CorrectTranscriptAsync_CancellationLeavesNoRawCopy()
    {
        using var s = new Setup(null, lineStreaming: (_, _, _, _, _) => throw new OperationCanceledException());
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "helo wrld");
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.CorrectTranscriptAsync("1730000000", s.Llama, cancellationToken: cts.Token));
        Assert.False(File.Exists(Recordings.RawTranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task AttributeSpeakersAsync_CancellationLeavesNoRttm()
    {
        using var s = new Setup(null, lineStreaming: (cmd, _, _, _, _) =>
        {
            File.WriteAllText(cmd[^1], "SPEAKER rec 1 0.000 2.000 <NA> <NA> SPEAKER_00 <NA> <NA>\n");
            throw new OperationCanceledException();
        });
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: cts.Token));
        Assert.False(File.Exists(Diarization.RtFileFor(s.RecordingsDir, "1730000000")));
    }

    private static readonly string[] DiarizationStages = ["segmentation", "embeddings", "clustering", "diarization"];

    [Fact]
    public async Task AttributeSpeakersAsync_ReportsTheDiarizationStagesAsProgress()
    {
        var progressValues = new List<double?>();
        using var s = new Setup(
            null,
            progress: progressValues.Add,
            lineStreaming: (cmd, _, _, onStderrLine, _) =>
            {
                foreach (var stage in DiarizationStages)
                {
                    onStderrLine!($"pyannote stage: {stage}\n");
                }

                File.WriteAllText(cmd[^1], "SPEAKER rec 1 0.000 2.000 <NA> <NA> SPEAKER_00 <NA> <NA>\n");
                return (0, "", "");
            });
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);

        await s.Service.AttributeSpeakersAsync("1730000000", s.Whisper, null, "hf_1", cancellationToken: CancellationToken.None);

        // indeterminate until the first stage, then the stage boundaries
        Assert.Equal([null, 45.0, 90.0, 95.0, 100.0], progressValues);
        Assert.Contains("1730000000: computing speaker embeddings ...", s.Milestones);
        Assert.Contains("1730000000: clustering speakers ...", s.Milestones);
        Assert.Contains("1730000000: building the speaker timeline ...", s.Milestones);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_WithACancellableTokenUsesTheStreamingSeam()
    {
        var rttm = "SPEAKER rec 1 0.000 2.000 <NA> <NA> SPEAKER_00 <NA> <NA>\nSPEAKER rec 1 2.000 2.000 <NA> <NA> SPEAKER_01 <NA> <NA>\n";
        using var s = new Setup(null, lineStreaming: (cmd, _, _, _, _) =>
        {
            File.WriteAllText(cmd[^1], rttm);
            return (0, "", "");
        });
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "TRANSCRIPT");
        WriteRecordingFile(TsvPath(s.RecordingsDir, "1730000000"), s.ModelRunner.WhisperTsv);
        using var cts = new CancellationTokenSource();
        var transcript = await s.Service.AttributeSpeakersAsync(
            "1730000000", s.Whisper, null, "hf_1", cancellationToken: cts.Token);
        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
    }

    [Fact]
    public async Task ImportAsync_CancellationLeavesNoFlac()
    {
        using var s = new Setup(null, lineStreaming: (cmd, _, _, _, _) =>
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
        using var s = new Setup(null);
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => s.Service.ProcessItemsAsync(
                [new RecordingService.WorkItem("1730000000", "local")],
                s.Whisper, s.Llama, cancellationToken: cts.Token));
        Assert.Empty(s.ModelRunner.Commands);
    }

    [Fact]
    public async Task SummarizeAsync_Qwen4RejectsAnOldLocalRuntime()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/transcript.txt", "Das Transkript");
        var service = CreateService(dir, version: "b12675");
        var qwen4 = Models.LlamaModels.Single(m => m.Name.Contains("IQ4_XS", StringComparison.Ordinal));

        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            service.SummarizeAsync("rec", qwen4, cancellationToken: CancellationToken.None));

        Assert.Contains("b12969", exc.Message);
        Assert.Contains("update llama.cpp", exc.Hint);
        Assert.False(File.Exists(Recordings.SummaryPath(dir.Path, "rec")));
    }

    [Fact]
    public async Task SummarizeAsync_Qwen4WithAnUnknownRuntimeVersionRejects()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/transcript.txt", "Das Transkript");
        var service = CreateService(dir, version: null);
        var qwen4 = Models.LlamaModels.Single(m => m.Name.Contains("IQ4_XS", StringComparison.Ordinal));

        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            service.SummarizeAsync("rec", qwen4, cancellationToken: CancellationToken.None));

        Assert.Contains("(installed: unknown)", exc.Message);
        Assert.Contains("update llama.cpp", exc.Hint);
        Assert.False(File.Exists(Recordings.SummaryPath(dir.Path, "rec")));
    }

    [Fact]
    public async Task SummarizeAsync_Qwen4RejectsOldRuntimeThroughDefaultProvisioning()
    {
        // without seams the service checks the installed tool itself
        using var dir = new TempDir();
        dir.CreateFile("rec/transcript.txt", "Das Transkript");
        dir.CreateFile("tools/llama/llama-cli.exe", "");
        dir.CreateFile("tools/llama/manifest.json", """{"version": "b12675"}""");
        var service = new RecordingService(dir.Path, dir.Path);
        var qwen4 = Models.LlamaModels.Single(m => m.Name.Contains("IQ4_XS", StringComparison.Ordinal));

        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            service.SummarizeAsync("rec", qwen4, cancellationToken: CancellationToken.None));

        Assert.Contains("b12675", exc.Message);
        Assert.Contains("update llama.cpp", exc.Hint);
    }

    [Fact]
    public async Task SummarizeAsync_Qwen4ReceivesItsRuntimeProfile()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/transcript.txt", "Das Transkript");
        var commands = new List<string[]>();
        var service = CreateService(dir, commands: commands);
        var qwen4 = Models.LlamaModels.Single(m => m.Name.Contains("IQ4_XS", StringComparison.Ordinal));

        await service.SummarizeAsync("rec", qwen4, cancellationToken: CancellationToken.None);

        var command = Assert.Single(commands);
        Assert.Equal("qwen4", qwen4.RuntimeProfile);
        Assert.Contains("--lazy-mode", command);
        Assert.Contains("--reasoning", command);
        Assert.Equal("SUMMARY TEXT\n", File.ReadAllText(Recordings.SummaryPath(dir.Path, "rec")));
    }

    /// <summary>
    /// A service whose llama reports the given version (a fake runner that
    /// answers with a summary; every other seam is the default).
    /// </summary>
    private static RecordingService CreateService(TempDir dir, string? version = "b12969", List<string[]>? commands = null) =>
        new(dir.Path, dir.Path, seams: new RecordingService.RecordingServiceSeams
        {
            CheckTool = _ => new ToolStatus(Tools.Llama, true, Version: version),
            Runner = (command, _, _) =>
            {
                commands?.Add(command);
                return (0, LlamaStdout);
            },
            EnsureModel = (model, _) => Task.FromResult(model.File),
            FindTool = spec => spec.Name,
        });

    // -- Transcribe 2 (the optional speech recognition engine a profile selects) ----------

    /// <summary>A fake llama-server and its transcription endpoint: answers every chunk with the next text.</summary>
    private sealed class FakeTranscribe2(params string[] texts)
    {
        public List<string[]> Commands { get; } = [];

        public List<byte[]> Bodies { get; } = [];

        public bool Disposed { get; private set; }

        public Action<string>? Log { get; private set; }

        public Transcribe2Seams Seams(Action? onRequest = null) => new()
        {
            Start = (command, log) =>
            {
                Commands.Add(command);
                Log = log;
                log("llama-server loading the model ...");
                return new Handle(this);
            },
            Http = (url, body, contentType, cancellationToken) =>
            {
                if (url.AbsolutePath == "/health")
                {
                    return Task.FromResult((200, "{\"status\":\"ok\"}"));
                }

                onRequest?.Invoke();
                cancellationToken.ThrowIfCancellationRequested(); // like the real client, a cancelled request fails
                Bodies.Add(body!);
                var text = texts[Math.Min(Bodies.Count - 1, texts.Length - 1)];
                return Task.FromResult((200, System.Text.Json.JsonSerializer.Serialize(new { text, usage = new { output_tokens = 3 } })));
            },
        };

        private sealed class Handle(FakeTranscribe2 owner) : IDisposable
        {
            public void Dispose() => owner.Disposed = true;
        }
    }

    [Fact]
    public async Task ProcessItemsAsync_Transcribe2ProfileTranscribesThroughTheServerInsteadOfWhisper()
    {
        var fake = new FakeTranscribe2("Guten Tag.", "Wie geht es?");
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "b13539"), transcribe2: fake.Seams());
        s.InstallLlamaServer();
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Language: "de", Transcriber: Transcribe2.Engine)],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None);

        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Equal("Guten Tag.\nWie geht es?\n", File.ReadAllText(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.Equal(
            "start\tend\tspeaker\ttext\n0.480\t2.580\t\tGuten Tag.\n3.060\t5.160\t\tWie geht es?\n",
            File.ReadAllText(TsvPath(s.RecordingsDir, "1730000000")));
        // the catalog's default model (no run model was given), its server stopped at the end
        var server = fake.Commands.Single();
        Assert.Equal(Path.Combine(s.BaseDir, "tools", "llama", "llama-server.exe"), server[0]);
        Assert.Equal(["-m", Setup.Transcribe.File, "--mmproj", Setup.Transcribe.AdditionalFiles[0]], server[1..5]);
        Assert.Equal("--host", server[5]);
        Assert.Equal("127.0.0.1", server[6]);
        Assert.Equal(["-t", Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture)], server[^2..]);
        Assert.True(fake.Disposed);
        Assert.Equal(2, fake.Bodies.Count);
        Assert.Contains("name=\"language\"\r\n\r\nde\r\n", Encoding.UTF8.GetString(fake.Bodies[0]));
        Assert.Contains("transcribing 1730000000.wav with Transcribe 2 (Transcribe 2) ...", s.Milestones);
    }

    [Fact]
    public async Task TranscribeAsync_Transcribe2LogsTheServerSLinesWithTheToolPrefix()
    {
        var fake = new FakeTranscribe2("Hallo");
        var logLines = new List<string>();
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "b13539"),
            logLine: logLines.Add, transcribe2: fake.Seams());
        s.InstallLlamaServer();
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await s.Service.TranscribeAsync("1730000000", Setup.Transcribe, cancellationToken: CancellationToken.None);

        Assert.Equal(["[transcribe2] llama-server loading the model ..."], logLines);
    }

    [Fact]
    public async Task ProcessItemsAsync_Transcribe2ItemUsesTheRunsTranscribeModel()
    {
        var fake = new FakeTranscribe2("Hallo");
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "v1.2.0"), transcribe2: fake.Seams());
        s.InstallLlamaServer();
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        var nano = Models.TranscribeModels[1];

        await s.Service.ProcessItemsAsync(
            [
                new RecordingService.WorkItem("1730000000", "local", Transcriber: Transcribe2.Engine),
                new RecordingService.WorkItem("1730000000", "local"),
            ],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None, transcribe: nano);

        Assert.Equal(["-m", nano.File, "--mmproj", nano.AdditionalFiles[0]], fake.Commands.Single()[1..5]);
        Assert.Single(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "ffmpeg");
    }

    [Fact]
    public async Task ProcessItemsAsync_Transcribe2WithAnUnsupportedLanguageFailsWithTheWhisperHint()
    {
        var fake = new FakeTranscribe2("Hallo");
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "b13539"), transcribe2: fake.Seams());
        s.InstallLlamaServer();
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Language: "cs", Transcriber: Transcribe2.Engine)],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.Equal("select the whisper transcriber for this profile (it handles every language)", exc.Hint);
        Assert.Empty(fake.Commands);
        Assert.False(File.Exists(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
    }

    [Fact]
    public async Task ProcessItemsAsync_Transcribe2NeedsTheLlamaServer()
    {
        var fake = new FakeTranscribe2("Hallo");
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "b13539"), transcribe2: fake.Seams());
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Transcriber: Transcribe2.Engine)],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.StartsWith($"the llama-server of llama.cpp {LlamaRuntime.MinimumTranscribe2Build} or v1.2.0+ is required for Transcribe 2 (installed: b13539)", exc.Message);
        Assert.Equal("update llama.cpp in the settings (the Llama or the Transcribe 2 section)", exc.Hint);
        Assert.Empty(fake.Commands);
    }

    [Fact]
    public async Task ProcessItemsAsync_Transcribe2NeedsANewerLlamaCpp()
    {
        var fake = new FakeTranscribe2("Hallo");
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "b12969"), transcribe2: fake.Seams());
        s.InstallLlamaServer();
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Transcriber: Transcribe2.Engine)],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.EndsWith("(installed: b12969)", exc.Message, StringComparison.Ordinal);
        Assert.Empty(fake.Commands);
    }

    [Fact]
    public async Task ProcessItemsAsync_Transcribe2WithAnUnknownLlamaCppVersionFails()
    {
        var fake = new FakeTranscribe2("Hallo");
        using var s = new Setup(null, transcribe2: fake.Seams());
        s.InstallLlamaServer();
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Transcriber: Transcribe2.Engine)],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.EndsWith("(installed: unknown)", exc.Message, StringComparison.Ordinal);
        Assert.Empty(fake.Commands);
    }

    [Fact]
    public async Task AttributeSpeakersAsync_RerunsTranscribe2WhenTheTsvIsMissing()
    {
        var fake = new FakeTranscribe2("Hallo", "Welt");
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "b13539"), transcribe2: fake.Seams());
        s.InstallLlamaServer();
        s.PyannoteInstalled = true;
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");
        WriteRecordingFile(Recordings.TranscriptPath(s.RecordingsDir, "1730000000"), "OLD TRANSCRIPT");

        var transcript = await s.Service.AttributeSpeakersAsync(
            "1730000000", Setup.Transcribe, null, "hf_1", cancellationToken: CancellationToken.None);

        Assert.Equal(AttributedTranscript, File.ReadAllText(transcript));
        Assert.Single(fake.Commands);
        Assert.DoesNotContain(s.ModelRunner.Commands, c => Path.GetFileNameWithoutExtension(c[0]) == "whisper");
        Assert.Contains("1730000000: the transcript predates the timing output - re-transcribing ...", s.Milestones);
    }

    [Fact]
    public async Task ProcessItemsAsync_Transcribe2DecodeFailureFails()
    {
        var fake = new FakeTranscribe2("Hallo");
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "b13539"), transcribe2: fake.Seams());
        s.InstallLlamaServer();
        s.ModelRunner.DecodeError = "broken audio";
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Transcriber: Transcribe2.Engine)],
            s.Whisper, s.Llama, cancellationToken: CancellationToken.None));

        Assert.Equal("could not decode the audio for Transcribe 2 (exit code 1): broken audio", exc.Message);
        Assert.Empty(fake.Commands);
    }

    [Fact]
    public async Task ProcessItemsAsync_CancelledTranscribe2LeavesNoTranscript()
    {
        using var cts = new CancellationTokenSource();
        var fake = new FakeTranscribe2("Hallo");
        using var s = new Setup(
            null, checkTool: _ => new ToolStatus(Tools.Llama, true, Version: "b13539"),
            transcribe2: fake.Seams(onRequest: cts.Cancel));
        s.InstallLlamaServer();
        WriteRecordingFile(Recordings.AudioPath(s.RecordingsDir, "1730000000"), "wav");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Service.ProcessItemsAsync(
            [new RecordingService.WorkItem("1730000000", "local", Transcriber: Transcribe2.Engine)],
            s.Whisper, s.Llama, cancellationToken: cts.Token));

        Assert.True(fake.Disposed);
        Assert.False(File.Exists(Recordings.TranscriptPath(s.RecordingsDir, "1730000000")));
        Assert.False(File.Exists(TsvPath(s.RecordingsDir, "1730000000")));
    }
}
