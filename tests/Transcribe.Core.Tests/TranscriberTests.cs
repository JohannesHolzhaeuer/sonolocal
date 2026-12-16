using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class TranscriberTests
{
    private static readonly string[] ExpectedAutoCommand =
        ["whisper-cli", "-m", "model.bin", "-f", "a.wav", "-l", "auto", "-otxt", "-oj", "-of", "out/transcript", "-t", "8", "--max-context", "0"];
    private static readonly string[] ExpectedPromptCommand =
    [
        "whisper-cli", "-m", "model.bin", "-f", "a.wav", "-l", "auto", "-otxt", "-oj", "-of", "out/transcript",
        "-t", "8", "--max-context", "0", "--prompt", "This is a doctor appointment. Frequently used terms: osteochondroma.",
    ];
    private static readonly string[] ExpectedProgressCommand =
    [
        "whisper-cli", "-m", "model.bin", "-f", "a.wav", "-l", "auto", "-otxt", "-oj", "-of", "out/transcript",
        "-t", "8", "--max-context", "0", "--prompt", "This is a team meeting.", "--print-progress",
    ];
    private static readonly string[] ExpectedVadCommand =
    [
        "whisper-cli", "-m", "model.bin", "-f", "a.wav", "-l", "auto", "-otxt", "-oj", "-of", "out/transcript", "-t", "8",
        "--max-context", "0",
        "--vad", "--vad-model", "m/vad.bin", "--vad-threshold", "0.75", "--vad-min-speech-duration-ms", "300",
        "--vad-min-silence-duration-ms", "700", "--vad-speech-pad-ms", "400", "--vad-samples-overlap", "0.35",
    ];
    private static readonly int[] ExpectedProgressValues = [40, 90, 100];
    private static readonly int[] ExpectedSingleProgress = [42];
    private static readonly string[] ExpectedLogLines = ["read_audio_data: reading audio data ...", "whisper_print_progress_callback: progress =  42%"];
    private static readonly string[] ExpectedSingleProgressLog = ["whisper_print_progress_callback: progress =  42%"];

    [Fact]
    public void BuildCommand_UsesAutoLanguageAndTxtOutput()
    {
        var command = Transcriber.BuildCommand("whisper-cli", "model.bin", "a.wav", "out/transcript", 8);
        Assert.Equal(ExpectedAutoCommand, command);
    }

    [Fact]
    public void BuildCommand_WithInitialPromptAppendsTheFlag()
    {
        var command = Transcriber.BuildCommand("whisper-cli", "model.bin", "a.wav", "out/transcript", 8,
            "This is a doctor appointment. Frequently used terms: osteochondroma.");
        Assert.Equal(ExpectedPromptCommand, command);
    }

    [Theory]
    [InlineData("auto", "auto")]
    [InlineData("de", "de")]
    [InlineData("ja", "ja")]
    public void BuildCommand_UsesTheGivenLanguage(string language, string expectedFlag)
    {
        var command = Transcriber.BuildCommand("whisper-cli", "model.bin", "a.wav", "out/transcript", 8, language: language);
        var index = Array.IndexOf(command, "-l");
        Assert.True(index > 0);
        Assert.Equal(expectedFlag, command[index + 1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void BuildCommand_WithoutAUsablePromptOmitsTheFlag(string? prompt)
    {
        var command = Transcriber.BuildCommand("whisper-cli", "model.bin", "a.wav", "out/transcript", 8, prompt);
        Assert.DoesNotContain("--prompt", command);
    }

    [Fact]
    public void BuildCommand_WithProgressAppendsTheFlag()
    {
        var command = Transcriber.BuildCommand("whisper-cli", "model.bin", "a.wav", "out/transcript", 8,
            "This is a team meeting.", progress: true);
        Assert.Equal(ExpectedProgressCommand, command);
    }

    [Fact]
    public void BuildCommand_WithoutProgressOmitsTheFlag()
    {
        Assert.DoesNotContain("--print-progress", Transcriber.BuildCommand("w", "m", "a.wav", "t", 8));
        Assert.DoesNotContain("--print-progress", Transcriber.BuildCommand("w", "m", "a.wav", "t", 8, "prompt"));
    }

    [Fact]
    public void BuildCommand_WithVadAppendsTheVadFlags()
    {
        var command = Transcriber.BuildCommand("whisper-cli", "model.bin", "a.wav", "out/transcript", 8,
            vad: new VadSettings(0.75, 300, 700, 400, 0.35), vadModel: "m/vad.bin");
        Assert.Equal(ExpectedVadCommand, command);
    }

    [Fact]
    public void BuildCommand_WithDefaultVadUsesTheDefaultSettings()
    {
        var command = Transcriber.BuildCommand("whisper-cli", "model.bin", "a.wav", "out/transcript", 8,
            vad: new VadSettings(), vadModel: "m/vad.bin");
        Assert.Equal("0.5", command[Array.IndexOf(command, "--vad-threshold") + 1]);
        Assert.Equal("200", command[Array.IndexOf(command, "--vad-min-speech-duration-ms") + 1]);
        Assert.Equal("500", command[Array.IndexOf(command, "--vad-min-silence-duration-ms") + 1]);
        Assert.Equal("200", command[Array.IndexOf(command, "--vad-speech-pad-ms") + 1]);
        Assert.Equal("0.2", command[Array.IndexOf(command, "--vad-samples-overlap") + 1]);
    }

    [Fact]
    public void BuildCommand_WithoutVadOmitsTheVadFlags()
    {
        var command = Transcriber.BuildCommand("whisper-cli", "model.bin", "a.wav", "out/transcript", 8);
        Assert.DoesNotContain("--vad", command);
        Assert.DoesNotContain("--vad-model", command);
    }

    [Fact]
    public void BuildCommand_WithVadButNoModelUsesAnEmptyModelPath()
    {
        var command = Transcriber.BuildCommand("whisper-cli", "model.bin", "a.wav", "out/transcript", 8,
            vad: new VadSettings());
        Assert.Equal("", command[Array.IndexOf(command, "--vad-model") + 1]);
    }

    [Theory]
    [InlineData("whisper_print_progress_callback: progress =  42%", true, 42)]
    [InlineData("whisper_print_progress_callback: progress = 100%", true, 100)]
    [InlineData("whisper_print_progress_callback: progress = 5%", true, 5)]
    [InlineData("no progress here", false, 0)]
    [InlineData("whisper_print_progress_callback: progress = ", false, 0)]
    [InlineData("whisper_print_progress_callback: progress = 42", false, 0)]
    [InlineData("progress = %", false, 0)]
    public void TryParseProgress_ReadsThePercentLine(string line, bool shouldParse, int expected)
    {
        Assert.Equal(shouldParse, Transcriber.TryParseProgress(line, out var percent));
        Assert.Equal(shouldParse ? expected : 0, percent);
    }

    [Theory]
    [InlineData("[00:00:00.000 --> 00:00:02.000]  Hello world.", true, "Hello world.")]
    [InlineData("  [00:00:02.000 --> 00:00:04.000]\t Zweite Zeile ", true, "Zweite Zeile")]
    [InlineData("whisper_print_timings: total time = 42 ms", false, "")]
    [InlineData("[00:00:00.000 --> 00:00:02.000]   ", false, "")]
    [InlineData("[not a segment] ignored", false, "")]
    [InlineData("[00:00:00.000 --> 00:00:02.000  missing bracket", false, "")]
    public void TryParseTranscriptSegment_ReadsOnlyCompletedSegments(
        string line, bool shouldParse, string expected)
    {
        Assert.Equal(shouldParse, Transcriber.TryParseTranscriptSegment(line, out var text));
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Transcribe_WithProgressStreamsThePercentLines()
    {
        using var dir = new TempDir();
        var wav = dir.CreateFile("a.wav");
        var baseName = Path.Combine(dir.Path, "transcript");
        var seen = new List<int>();
        var plainRunnerCalled = false;
        string[]? command = null;

        var transcript = Transcriber.Transcribe(
            "whisper-cli", "m.bin", wav, baseName,
            runner: (_, _, _) =>
            {
                plainRunnerCalled = true; // the streaming seam is used instead
                throw new InvalidOperationException("plain runner must not run");
            },
            _ => { }, 4,
            onProgress: seen.Add,
            streaming: (cmd, _, _, line, _) =>
            {
                command = cmd;
                line!("read_audio_data: reading audio data ...");
                line!("whisper_print_progress_callback: progress =  40%");
                line!("whisper_print_progress_callback: progress =  90%");
                line!("whisper_print_progress_callback: progress = 100%");
                File.WriteAllText(baseName + ".txt", "hello");
                return (0, "ok", "");
            }, cancellationToken: CancellationToken.None);

        Assert.Equal(Path.Combine(dir.Path, "transcript.txt"), transcript);
        Assert.False(plainRunnerCalled);
        Assert.NotNull(command);
        Assert.Equal("--print-progress", command![^1]);
        Assert.Equal(ExpectedProgressValues, seen);
    }

    [Fact]
    public void Transcribe_WithLogLineOnlyUsesTheStreamingSeam()
    {
        using var dir = new TempDir();
        var wav = dir.CreateFile("a.wav");
        var baseName = Path.Combine(dir.Path, "transcript");
        var plainRunnerCalled = false;
        var logLines = new List<string>();
        string[]? command = null;

        Transcriber.Transcribe(
            "whisper-cli", "m.bin", wav, baseName,
            runner: (_, _, _) =>
            {
                plainRunnerCalled = true;
                throw new InvalidOperationException("plain runner must not run");
            },
            _ => { }, 4,
            onLogLine: logLines.Add,
            streaming: (cmd, _, _, line, _) =>
            {
                command = cmd;
                line!("read_audio_data: reading audio data ...");
                line!("whisper_print_progress_callback: progress =  42%");
                File.WriteAllText(baseName + ".txt", "hello");
                return (0, "ok", "");
            }, cancellationToken: CancellationToken.None);

        Assert.False(plainRunnerCalled);
        Assert.Equal(ExpectedLogLines, logLines);
        // no progress callback: the verbose lines are logged, no progress flag
        Assert.DoesNotContain("--print-progress", command!);
    }

    [Fact]
    public void Transcribe_WithLiveOutputGrowsTheTranscriptAfterEverySegment()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        var snapshots = new List<string>();

        var transcript = Transcriber.Transcribe(
            "whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName,
            runner: (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4,
            onOutput: snapshots.Add,
            streaming: (_, _, stdout, stderr, _) =>
            {
                stdout!("not a transcript segment");
                stdout!("[00:00:00.000 --> 00:00:02.000]  Hello.");
                Assert.Equal("Hello.\n", File.ReadAllText(baseName + ".txt"));
                stdout!("[00:00:02.000 --> 00:00:04.000]  World.");
                stderr!("whisper_print_timings: total time = 42 ms");
                return (0, "captured stdout", "captured stderr");
            },
            cancellationToken: CancellationToken.None);

        Assert.Equal(baseName + ".txt", transcript);
        Assert.Equal(["Hello.\n", "Hello.\nWorld.\n"], snapshots);
        Assert.Equal("Hello.\nWorld.\n", File.ReadAllText(transcript));
    }

    [Fact]
    public void Transcribe_FailureDeletesThePartialLiveTranscript()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");

        var exc = Assert.Throws<ProcessingException>(() => Transcriber.Transcribe(
            "whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4,
            onOutput: _ => { },
            streaming: (_, _, stdout, _, _) =>
            {
                stdout!("[00:00:00.000 --> 00:00:02.000]  incomplete");
                Assert.True(File.Exists(baseName + ".txt"));
                return (3, "out of memory", "");
            },
            cancellationToken: CancellationToken.None));

        Assert.Contains("whisper failed (exit code 3)", exc.Message);
        Assert.False(File.Exists(baseName + ".txt"));
    }

    [Fact]
    public void Transcribe_FailureRestoresThePreviousTranscriptAndLiveView()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        File.WriteAllText(baseName + ".txt", "previous complete transcript");
        var snapshots = new List<string>();

        Assert.Throws<ProcessingException>(() => Transcriber.Transcribe(
            "whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4,
            onOutput: snapshots.Add,
            streaming: (_, _, stdout, _, _) =>
            {
                stdout!("[00:00:00.000 --> 00:00:02.000]  partial replacement");
                return (3, "out of memory", "");
            },
            cancellationToken: CancellationToken.None));

        Assert.Equal("previous complete transcript", File.ReadAllText(baseName + ".txt"));
        Assert.Equal(["partial replacement\n", "previous complete transcript"], snapshots);
    }

    [Fact]
    public void Transcribe_FailureWithoutLiveViewAlsoRestoresThePreviousTranscript()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        File.WriteAllText(baseName + ".txt", "previous complete transcript");

        var exc = Assert.Throws<ProcessingException>(() => Transcriber.Transcribe(
            "whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName,
            (_, _, _) => (3, "out of memory"),
            _ => { }, 4, cancellationToken: CancellationToken.None));

        Assert.Contains("whisper failed (exit code 3)", exc.Message);
        Assert.Equal("previous complete transcript", File.ReadAllText(baseName + ".txt"));
    }

    [Fact]
    public void Transcribe_WithProgressAndLogLineStreamsBoth()
    {
        using var dir = new TempDir();
        var wav = dir.CreateFile("a.wav");
        var baseName = Path.Combine(dir.Path, "transcript");
        var seen = new List<int>();
        var logLines = new List<string>();

        Transcriber.Transcribe(
            "whisper-cli", "m.bin", wav, baseName,
            runner: (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4,
            onProgress: seen.Add,
            onLogLine: logLines.Add,
            streaming: (_, _, _, line, _) =>
            {
                line!("whisper_print_progress_callback: progress =  42%");
                File.WriteAllText(baseName + ".txt", "hello");
                return (0, "ok", "");
            }, cancellationToken: CancellationToken.None);

        Assert.Equal(ExpectedSingleProgress, seen);
        Assert.Equal(ExpectedSingleProgressLog, logLines);
    }

    [Fact]
    public void Transcribe_WithProgressSurfacesWhisperFailures()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            Transcriber.Transcribe(
                "whisper-cli", "m.bin", dir.CreateFile("a.wav"), Path.Combine(dir.Path, "t"),
                runner: (_, _, _) => throw new InvalidOperationException(),
                _ => { }, 4,
                onProgress: _ => { },
                streaming: (_, _, _, _, _) => (3, "out of memory", ""), cancellationToken: CancellationToken.None));
        Assert.Contains("whisper failed (exit code 3)", exc.Message);
        Assert.Contains("out of memory", exc.Message);
    }

    [Fact]
    public void Transcribe_WithProgressUsesTheDefaultStreamingRunnerWhenNoneIsInjected()
    {
        using var dir = new TempDir();
        var exc = Assert.Throws<ProcessingException>(() =>
            Transcriber.Transcribe(
                "definitely-not-a-real-binary", "m.bin", dir.CreateFile("a.wav"), Path.Combine(dir.Path, "t"),
                runner: (_, _, _) => throw new InvalidOperationException(),
                _ => { }, 4,
                onProgress: _ => { }, cancellationToken: CancellationToken.None));
        Assert.Contains("whisper failed", exc.Message);
    }

    [Fact]
    public void Transcribe_WritesTranscriptAndReturnsPath()
    {
        using var dir = new TempDir();
        var wav = dir.CreateFile("a.wav");
        var milestones = new List<string>();
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
        {
            // mimic whisper-cli: -of <base> writes <base>.txt
            var baseName = cmd[Array.IndexOf(cmd, "-of") + 1];
            File.WriteAllText(baseName + ".txt", "hello");
            return (0, "done");
        });

        var transcript = Transcriber.Transcribe("whisper-cli", "m.bin", wav, Path.Combine(dir.Path, "transcript"), runner, milestones.Add, 4, cancellationToken: CancellationToken.None);
        Assert.Equal(Path.Combine(dir.Path, "transcript.txt"), transcript);
        Assert.Equal("hello", File.ReadAllText(transcript));
        Assert.Contains("transcribing a.wav ...", milestones);
    }

    [Fact]
    public void Transcribe_DerivesTheTsvFromTheJsonOutput()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
        {
            File.WriteAllText(baseName + ".txt", "Hallo Welt");
            File.WriteAllText(baseName + ".json",
                "{\"transcription\":[" +
                "{\"timestamps\":{\"from\":\"00:00:00,000\",\"to\":\"00:00:02,500\"},\"offsets\":{\"from\":0,\"to\":2500},\"text\":\" Hallo\"}," +
                "{\"timestamps\":{\"from\":\"00:00:02,500\",\"to\":\"00:00:09,000\"},\"offsets\":{\"from\":2500,\"to\":9000},\"text\":\" Welt\"}" +
                "]}");
            return (0, "done");
        });

        Transcriber.Transcribe("whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName, runner, _ => { }, 4, cancellationToken: CancellationToken.None);
        Assert.Equal(
            "start\tend\tspeaker\ttext\n0.000\t2.500\t\tHallo\n2.500\t9.000\t\tWelt\n",
            File.ReadAllText(baseName + ".tsv"));
    }

    [Fact]
    public void Transcribe_WithoutJsonOutputWritesNoTsv()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
        {
            File.WriteAllText(baseName + ".txt", "hello");
            return (0, "done");
        });

        Transcriber.Transcribe("whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName, runner, _ => { }, 4, cancellationToken: CancellationToken.None);
        Assert.False(File.Exists(baseName + ".tsv"));
    }

    [Fact]
    public void Transcribe_WithMalformedJsonWritesNoTsvAndStillSucceeds()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
        {
            File.WriteAllText(baseName + ".txt", "hello");
            File.WriteAllText(baseName + ".json", "{ not json");
            return (0, "done");
        });

        var transcript = Transcriber.Transcribe("whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName, runner, _ => { }, 4, cancellationToken: CancellationToken.None);
        Assert.Equal("hello", File.ReadAllText(transcript));
        Assert.False(File.Exists(baseName + ".tsv"));
    }

    [Fact]
    public void Transcribe_NonZeroExitThrowsWithTail()
    {
        using var dir = new TempDir();
        SystemDetector.Runner runner = (_, _, _) => (2, "boom");
        var exc = Assert.Throws<ProcessingException>(() =>
            Transcriber.Transcribe("w", "m", dir.CreateFile("a.wav"), dir.CreateFile("t"), runner, _ => { }, 1, cancellationToken: CancellationToken.None));
        Assert.Contains("whisper failed (exit code 2)", exc.Message);
        Assert.Contains("boom", exc.Message);
        Assert.Empty(exc.Hint);
    }

    [Fact]
    public void Transcribe_NonZeroExitAfterACompleteTranscriptKeepsItAndReportsTheExitCode()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        var milestones = new List<string>();
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
        {
            File.WriteAllText(baseName + ".txt", "Hallo Welt");
            File.WriteAllText(baseName + ".json", TranscriptJson("Hallo", "Welt"));
            return (1, "whisper_print_timings: total time = 225562.97 ms");
        });

        var transcript = Transcriber.Transcribe("whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName, runner, milestones.Add, 4, cancellationToken: CancellationToken.None);

        Assert.Equal(baseName + ".txt", transcript);
        Assert.Equal("Hallo Welt", File.ReadAllText(transcript));
        Assert.Contains(milestones, m => m.StartsWith("whisper exited with code 1 after writing the whole transcript", StringComparison.Ordinal));
        Assert.Equal("start\tend\tspeaker\ttext\n0.000\t0.500\t\tHallo\n1.000\t1.500\t\tWelt\n", File.ReadAllText(baseName + ".tsv"));
    }

    [Fact]
    public void Transcribe_NonZeroExitMessageShowsTheErrorNotTheTimings()
    {
        using var dir = new TempDir();
        var runner = (SystemDetector.Runner)((_, _, _) => (2, "error: failed to read audio file 'a.wav'\nwhisper_print_timings: total time = 1 ms"));

        var exc = Assert.Throws<ProcessingException>(() =>
            Transcriber.Transcribe("whisper-cli", "m.bin", dir.CreateFile("a.wav"), dir.CreateFile("t"), runner, _ => { }, 1, cancellationToken: CancellationToken.None));

        Assert.Contains("error: failed to read audio file 'a.wav'", exc.Message);
        Assert.DoesNotContain("whisper_print_timings", exc.Message);
    }

    [Fact]
    public void Transcribe_FreshRunDoesNotMistakeAnOlderJsonForWhispersResult()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        File.WriteAllText(baseName + ".json", TranscriptJson("alt"));
        File.WriteAllText(baseName + ".tsv", "alt");
        var runner = (SystemDetector.Runner)((_, _, _) => (1, "crash"));

        var exc = Assert.Throws<ProcessingException>(() =>
            Transcriber.Transcribe("whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName, runner, _ => { }, 4, cancellationToken: CancellationToken.None));

        Assert.Contains("whisper failed (exit code 1)", exc.Message);
        Assert.False(File.Exists(baseName + ".json"));
        Assert.False(File.Exists(baseName + ".tsv"));
    }

    [Fact]
    public void Transcribe_RetranscriptionKeepsTheOlderJsonUntilWhisperReplacesIt()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        File.WriteAllText(baseName + ".txt", "previous");
        File.WriteAllText(baseName + ".json", TranscriptJson("alt"));
        var runner = (SystemDetector.Runner)((_, _, _) =>
        {
            Assert.True(File.Exists(baseName + ".json"));
            File.WriteAllText(baseName + ".txt", "neu");
            File.WriteAllText(baseName + ".json", TranscriptJson("neu"));
            return (0, "");
        });

        Transcriber.Transcribe("whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName, runner, _ => { }, 4, cancellationToken: CancellationToken.None);
        Assert.Equal("start\tend\tspeaker\ttext\n0.000\t0.500\t\tneu\n", File.ReadAllText(baseName + ".tsv"));
    }

    [Fact]
    public void Transcribe_LiveOutputSurvivesWhispersOwnWriteOfTheTranscript()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        var snapshots = new List<string>();
        var streaming = (ProcessRunner.StreamingRunner)((_, _, stdout, _, _) =>
        {
            // whisper's own final write of the transcript is in progress: the
            // file is open for writing elsewhere
            File.WriteAllText(baseName + ".txt", "whisper's text");
            using var whisperWrite = new FileStream(baseName + ".txt", FileMode.Open, FileAccess.Write, FileShare.None);
            stdout!("[00:00:00.000 --> 00:00:02.000]  Hello.");
            return (0, "", "");
        });

        var transcript = Transcriber.Transcribe(
            "whisper-cli", "m.bin", dir.CreateFile("a.wav"), baseName,
            (_, _, _) => throw new InvalidOperationException("plain runner must not run"),
            _ => { }, 4, onOutput: snapshots.Add, streaming: streaming, cancellationToken: CancellationToken.None);

        Assert.Equal(baseName + ".txt", transcript);
        Assert.Equal("whisper's text", File.ReadAllText(transcript));
        Assert.Equal(["Hello.\n"], snapshots);
    }

    /// <summary>whisper's JSON output for the given segment texts (one second each).</summary>
    private static string TranscriptJson(params string[] texts) =>
        "{\"transcription\":[" + string.Join(",", texts.Select((text, index) =>
            $"{{\"timestamps\":{{\"from\":\"00:00:0{index},000\",\"to\":\"00:00:0{index},500\"}},\"offsets\":{{\"from\":{index * 1000},\"to\":{index * 1000 + 500}}},\"text\":\" {text}\"}}")) + "]}";

    [Fact]
    public void Transcribe_MissingTranscriptThrows()
    {
        using var dir = new TempDir();
        SystemDetector.Runner runner = (_, _, _) => (0, "");
        var exc = Assert.Throws<ProcessingException>(() =>
            Transcriber.Transcribe("w", "m", dir.CreateFile("a.wav"), Path.Combine(dir.Path, "nope"), runner, _ => { }, 1, cancellationToken: CancellationToken.None));
        Assert.Contains("produced no transcript", exc.Message);
    }

    [Fact]
    public void Transcribe_EmptyTranscriptThrows()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "t");
        File.WriteAllText(baseName + ".txt", "");
        SystemDetector.Runner runner = (_, _, _) => (0, "");
        var exc = Assert.Throws<ProcessingException>(() =>
            Transcriber.Transcribe("w", "m", dir.CreateFile("a.wav"), baseName, runner, _ => { }, 1, cancellationToken: CancellationToken.None));
        Assert.Contains("produced no transcript", exc.Message);
    }

    [Theory]
    [InlineData("Erstes.\nZweites.\nDrittes.", "Erstes.\nZweites.\nDrittes.")]
    [InlineData("", "")]
    public void DeduplicateRepeatedLines_KeepsNormalText(string text, string expected)
    {
        Assert.Equal(expected, Transcriber.DeduplicateRepeatedLines(text));
    }

    [Fact]
    public void DeduplicateRepeatedLines_KeepsShortRepeats()
    {
        // two identical lines in a row are plausible (backchannels), not a loop
        Assert.Equal("Genau.\nGenau.\nWeiter.", Transcriber.DeduplicateRepeatedLines("Genau.\nGenau.\nWeiter."));
    }

    [Fact]
    public void DeduplicateRepeatedLines_CollapsesLongRepeats()
    {
        var loop = string.Join("\n", Enumerable.Repeat("Also er hat ein Jahr lang wieder drei gehabt.", 500));
        var result = Transcriber.DeduplicateRepeatedLines("Anfang.\n" + loop + "\nEnde.");
        Assert.Equal("Anfang.\nAlso er hat ein Jahr lang wieder drei gehabt.\nEnde.", result);
    }

    [Fact]
    public void DeduplicateRepeatedLines_CollapsesLoopsInTheMiddle()
    {
        var result = Transcriber.DeduplicateRepeatedLines(
            "a\nb\nb\nb\nc\nd\nd\ne\nd\nd\nd\nd\nf");
        Assert.Equal("a\nb\nc\nd\nd\ne\nd\nf", result);
    }

    [Fact]
    public void DeduplicateRepeatedLines_IgnoresCaseAndWhitespace()
    {
        Assert.Equal("OK\nWeiter.", Transcriber.DeduplicateRepeatedLines("OK\n ok \nOK\nWeiter."));
    }

    [Fact]
    public void DeduplicateRepeatedLines_CollapsesAlternatingLoops()
    {
        // the loop whisper fell into on a real recording: two phrases alternating
        // hundreds of times; one cycle of the loop is kept
        var loop = string.Concat(Enumerable.Repeat("Dann machen wir uns halt zwei.\nGenau.\n", 200));
        Assert.Equal(
            "Anfang.\nDann machen wir uns halt zwei.\nGenau.\nVielen Dank.\n",
            Transcriber.DeduplicateRepeatedLines("Anfang.\n" + loop + "Vielen Dank.\n"));
    }

    [Fact]
    public void DeduplicateRepeatedLines_KeepsShortAlternations()
    {
        // two rounds of an exchange are still plausible conversation
        Assert.Equal("Ja.\nNein.\nJa.\nNein.\n", Transcriber.DeduplicateRepeatedLines("Ja.\nNein.\nJa.\nNein.\n"));
    }

    [Fact]
    public void LoopRunLength_ReportsTheShortestCycleOfTheLoop()
    {
        var alternating = new[] { "a", "b", "a", "b", "a", "b", "c" };
        Assert.Equal(6, Transcriber.LoopRunLength(alternating, 0, out var cycle));
        Assert.Equal(2, cycle);

        // a cycle of three lines, repeated three times
        var threeCycle = new[] { "x", "y", "z", "x", "y", "z", "x", "y", "z" };
        Assert.Equal(9, Transcriber.LoopRunLength(threeCycle, 0, out cycle));
        Assert.Equal(3, cycle);

        // no loop: nothing qualifies
        var distinct = new[] { "a", "b", "c" };
        Assert.Equal(0, Transcriber.LoopRunLength(distinct, 0, out cycle));
        Assert.Equal(0, cycle);
    }

    [Fact]
    public void DeduplicateRepeatedLines_KeepsCarriageReturns()
    {
        var result = Transcriber.DeduplicateRepeatedLines("a\r\nb\r\nb\r\nb\r\nc\r\n");
        Assert.Equal("a\r\nb\r\nc\r\n", result);
    }

    [Fact]
    public void Transcribe_CollapsesRepetitionLoopsInTheTranscript()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "t");
        var runner = (SystemDetector.Runner)((cmd, _, _) =>
        {
            File.WriteAllText(baseName + ".txt", "Anfang.\n" + string.Join("\n", Enumerable.Repeat("Loop.", 40)) + "\nEnde.");
            return (0, "done");
        });

        var transcript = Transcriber.Transcribe("w", "m", dir.CreateFile("a.wav"), baseName, runner, _ => { }, 1, cancellationToken: CancellationToken.None);
        Assert.Equal("Anfang.\nLoop.\nEnde.", File.ReadAllText(transcript));
    }

    [Theory]
    [InlineData("short", "short")]
    [InlineData("", "")]
    public void Tail_KeepsShortOutput(string input, string expected)
    {
        Assert.Equal(expected, Transcriber.Tail(input));
    }

    [Fact]
    public void Tail_TruncatesLongOutputKeepingTheEnd()
    {
        var text = new string('x', 600);
        var tail = Transcriber.Tail(text);
        Assert.Equal("..." + new string('x', 500), tail);
        Assert.Equal(503, tail.Length);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("[]", false)]
    [InlineData("{\"model\":\"large\"}", false)]
    [InlineData("{\"transcription\":\"kein Array\"}", false)]
    [InlineData("{\"transcription\":[]}", false)]
    [InlineData("{ not json", false)]
    [InlineData("{\"transcription\":[{\"timestamps\":{\"from\":\"00:00:00,000\",\"to\":\"00:00:02,500\"},\"text\":\"Hallo\"}]}", true)]
    public void HasTranscriptJson_RequiresAParsedTranscriptionWithSegments(string? json, bool expected)
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        if (json is not null)
        {
            File.WriteAllText(baseName + ".json", json);
        }

        Assert.Equal(expected, Transcriber.HasTranscriptJson(baseName));
    }

    [Fact]
    public void HasTranscriptJson_AnUnreadableFileIsNoTranscript()
    {
        using var dir = new TempDir();
        var baseName = Path.Combine(dir.Path, "transcript");
        File.WriteAllText(baseName + ".json", TranscriptJson("Hallo"));
        using var locked = new FileStream(baseName + ".json", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.False(Transcriber.HasTranscriptJson(baseName));
    }

    [Fact]
    public void WithoutTimings_DropsTheTimingLinesAndKeepsTheRest()
    {
        var output = "whisper_init_state: kv self size = 83.89 MB\r\nerror: boom\r\nwhisper_print_timings: total time = 1 ms\r\n  whisper_print_timings: load time = 2 ms\n";
        Assert.Equal("whisper_init_state: kv self size = 83.89 MB\r\nerror: boom\r\n", Transcriber.WithoutTimings(output));
    }
}
