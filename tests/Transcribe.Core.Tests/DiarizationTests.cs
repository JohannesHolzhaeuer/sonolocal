using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class DiarizationTests
{
    // -- command / environment / paths -------------------------------------------

    [Fact]
    public void BuildCommand_IsPlainDriverInvocation()
    {
        var command = Diarization.BuildCommand("python", "diarize.py", "a.flac", "out/speakers.rttm");
        Assert.Equal(["python", "diarize.py", "a.flac", "out/speakers.rttm"], command);
    }

    [Fact]
    public void BuildCommand_NeverCarriesTheToken()
    {
        // the token only travels through the environment, so a process list
        // (or a crash dump) never exposes it
        var command = Diarization.BuildCommand("python", "diarize.py", "a.flac", "out.rttm");
        Assert.DoesNotContain("hf_secret", command);
    }

    [Fact]
    public void Environment_CarriesTokenCacheDirAndDisabledTelemetry()
    {
        var env = Diarization.Environment("D:\\base", "hf_secret");
        Assert.Equal("hf_secret", env["HF_TOKEN"]);
        Assert.Equal("D:\\base\\tools\\pyannote\\hf-cache", env["HF_HOME"]);
        Assert.Equal("0", env["PYANNOTE_METRICS_ENABLED"]);
        Assert.Equal("cpu", env["PYANNOTE_DEVICE"]);
    }

    [Fact]
    public void Environment_CarriesTheOptionalSpeakerCount()
    {
        Assert.Equal("3", Diarization.Environment("D:\\base", "hf_secret", numSpeakers: 3)["PYANNOTE_NUM_SPEAKERS"]);

        // without a count pyannote guesses; the variable is absent, not empty
        Assert.DoesNotContain("PYANNOTE_NUM_SPEAKERS", Diarization.Environment("D:\\base", "hf_secret").Keys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(Diarization.MaxSpeakers)]
    public void ValidateNumSpeakers_AcceptsTheRange(int? count)
    {
        Assert.Equal(count, Diarization.ValidateNumSpeakers(count));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(Diarization.MaxSpeakers + 1)]
    public void ValidateNumSpeakers_RejectsCountsOutsideTheRange(int count)
    {
        Assert.Throws<ArgumentException>(() => Diarization.ValidateNumSpeakers(count));
    }

    [Fact]
    public void EnsureDriver_WritesTheCurrentScriptWhenMissingOrOutdated()
    {
        using var dir = new TempDir();
        var script = Path.Combine(dir.Path, "diarize.py");

        Assert.True(Diarization.EnsureDriver(script)); // not installed yet
        Assert.Equal(Diarization.DriverScript, File.ReadAllText(script));
        Assert.False(Diarization.EnsureDriver(script)); // already current

        File.WriteAllText(script, "# a driver written by an earlier app version");
        Assert.True(Diarization.EnsureDriver(script)); // outdated
        Assert.Equal(Diarization.DriverScript, File.ReadAllText(script));
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("cuda")]
    [InlineData("directml")]
    public void ValidateDevice_AcceptsSupportedDevices(string device)
    {
        Assert.Equal(device, Diarization.ValidateDevice(device));
    }

    [Fact]
    public void ValidateDevice_RejectsUnknownDevices()
    {
        Assert.Throws<ArgumentException>(() => Diarization.ValidateDevice("rocm"));
    }

    [Fact]
    public void PickDevice_PrefersTheBestAvailableBackend()
    {
        var nvidia = new SystemInfo(
            "windows", "x86_64", 8, 0, [new Gpu("NVIDIA")], AmdGpu: "AMD Radeon RX 7900 XTX", IntelGpu: "Intel");
        Assert.Equal("cuda", Diarization.PickDevice(nvidia));
        Assert.Equal("directml", Diarization.PickDevice(nvidia with { Gpus = [] }));
        Assert.Equal("directml", Diarization.PickDevice(nvidia with { Gpus = [], AmdGpu = null }));
        Assert.Equal("cpu", Diarization.PickDevice(nvidia with { Gpus = [], AmdGpu = null, OsName = "linux" }));
        Assert.Equal("directml", Diarization.PickDevice(nvidia with { Gpus = [], AmdGpu = "AMD Radeon(TM) Graphics" }));
        Assert.Equal("cpu", Diarization.PickDevice(nvidia with { Gpus = [], OsName = "linux" }));
        Assert.Equal("cpu", Diarization.PickDevice(new SystemInfo("windows", "x86_64", 8, 0, [], IntelGpu: null)));
        Assert.Equal("cpu", Diarization.PickDevice(null));
    }

    [Theory]
    [InlineData("cuda", Diarization.ModelId)]
    [InlineData("cpu", Diarization.ModelId)]
    [InlineData("directml", Diarization.ModelId)]
    public void ModelIdFor_MatchesTheRuntime(string device, string expected)
    {
        Assert.Equal(expected, Diarization.ModelIdFor(device));
    }

    [Fact]
    public void RtFileFor_LivesNextToTheAudio()
    {
        Assert.Equal(
            "D:\\recordings\\rec1\\speakers.rttm",
            Diarization.RtFileFor("D:\\recordings", "rec1"));
    }

    [Fact]
    public void Run_WithACancellableTokenAndNoStreamingSeamFallsBackToTheDefaultRunner()
    {
        using var cts = new CancellationTokenSource();
        var (rc, output) = Diarization.Run(
            "C:\\nonexistent\\python.exe", "C:\\nonexistent\\diarize.py", "a.flac", "out.rttm",
            "base", "hf", (_, _, _) => (0, ""), streaming: null, cancellationToken: cts.Token);
        Assert.Equal(1, rc);
        Assert.Contains("could not be started", output);
    }

    [Theory]
    [InlineData("pyannote stage: segmentation", "segmentation")]
    [InlineData("  pyannote stage: embeddings\r", "embeddings")] // a stderr line keeps its line ending
    public void ParseStage_ReadsTheStageOfADriverLine(string line, string expected)
    {
        Assert.Equal(expected, Diarization.ParseStage(line));
    }

    [Theory]
    [InlineData("")]
    [InlineData("pyannote device: cpu")]
    [InlineData("pyannote stage:")]
    public void ParseStage_ReturnsNullForOtherLines(string line)
    {
        Assert.Null(Diarization.ParseStage(line));
    }

    [Theory]
    [InlineData("segmentation", 45, "computing speaker embeddings ...")]
    [InlineData("embeddings", 90, "clustering speakers ...")]
    [InlineData("clustering", 95, "building the speaker timeline ...")]
    [InlineData("diarization", 100, null)]
    public void ProgressFor_MapsTheStagesToTheBar(string stage, double percent, string? next)
    {
        var progress = Diarization.ProgressFor(stage)!;
        Assert.Equal(percent, progress.Percent);
        Assert.Equal(next, progress.Next);
    }

    [Fact]
    public void ProgressFor_ReturnsNullForAnUnknownStage()
    {
        Assert.Null(Diarization.ProgressFor("unknown"));
    }

    [Theory]
    [InlineData("pyannote embedding: 12/1500", 12, 1500)]
    [InlineData("  pyannote embedding: 1500/1500\r", 1500, 1500)] // the last pass: done reaches the total
    public void ParseEmbeddingProgress_ReadsThePassesOfADriverLine(string line, int done, int total)
    {
        Assert.Equal(new Diarization.EmbeddingProgress(done, total), Diarization.ParseEmbeddingProgress(line));
    }

    [Theory]
    [InlineData("")]
    [InlineData("pyannote stage: embeddings")]
    [InlineData("pyannote embedding:")]
    [InlineData("pyannote embedding: 12")] // no total
    [InlineData("pyannote embedding: 12/15/0")] // one count too many
    [InlineData("pyannote embedding: x/1500")] // the done count is not a number
    [InlineData("pyannote embedding: 12/x")] // the total is not a number
    [InlineData("pyannote embedding: 0/1500")] // no pass made yet
    [InlineData("pyannote embedding: 1501/1500")] // more passes than masks
    public void ParseEmbeddingProgress_ReturnsNullForOtherLines(string line)
    {
        Assert.Null(Diarization.ParseEmbeddingProgress(line));
    }

    [Fact]
    public void Run_ReportsTheEmbeddingPassesBetweenTheStages()
    {
        var reported = new List<Diarization.StageProgress>();
        var (rc, output) = Diarization.Run(
            "python", "diarize.py", "a.flac", "out.rttm", "base", "hf",
            (_, _, _) => (0, ""),
            streaming: (_, _, _, onStderrLine, _) =>
            {
                onStderrLine!("pyannote stage: segmentation\n");
                onStderrLine!("pyannote embedding: 1/4\n");
                onStderrLine!("pyannote embedding: bogus\n"); // ignored
                onStderrLine!("pyannote embedding: 3/4\n");
                onStderrLine!("pyannote embedding: 4/4\n");
                onStderrLine!("pyannote stage: embeddings\n");
                return (0, "", "");
            },
            onProgress: p => reported.Add(p),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, rc);
        // the passes move the bar from the segmentation's end (45 %) to the
        // embedding stage's end (90 %) without a status text of their own
        Assert.Equal(
            new[]
            {
                new Diarization.StageProgress(45, "computing speaker embeddings ..."),
                new Diarization.StageProgress(45 + 45.0 / 4, null),
                new Diarization.StageProgress(45 + 3 * 45.0 / 4, null),
                new Diarization.StageProgress(90, null),
                new Diarization.StageProgress(90, "clustering speakers ..."),
            },
            reported);
    }

    [Fact]
    public void Run_ReportedEmbeddingPassesNeedNoListener()
    {
        // a cancellable token forces the streaming seam; without a progress
        // listener the embedding passes (and the stages) are parsed and dropped
        using var cts = new CancellationTokenSource();
        var (rc, output) = Diarization.Run(
            "python", "diarize.py", "a.flac", "out.rttm", "base", "hf",
            (_, _, _) => (0, ""),
            streaming: (_, _, _, onStderrLine, _) =>
            {
                onStderrLine!("pyannote embedding: 1/4\n");
                onStderrLine!("pyannote stage: embeddings\n");
                return (0, "out", "err");
            },
            cancellationToken: cts.Token);

        Assert.Equal(0, rc);
        Assert.Equal("out\nerr", output);
    }

    private static readonly string[] Stages = ["segmentation", "embeddings", "clustering", "bogus", "diarization"];

    [Fact]
    public void Run_ReportsEveryStageTheDriverPrints()
    {
        // the stage lines arrive on stderr: a listener gets the streaming seam
        // even without a token (the plain runner would discard the lines)
        var reported = new List<Diarization.StageProgress>();
        var plainRunnerCalls = 0;
        var (rc, output) = Diarization.Run(
            "python", "diarize.py", "a.flac", "out.rttm", "base", "hf",
            (_, _, _) => { plainRunnerCalls++; return (0, ""); },
            streaming: (_, _, _, onStderrLine, _) =>
            {
                foreach (var stage in Stages)
                {
                    onStderrLine!($"pyannote stage: {stage}\n");
                }

                onStderrLine!("pyannote device: cpu\n"); // not a stage line
                return (0, "", "pyannote stage: diarization");
            },
            onProgress: reported.Add,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, rc);
        Assert.Equal(0, plainRunnerCalls);
        Assert.Equal([45, 90, 95, 100], reported.Select(p => p.Percent)); // the unknown stage is skipped
        Assert.Contains("pyannote stage: diarization", output);
    }

    [Fact]
    public void Run_WithoutAListenerAndTokenUsesThePlainRunner()
    {
        var streamingCalls = 0;
        var (rc, output) = Diarization.Run(
            "python", "diarize.py", "a.flac", "out.rttm", "base", "hf",
            (_, _, _) => (0, "plain"),
            streaming: (_, _, _, _, _) => { streamingCalls++; return (0, "", ""); },
            cancellationToken: CancellationToken.None); // not cancellable: the plain runner's path

        Assert.Equal(0, rc);
        Assert.Equal("plain", output);
        Assert.Equal(0, streamingCalls);
    }

    [Fact]
    public void Run_WithATokenButNoListenerIgnoresTheStageLines()
    {
        // cancellable runs stream anyway; without a listener the stages are not reported
        using var cts = new CancellationTokenSource();
        var (rc, _) = Diarization.Run(
            "python", "diarize.py", "a.flac", "out.rttm", "base", "hf",
            (_, _, _) => (0, ""),
            streaming: (_, _, _, onStderrLine, _) =>
            {
                onStderrLine!("pyannote stage: segmentation\n");
                onStderrLine!("pyannote stage: embeddings\n");
                return (0, "", "");
            },
            cancellationToken: cts.Token);

        Assert.Equal(0, rc);
    }

    [Fact]
    public void DriverScript_UsesOnnxWithoutTorchAndWithCpuFallback()
    {
        Assert.Contains("ONNXSpeakerDiarization", Diarization.DriverScript);
        Assert.Contains("onnx-community/pyannote-segmentation-3.0", Diarization.DriverScript);
        Assert.Contains("onnx-community/wespeaker-voxceleb-resnet34-LM", Diarization.DriverScript);
        Assert.Contains("DmlExecutionProvider", Diarization.DriverScript);
        Assert.Contains("CUDAExecutionProvider", Diarization.DriverScript);
        Assert.Contains("ort.preload_dlls(directory=\"\")", Diarization.DriverScript);
        Assert.Contains("retrying on CPU", Diarization.DriverScript);
        Assert.Contains("output.speaker_diarization.write_rttm", Diarization.DriverScript);
        Assert.Contains("output = pipeline(waveform, hook=stage_hook)", Diarization.DriverScript);
        Assert.Contains("num_speakers=int(requested_speakers), hook=stage_hook", Diarization.DriverScript);
        Assert.Contains("PYANNOTE_NUM_SPEAKERS", Diarization.DriverScript);
        Assert.Contains("pyannote stage: {step}", Diarization.DriverScript); // the stage hook's stderr line
        Assert.Contains("av.open(path, mode=\"r\")", Diarization.DriverScript);
        Assert.DoesNotContain("metadata_errors", Diarization.DriverScript);
        Assert.DoesNotContain("import torch\n", Diarization.DriverScript);
        Assert.DoesNotContain("torch_directml", Diarization.DriverScript);
    }

    // -- RTTM parsing ---------------------------------------------------------------

    [Fact]
    public void ParseRttm_ParsesSegments()
    {
        // the exact format pyannote's write_rttm produces (nine fields; the
        // speaker id is the seventh)
        var text =
            "SPEAKER waveform 1 4.030 3.375 <NA> <NA> SPEAKER_00 <NA> <NA>\n" +
            "SPEAKER waveform 1 7.861 1.586 <NA> <NA> SPEAKER_01 <NA> <NA>\n";
        var segments = Diarization.ParseRttm(text);
        Assert.Equal(2, segments.Count);
        Assert.Equal(new SpeakerSegment("SPEAKER_00", 4.030, 7.405), segments[0]);
        Assert.Equal(new SpeakerSegment("SPEAKER_01", 7.861, 9.447), segments[1]);
    }

    [Fact]
    public void ParseRttm_SkipsCommentsBlankAndMalformedLines()
    {
        var text =
            "# a comment\n" +
            "\n" +
            "SPEAKER file 1 0.000 1.000 <NA> <NA> SPEAKER_00 <NA> <NA>\n" +
            "too few fields 1\n" +
            "NAME file 1 0.000 1.000 <NA> <NA> x <NA> <NA>\n" + // a non-SPEAKER RTTM type
            "SPEAKER file 1 20.000 1.000 <NA> SPEAKER_02 <NA> <NA>\n" + // NIST minimal form (speaker at index 6)
            "SPEAKER file 1 30.000 1.000 <NA> <NA> <NA> <NA> <NA>\n" + // no speaker id anywhere
            "SPEAKER file 1 not-a-number 1.000 <NA> <NA> SPEAKER_00 <NA> <NA>\n" +
            "SPEAKER file 1 -1.000 1.000 <NA> <NA> SPEAKER_00 <NA> <NA>\n" +
            "SPEAKER file 1 2.000 -1.000 <NA> <NA> SPEAKER_00 <NA> <NA>\n" +
            "SPEAKER file 1 10.000 1.000 <NA> <NA> SPEAKER_01 <NA> <NA>\n";
        var segments = Diarization.ParseRttm(text);
        Assert.Equal(3, segments.Count);
        Assert.Equal("SPEAKER_00", segments[0].Speaker);
        Assert.Equal("SPEAKER_02", segments[1].Speaker);
        Assert.Equal("SPEAKER_01", segments[2].Speaker);
    }

    // -- TSV parsing -----------------------------------------------------------------

    [Fact]
    public void ParseTsv_ParsesLinesAndIgnoresTheHeader()
    {
        var text =
            "start\tend\tspeaker\ttext\n" +
            "0.000\t2.500\t\tGuten Tag.\n" +
            "2.500\t5.000\t\tWie geht's?\n";
        var lines = Diarization.ParseTsv(text);
        Assert.Equal(2, lines.Count);
        Assert.Equal(new TranscriptLine(0, 2.5, "Guten Tag."), lines[0]);
        Assert.Equal(new TranscriptLine(2.5, 5, "Wie geht's?"), lines[1]);
    }

    [Fact]
    public void ParseTsv_KeepsTabsInsideTheText()
    {
        var text = "0.000\t2.000\t\ta\tb\tc\n";
        var lines = Diarization.ParseTsv(text);
        Assert.Equal("a\tb\tc", lines[0].Text);
    }

    [Fact]
    public void ParseTsv_KeepsEmptyLinesAndSkipsMalformedOnes()
    {
        var text =
            "start\tend\tspeaker\ttext\n" +
            "0.000\t1.000\t\t\n" +
            "oops\t2.000\t\tx\n" +
            "5.000\t3.000\t\tend before start\n" +
            "-1.000\t3.000\t\tnegative\n" +
            "3.000\t4.000\t\tok\n";
        var lines = Diarization.ParseTsv(text);
        Assert.Equal(2, lines.Count);
        Assert.Equal("", lines[0].Text);
        Assert.Equal("ok", lines[1].Text);
    }

    // -- TSV derivation from whisper's JSON output --------------------------------------

    [Fact]
    public void TsvFromJson_WritesOneRowPerSegment()
    {
        // the shape of whisper.cpp's -oj output (offsets in milliseconds)
        var json =
            "{\"systeminfo\":\"...\",\"transcription\":[" +
            "{\"timestamps\":{\"from\":\"00:00:00,000\",\"to\":\"00:00:03,000\"},\"offsets\":{\"from\":0,\"to\":3000},\"text\":\" Ja, sehr ernst.\"}," +
            "{\"timestamps\":{\"from\":\"00:00:03,000\",\"to\":\"00:01:30,500\"},\"offsets\":{\"from\":3000,\"to\":90500},\"text\":\" Wenn man zu Hause sitzt.\"}" +
            "]}";
        Assert.Equal(
            "start\tend\tspeaker\ttext\n0.000\t3.000\t\tJa, sehr ernst.\n3.000\t90.500\t\tWenn man zu Hause sitzt.\n",
            Diarization.TsvFromJson(json));
    }

    [Fact]
    public void TsvFromJson_RoundTripsThroughParseTsv()
    {
        var json =
            "{\"transcription\":[" +
            "{\"offsets\":{\"from\":0,\"to\":2500},\"text\":\" Hallo\"}," +
            "{\"offsets\":{\"from\":2500,\"to\":9000},\"text\":\" Welt\"}" +
            "]}";
        var lines = Diarization.ParseTsv(Diarization.TsvFromJson(json));
        Assert.Equal(new[]
        {
            new TranscriptLine(0, 2.5, "Hallo"),
            new TranscriptLine(2.5, 9, "Welt"),
        }, lines);
    }

    [Theory]
    [InlineData("{\"transcription\":[]}", "")]                          // empty array: no rows
    [InlineData("{}", "")]                                              // missing transcription
    [InlineData("{\"transcription\":\"nope\"}", "")]                    // not an array
    [InlineData("{\"transcription\":[\"nope\"]}", "")]                  // entry is not an object
    [InlineData("{\"transcription\":[{\"text\":\"no offsets\"}]}", "")] // missing offsets
    [InlineData("{\"transcription\":[{\"offsets\":{\"from\":0,\"to\":\"9\"},\"text\":\"x\"}]}", "")] // non-numeric
    public void TsvFromJson_SkipsEntriesWithoutNumericOffsets(string json, string expectedRows)
    {
        Assert.Equal("start\tend\tspeaker\ttext\n" + expectedRows, Diarization.TsvFromJson(json));
    }

    [Theory]
    [InlineData("{\"transcription\":[{\"offsets\":{\"from\":0,\"to\":1000}}]}")]            // missing text
    [InlineData("{\"transcription\":[{\"offsets\":{\"from\":0,\"to\":1000},\"text\":42}]}")] // non-string text
    public void TsvFromJson_WritesAnEmptyRowForMissingOrNonStringText(string json)
    {
        Assert.Equal("start\tend\tspeaker\ttext\n0.000\t1.000\t\t\n", Diarization.TsvFromJson(json));
    }

    [Fact]
    public void TsvFromJson_KeepsTabsInsideTheText()
    {
        // tabs arrive JSON-escaped and end up raw in the TSV (ParseTsv re-joins them)
        var json = "{\"transcription\":[{\"offsets\":{\"from\":0,\"to\":1000},\"text\":\" a\\tb\"}]}";
        Assert.Equal("start\tend\tspeaker\ttext\n0.000\t1.000\t\ta\tb\n", Diarization.TsvFromJson(json));
    }

    [Fact]
    public void TsvFromJson_ThrowsOnMalformedJson()
    {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => Diarization.TsvFromJson("{ not json"));
    }

    [Fact]
    public void TsvFromJson_CollapsesRepetitionLoops()
    {
        // whisper locks into a loop on quiet or noisy audio; the labeled
        // transcript is built from this TSV, so the loop is collapsed here,
        // too (case- and leading-whitespace-insensitive, like the text)
        var json =
            "{\"transcription\":[" +
            "{\"offsets\":{\"from\":0,\"to\":1000},\"text\":\" Erste Zeile\"}," +
            "{\"offsets\":{\"from\":1000,\"to\":2000},\"text\":\" Ja, ich habe das schon mal gesehen.\"}," +
            "{\"offsets\":{\"from\":2000,\"to\":3000},\"text\":\"Ja, ich habe das schon mal gesehen.\"}," +
            "{\"offsets\":{\"from\":3000,\"to\":4000},\"text\":\" ja, ich habe das schon mal gesehen.\"}," +
            "{\"offsets\":{\"from\":4000,\"to\":5000},\"text\":\" ja, ich habe das schon mal gesehen.\"}," +
            "{\"offsets\":{\"from\":5000,\"to\":6000},\"text\":\" Und das war es dann.\"}" +
            "]}";
        Assert.Equal(
            "start\tend\tspeaker\ttext\n" +
            "0.000\t1.000\t\tErste Zeile\n" +
            "1.000\t2.000\t\tJa, ich habe das schon mal gesehen.\n" +
            "5.000\t6.000\t\tUnd das war es dann.\n",
            Diarization.TsvFromJson(json));
    }

    [Fact]
    public void TsvFromJson_KeepsShortRunsOfIdenticalLines()
    {
        // two identical lines in a row is still plausible conversation
        var json =
            "{\"transcription\":[" +
            "{\"offsets\":{\"from\":0,\"to\":1000},\"text\":\" Ja\"}," +
            "{\"offsets\":{\"from\":1000,\"to\":2000},\"text\":\" Ja\"}," +
            "{\"offsets\":{\"from\":2000,\"to\":3000},\"text\":\" Nein\"}" +
            "]}";
        Assert.Equal(
            "start\tend\tspeaker\ttext\n" +
            "0.000\t1.000\t\tJa\n" +
            "1.000\t2.000\t\tJa\n" +
            "2.000\t3.000\t\tNein\n",
            Diarization.TsvFromJson(json));
    }

    [Fact]
    public void TsvFromJson_CollapsesAlternatingLoops()
    {
        // the loop whisper fell into on a real recording: two phrases alternating
        var json =
            "{\"transcription\":[" +
            "{\"offsets\":{\"from\":0,\"to\":1000},\"text\":\" Genau.\"}," +
            "{\"offsets\":{\"from\":1000,\"to\":2000},\"text\":\" Dann machen wir uns halt zwei.\"}," +
            "{\"offsets\":{\"from\":2000,\"to\":3000},\"text\":\" Genau.\"}," +
            "{\"offsets\":{\"from\":3000,\"to\":4000},\"text\":\" Dann machen wir uns halt zwei.\"}," +
            "{\"offsets\":{\"from\":4000,\"to\":5000},\"text\":\" Genau.\"}," +
            "{\"offsets\":{\"from\":5000,\"to\":6000},\"text\":\" Dann machen wir uns halt zwei.\"}," +
            "{\"offsets\":{\"from\":6000,\"to\":7000},\"text\":\" Vielen Dank.\"}" +
            "]}";
        Assert.Equal(
            "start\tend\tspeaker\ttext\n" +
            "0.000\t1.000\t\tGenau.\n" +
            "1.000\t2.000\t\tDann machen wir uns halt zwei.\n" +
            "6.000\t7.000\t\tVielen Dank.\n",
            Diarization.TsvFromJson(json));
    }

    // -- labels / ordering -------------------------------------------------------------

    [Theory]
    [InlineData("SPEAKER_00", "Speaker 1")]
    [InlineData("SPEAKER_01", "Speaker 2")]
    [InlineData("SPEAKER_10", "Speaker 11")]
    [InlineData("speaker_2", "Speaker 3")]
    public void LabelFor_MapsNumericIdsToChronologicalNumbers(string id, string label)
    {
        Assert.Equal(label, Diarization.LabelFor(id));
    }

    [Theory]
    [InlineData("SPEAKER_")]
    [InlineData("Alice")]
    [InlineData("SPEAKER_x")]
    [InlineData("SPEAKER_-1")] // negative suffixes are not chronological numbers
    public void LabelFor_KeepsNonNumericIdsAsIs(string id)
    {
        Assert.Equal(id, Diarization.LabelFor(id));
    }

    [Fact]
    public void LabelFor_UsesTheSavedNameWhenPresent()
    {
        var names = new Dictionary<string, string> { ["SPEAKER_00"] = "Dr. Weber" };
        Assert.Equal("Dr. Weber", Diarization.LabelFor("SPEAKER_00", names));
        // a speaker without a saved name keeps the default label
        Assert.Equal("Speaker 2", Diarization.LabelFor("SPEAKER_01", names));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void LabelFor_BlankSavedNamesFallBackToTheDefault(string name)
    {
        Assert.Equal("Speaker 1", Diarization.LabelFor("SPEAKER_00", new Dictionary<string, string> { ["SPEAKER_00"] = name }));
    }

    [Fact]
    public void LabelFor_TrimsSurroundingWhitespaceOfSavedNames() =>
        Assert.Equal("Anna", Diarization.LabelFor("SPEAKER_01", new Dictionary<string, string> { ["SPEAKER_01"] = "  Anna " }));

    [Fact]
    public void OrderedSpeakers_SortsNumericallyNotLexicographically()
    {
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_10", 0, 1),
            new SpeakerSegment("SPEAKER_02", 0, 1),
            new SpeakerSegment("SPEAKER_00", 0, 1),
            new SpeakerSegment("SPEAKER_02", 1, 2),
        ];
        Assert.Equal(["SPEAKER_00", "SPEAKER_02", "SPEAKER_10"], Diarization.OrderedSpeakers(segments));
    }

    [Fact]
    public void OrderedSpeakers_PutsNonSpeakerIdsAfterTheNumberedOnes()
    {
        // ids without a numeric suffix (3.x-style labels, custom names) sort
        // after all SPEAKER_nn ids, by their name
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("Alice", 0, 1),
            new SpeakerSegment("SPEAKER_00", 0, 1),
            new SpeakerSegment("SPEAKER_x", 0, 1),
        ];
        Assert.Equal(["SPEAKER_00", "Alice", "SPEAKER_x"], Diarization.OrderedSpeakers(segments));
    }

    // -- line attribution -----------------------------------------------------------------

    [Fact]
    public void AttributeLines_PicksTheSpeakerWithTheMostOverlap()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 3, "Guten Tag."),
            new TranscriptLine(3, 6, "Wie geht es Ihnen?"),
        ];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_00", 0, 4),
            new SpeakerSegment("SPEAKER_01", 3, 6),
        ];
        Assert.Equal(["Speaker 1: Guten Tag.", "Speaker 2: Wie geht es Ihnen?"], Diarization.AttributeLines(lines, segments));
    }

    [Fact]
    public void AttributeLines_TieGoesToLowerSpeakerNumber()
    {
        TranscriptLine[] lines = [new TranscriptLine(0, 10, "hallo")];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_01", 0, 5),
            new SpeakerSegment("SPEAKER_00", 5, 10),
        ];
        Assert.Equal(["Speaker 1: hallo"], Diarization.AttributeLines(lines, segments));
    }

    [Fact]
    public void AttributeLines_NoOverlapInheritsThePreviousSpeaker()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 2, "erstes"),
            new TranscriptLine(5, 7, "zweites"),
            new TranscriptLine(20, 22, "drittes"),
        ];
        SpeakerSegment[] segments = [new SpeakerSegment("SPEAKER_00", 0, 10)];
        Assert.Equal(
            ["Speaker 1: erstes", "Speaker 1: zweites", "Speaker 1: drittes"],
            Diarization.AttributeLines(lines, segments));
    }

    [Fact]
    public void AttributeLines_FirstLineWithoutOverlapGetsTheFirstSpeaker()
    {
        TranscriptLine[] lines = [new TranscriptLine(50, 52, "später")];
        SpeakerSegment[] segments = [new SpeakerSegment("SPEAKER_00", 0, 1)];
        Assert.Equal(["Speaker 1: später"], Diarization.AttributeLines(lines, segments));
    }

    [Fact]
    public void AttributeLines_KeepsEmptyLinesEmpty()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 2, "a"),
            new TranscriptLine(2, 4, ""),
            new TranscriptLine(4, 6, "b"),
        ];
        SpeakerSegment[] segments = [new SpeakerSegment("SPEAKER_00", 0, 6)];
        Assert.Equal(["Speaker 1: a", "", "Speaker 1: b"], Diarization.AttributeLines(lines, segments));
    }

    [Fact]
    public void AttributeLines_NoSegmentsLeavesTheTextUnlabeled()
    {
        TranscriptLine[] lines = [new TranscriptLine(0, 2, "a"), new TranscriptLine(2, 4, "b")];
        Assert.Equal(["a", "b"], Diarization.AttributeLines(lines, []));
    }

    [Fact]
    public void AttributeLines_UsesTheSavedSpeakerNames()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 3, "Guten Tag."),
            new TranscriptLine(3, 6, "Wie geht es Ihnen?"),
        ];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_00", 0, 4),
            new SpeakerSegment("SPEAKER_01", 3, 6),
        ];
        var names = new Dictionary<string, string>
        {
            ["SPEAKER_00"] = "Dr. Weber",
            ["SPEAKER_01"] = "Anna",
        };
        Assert.Equal(
            ["Dr. Weber: Guten Tag.", "Anna: Wie geht es Ihnen?"],
            Diarization.AttributeLines(lines, segments, names));
    }

    [Fact]
    public void AttributeLineSpeakers_ReturnsTheSpeakerIdPerLine()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 3, "Guten Tag."),
            new TranscriptLine(3, 5, ""),
            new TranscriptLine(5, 8, "Wie geht es Ihnen?"),
        ];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_00", 0, 4),
            new SpeakerSegment("SPEAKER_01", 3, 6),
        ];
        var attributed = Diarization.AttributeLineSpeakers(lines, segments);
        Assert.Equal("SPEAKER_00", attributed[0].Speaker);
        Assert.Null(attributed[1].Speaker); // the empty line stays empty
        Assert.Equal("SPEAKER_01", attributed[2].Speaker);
        Assert.Equal(["Guten Tag.", "", "Wie geht es Ihnen?"], attributed.Select(a => a.Text).ToArray());
    }

    [Fact]
    public void AttributeLineSpeakers_WithoutSpeakersHasNoSpeakerIds()
    {
        TranscriptLine[] lines = [new TranscriptLine(0, 2, "a")];
        Assert.All(Diarization.AttributeLineSpeakers(lines, []), a => Assert.Null(a.Speaker));
    }

    // -- loop collapsing over parsed lines ----------------------------------------------

    [Fact]
    public void CollapseLoopLines_CollapsesLongRunsKeepsShortOnes()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 1, "A"),
            new TranscriptLine(1, 2, "B"),
            new TranscriptLine(2, 3, "b"),
            new TranscriptLine(3, 4, "B "),
            new TranscriptLine(4, 5, "C"),
            new TranscriptLine(5, 6, "x"),
            new TranscriptLine(6, 7, "C"),
            new TranscriptLine(7, 8, "C"),
            new TranscriptLine(8, 9, "C"),
        ];
        var collapsed = Diarization.CollapseLoopLines(lines);
        Assert.Equal(["A", "B", "C", "x", "C"], collapsed.Select(l => l.Text).ToArray());
        // the kept line is the first of the run (its times are kept)
        Assert.Equal(1.0, collapsed[1].Start);
        Assert.Equal(4.0, collapsed[2].Start);
    }

    [Fact]
    public void CollapseLoopLines_KeepsDistinctAndShortRepeats()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 1, "Genau."),
            new TranscriptLine(1, 2, "Genau."),
            new TranscriptLine(2, 3, "Weiter."),
        ];
        var collapsed = Diarization.CollapseLoopLines(lines);
        Assert.Equal(3, collapsed.Count);
    }

    // -- end to end -----------------------------------------------------------------------

    [Fact]
    public void AttributeTranscript_LabelsEveryLine()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 2, "Guten Tag."),
            new TranscriptLine(2, 4, ""),
            new TranscriptLine(4, 6, "Sagen Sie das noch einmal?"),
        ];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_00", 0, 2),
            new SpeakerSegment("SPEAKER_01", 4, 6),
        ];
        var text = Diarization.AttributeTranscript(lines, segments);
        Assert.Equal("Speaker 1: Guten Tag.\n\nSpeaker 2: Sagen Sie das noch einmal?\n", text);
    }

    [Fact]
    public void AttributeTranscript_CollapsesLoopsBeforeLabeling()
    {
        var loopText = "Also er hat ein Jahr lang wieder drei gehabt.";
        var lines = new List<TranscriptLine> { new(0, 1, "Anfang.") };
        for (var i = 1; i <= 500; i++)
        {
            lines.Add(new TranscriptLine(i, i + 1, loopText));
        }

        lines.Add(new TranscriptLine(501, 502, "Ende."));
        SpeakerSegment[] segments = [new SpeakerSegment("SPEAKER_00", 0, 600)];
        var text = Diarization.AttributeTranscript(lines, segments);
        Assert.Equal(
            "Speaker 1: Anfang.\nSpeaker 1: " + loopText + "\nSpeaker 1: Ende.\n",
            text);
    }

    [Fact]
    public void AttributeTranscript_UsesTheSavedSpeakerNames()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 2, "Guten Tag."),
            new TranscriptLine(4, 6, "Sagen Sie das noch einmal?"),
        ];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_00", 0, 2),
            new SpeakerSegment("SPEAKER_01", 4, 6),
        ];
        var names = new Dictionary<string, string> { ["SPEAKER_01"] = "Anna" };
        var text = Diarization.AttributeTranscript(lines, segments, names);
        Assert.Equal("Speaker 1: Guten Tag.\nAnna: Sagen Sie das noch einmal?\n", text);
    }

    // -- speaker profiles (the naming UI) --------------------------------------------------

    [Fact]
    public void SpeakerProfiles_SumsTheSpeakingTimePerSpeaker()
    {
        TranscriptLine[] lines = [];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_00", 0, 10),
            new SpeakerSegment("SPEAKER_00", 30, 35),
            new SpeakerSegment("SPEAKER_01", 10, 20),
        ];
        var profiles = Diarization.SpeakerProfiles(lines, segments);
        Assert.Equal(["SPEAKER_00", "SPEAKER_01"], profiles.Select(p => p.SpeakerId).ToArray());
        Assert.Equal(15.0, profiles[0].TotalSeconds);
        Assert.Equal(10.0, profiles[1].TotalSeconds);
        Assert.Equal(["Speaker 1", "Speaker 2"], profiles.Select(p => p.Label).ToArray());
        Assert.All(profiles, p => Assert.Equal([Diarization.NoTextSample], p.SampleLines));
    }

    [Fact]
    public void SpeakerProfiles_SamplesAreTheThreeLongestLinesInOrder()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 2, "kurz"),
            new TranscriptLine(2, 4, "die längste Zeile des Gesprächs überhaupt"),
            new TranscriptLine(4, 6, "eine etwas längere Zeile"),
            new TranscriptLine(6, 8, "noch eine längere Zeile hier"),
            new TranscriptLine(8, 10, "mittel"),
        ];
        SpeakerSegment[] segments = [new SpeakerSegment("SPEAKER_00", 0, 10)];
        var samples = Diarization.SpeakerProfiles(lines, segments)[0].SampleLines;
        // the three longest (41, 28, 24 chars at index 1, 3, 2), back in their
        // chronological order (index 1, 2, 3)
        Assert.Equal(
            ["die längste Zeile des Gesprächs überhaupt", "eine etwas längere Zeile", "noch eine längere Zeile hier"],
            samples);
        var clips = Diarization.SpeakerProfiles(lines, segments)[0].Samples!;
        Assert.Equal([(2.0, 4.0), (4.0, 6.0), (6.0, 8.0)], clips.Select(c => (c.Start, c.End)).ToArray());
        Assert.Equal(samples, clips.Select(c => c.Text).ToArray());
    }

    [Fact]
    public void SpeakerProfiles_OnlyCountsLinesOfTheOwnSpeaker()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 2, "von einem"),
            new TranscriptLine(2, 4, "von zweiem"),
        ];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_00", 0, 2),
            new SpeakerSegment("SPEAKER_01", 2, 4),
        ];
        var profiles = Diarization.SpeakerProfiles(lines, segments);
        Assert.Equal(["von einem"], profiles[0].SampleLines);
        Assert.Equal(["von zweiem"], profiles[1].SampleLines);
    }

    [Fact]
    public void SpeakerProfiles_SkipsEmptyLinesAndUnknownSpeakers()
    {
        TranscriptLine[] lines =
        [
            new TranscriptLine(0, 2, "  "),
            new TranscriptLine(2, 4, "a line"),
        ];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_00", 0, 2),
            new SpeakerSegment("SPEAKER_01", 2, 4),
        ];
        var profiles = Diarization.SpeakerProfiles(lines, segments);
        Assert.Equal([Diarization.NoTextSample], profiles[0].SampleLines); // only an empty line
        Assert.Equal(["a line"], profiles[1].SampleLines);
    }

    [Fact]
    public void SpeakerProfiles_SpeakerWithoutALineGetsItsLongestTurnToListen()
    {
        TranscriptLine[] lines = [new TranscriptLine(0, 10, "one long line of the first speaker")];
        SpeakerSegment[] segments =
        [
            new SpeakerSegment("SPEAKER_00", 0, 10),
            new SpeakerSegment("SPEAKER_01", 2, 3),
            new SpeakerSegment("SPEAKER_01", 5, 7),
        ];
        var profiles = Diarization.SpeakerProfiles(lines, segments);
        Assert.Equal(["one long line of the first speaker"], profiles[0].SampleLines);
        Assert.Equal([Diarization.NoTextSample], profiles[1].SampleLines);
        var clip = Assert.Single(profiles[1].Samples!);
        Assert.Equal(Diarization.NoTextSample, clip.Text);
        Assert.Equal((5.0, 7.0), (clip.Start, clip.End)); // the longest of the speaker's turns
        Assert.Equal(3.0, profiles[1].TotalSeconds);
    }
}
