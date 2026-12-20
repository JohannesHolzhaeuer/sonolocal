using System.Text;
using System.Text.Json;
using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

/// <summary>
/// Builds raw 16 kHz mono 16-bit PCM out of 30 ms frames: the odd parts are
/// loud (alternating ±4000, about -18 dBFS), the even parts are silence.
/// </summary>
internal static class TestPcm
{
    public static byte[] Build(params int[] frameCounts)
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

    /// <summary>Half a second of silence, 2.1 s of tone, half a second of silence, 2.1 s of tone, half a second of silence (188 frames).</summary>
    public static byte[] TwoTones => Build(16, 70, 16, 70, 16);

    /// <summary>Three tones of 2.1 s with half a second of silence around and between them (270 frames).</summary>
    public static byte[] ThreeTones => Build(16, 70, 16, 70, 16, 70, 16);

    /// <summary>-25 dBFS (a quiet syllable: still well above the noise floor, below the -18 dB tone).</summary>
    public const short DipAmplitude = 1843;

    /// <summary>Lowers one frame of <paramref name="pcm"/> to <see cref="DipAmplitude"/>.</summary>
    public static void Soften(byte[] pcm, int frame)
    {
        for (var i = 0; i < Transcribe2.FrameSamples; i++)
        {
            BitConverter.GetBytes((short)(i % 2 == 0 ? DipAmplitude : -DipAmplitude)).CopyTo(pcm, (frame * Transcribe2.FrameSamples + i) * 2);
        }
    }
}

public class Transcribe2Tests
{
    private sealed class FakeServer : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    /// <summary>
    /// A fake llama-server: records its command, reports the given lines
    /// through the log callback when it starts (an exit line when <see
    /// cref="ExitLine"/> is set) and remembers whether it was stopped.
    /// </summary>
    private sealed class Starter
    {
        public List<string[]> Commands { get; } = [];
        public List<FakeServer> Servers { get; } = [];
        public bool Fail { get; set; }
        public string? ExitLine { get; set; }

        /// <summary>The server's log callback of the latest start.</summary>
        public Action<string>? Log { get; private set; }

        public FakeServer? Start(string[] command, Action<string> onLogLine)
        {
            Commands.Add(command);
            Log = onLogLine;
            if (Fail)
            {
                return null;
            }

            onLogLine("llama-server loading the model ...");
            if (ExitLine is not null)
            {
                onLogLine(ExitLine);
            }

            var server = new FakeServer();
            Servers.Add(server);
            return server;
        }

        public Transcribe2Seams Seams(
            Transcribe2.HttpSender? http = null, Func<TimeSpan, CancellationToken, Task>? delay = null, int? readyTimeoutMs = null) =>
            new() { Start = Start, Http = http, Delay = delay, ServerReadyTimeoutMs = readyTimeoutMs };
    }

    /// <summary>
    /// A fake transcription endpoint: answers the health check with <see
    /// cref="HealthStatus"/>, every transcription with the next answer of
    /// <paramref name="answers"/> (the last one repeats), and records the
    /// requests (their bodies and content types). <see cref="OnRequest"/>
    /// runs before every answer.
    /// </summary>
    private sealed class Endpoint
    {
        private readonly string[] _answers;

        public Endpoint(int healthStatus, params string[] answers)
        {
            HealthStatus = healthStatus;
            _answers = answers;
        }

        public int HealthStatus { get; }

        public List<byte[]> Bodies { get; } = [];

        public List<string?> ContentTypes { get; } = [];

        public List<Uri> Uris { get; } = [];

        public int Transcriptions { get; private set; }

        public Action<Uri>? OnRequest { get; set; }

        public Task<(int Status, string Body)> Send(Uri url, byte[]? body, string? contentType, CancellationToken cancellationToken)
        {
            Uris.Add(url);
            if (url.AbsolutePath == "/health")
            {
                return Task.FromResult((HealthStatus, HealthStatus == 200 ? "{\"status\":\"ok\"}" : "not ready"));
            }

            OnRequest?.Invoke(url);
            Bodies.Add(body!);
            ContentTypes.Add(contentType);
            var answer = _answers[Math.Min(Transcriptions, _answers.Length - 1)];
            Transcriptions++;
            return Task.FromResult((200, answer));
        }
    }

    private static string Answer(string text, int? tokens) => tokens is { } count
        ? JsonSerializer.Serialize(new { type = "tokens", text, usage = new { input_tokens = 100, output_tokens = count } })
        : JsonSerializer.Serialize(new { type = "tokens", text });

    /// <summary>A runner that fakes ffmpeg (the decode writes <paramref name="pcm"/>) and fails on anything else.</summary>
    private static SystemDetector.Runner Runner(byte[]? pcm = null, string? decodeError = null, bool writeNothing = false) =>
        (command, _, _) =>
        {
            if (Path.GetFileNameWithoutExtension(command[0]) != "ffmpeg")
            {
                throw new InvalidOperationException($"unexpected command {command[0]}");
            }

            if (decodeError is not null)
            {
                return (1, decodeError);
            }

            if (!writeNothing)
            {
                File.WriteAllBytes(command[^1], pcm ?? TestPcm.TwoTones);
            }

            return (0, "");
        };

    private static string Base(string dir)
    {
        var path = Path.Combine(dir, "1730000000", "transcript");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Theory]
    [InlineData("auto", null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    [InlineData("de", "de")]
    [InlineData("zh", "zh")]
    public void RequestLanguage_PassesTheModelSLanguagesAndDetectsOnAuto(string? language, string? expected) =>
        Assert.Equal(expected, Transcribe2.RequestLanguage(language!));

    [Fact]
    public void RequestLanguage_RejectsALanguageTheModelDoesNotSpeakWithTheWhisperHint()
    {
        var exc = Assert.Throws<ProcessingException>(() => Transcribe2.RequestLanguage("cs"));

        Assert.Equal("Transcribe 2 does not speak cs", exc.Message);
        Assert.Equal("select the whisper transcriber for this profile (it handles every language)", exc.Hint);
    }

    [Fact]
    public void EngineOf_KnowsTranscribe2AndFallsBackToWhisper()
    {
        Assert.Equal(Transcribe2.Engine, Transcribe2.EngineOf(Transcribe2.Engine));
        Assert.Equal(Transcribe2.WhisperEngine, Transcribe2.EngineOf("transcribe"));
        Assert.Equal(Transcribe2.WhisperEngine, Transcribe2.EngineOf(null));
        Assert.Equal([Transcribe2.WhisperEngine, Transcribe2.Engine], Transcribe2.Engines.Select(e => e.Value));
        Assert.Equal(["Whisper", "Cohere Transcribe 2"], Transcribe2.Engines.Select(e => e.Name));
    }

    [Fact]
    public void BuildServerCommand_LaunchesTheServerOnTheLoopbackInterface()
    {
        var command = Transcribe2.BuildServerCommand("C:\\llama\\llama-server.exe", "C:\\models\\dec.gguf", "C:\\models\\mmproj.gguf", 8765, 8);

        Assert.Equal(
            ["C:\\llama\\llama-server.exe", "-m", "C:\\models\\dec.gguf", "--mmproj", "C:\\models\\mmproj.gguf",
             "--host", "127.0.0.1", "--port", "8765", "-t", "8"],
            command);
    }

    [Fact]
    public void BuildDecodeCommand_DecodesToRaw16KhzMonoPcm()
    {
        var command = Transcribe2.BuildDecodeCommand("ffmpeg", "C:\\rec\\a.flac", "C:\\temp\\a.pcm");

        Assert.Equal(
            ["ffmpeg", "-v", "error", "-i", "C:\\rec\\a.flac", "-f", "s16le", "-acodec", "pcm_s16le", "-ac", "1", "-ar", "16000", "-y", "C:\\temp\\a.pcm"],
            command);
    }

    [Fact]
    public void FreePort_ReturnsAUsableLoopbackPort() =>
        Assert.InRange(Transcribe2.FreePort(), 1, 65535);

    [Fact]
    public void MaxTokensFor_ScalesWithThePaddedChunk()
    {
        // 25 tokens per second of the padded audio (28 s + 2 x 0.15 s) plus 60
        Assert.Equal(767, Transcribe2.MaxTokensFor(new TranscribeChunk(0, 28)));
        Assert.Equal(92, Transcribe2.MaxTokensFor(new TranscribeChunk(10, 11)));
    }

    [Theory]
    [InlineData(30, 10, false)] // not enough words to be a loop
    [InlineData(40, 40, false)] // all distinct
    [InlineData(40, 20, false)] // 50 % distinct
    [InlineData(40, 13, true)] // 32.5 % distinct
    [InlineData(100, 5, true)] // a few words repeated
    public void IsLoop_DetectsRepetitiveAnswers(int words, int distinct, bool expected)
    {
        var text = string.Join(' ', Enumerable.Range(0, words).Select(i => $"w{i % distinct}"));
        Assert.Equal(expected, Transcribe2.IsLoop(text));
    }

    [Fact]
    public void IsLoop_IgnoresCase()
    {
        var words = string.Join(' ', Enumerable.Repeat("Ja ja JA", 11));
        Assert.True(Transcribe2.IsLoop(words));
    }

    [Fact]
    public void FrameLevels_MeasuresEveryFrameAndIgnoresTheRemainder()
    {
        // one silent frame, two loud frames, then a partial frame (ignored)
        var pcm = TestPcm.Build(1, 2);
        var levels = Transcribe2.FrameLevels([.. pcm, 0, 0, 0]);

        Assert.Equal(3, levels.Length);
        Assert.Equal(-120f, levels[0]);
        Assert.InRange(levels[1], -18.3f, -18.2f);
        Assert.Equal(levels[1], levels[2]);
    }

    [Fact]
    public void FrameLevels_OfSilenceIsMinus120Db()
    {
        var levels = Transcribe2.FrameLevels(TestPcm.Build(3));

        Assert.Equal([-120f, -120f, -120f], levels);
    }

    [Fact]
    public void Chunks_OfSilenceIsEmpty()
    {
        Assert.Empty(Transcribe2.Chunks(Transcribe2.FrameLevels(TestPcm.Build(100))));
        Assert.Empty(Transcribe2.Chunks([]));
    }

    [Fact]
    public void Chunks_DropsRunsShorterThan300Ms()
    {
        // 5 loud frames (150 ms) between silences
        var levels = Transcribe2.FrameLevels(TestPcm.Build(16, 5, 16));

        Assert.Empty(Transcribe2.Chunks(levels));
    }

    [Fact]
    public void Chunks_BridgesSilencesShorterThan400Ms()
    {
        // tone, 0.3 s of silence, tone: one chunk over both (0.6 s + 0.3 s + 0.6 s)
        var levels = Transcribe2.FrameLevels(TestPcm.Build(16, 20, 10, 20, 16));

        Assert.Equal([new TranscribeChunk(0.48, 1.98)], Transcribe2.Chunks(levels));
    }

    [Fact]
    public void Chunks_SeparatesRunsAtLongerSilences()
    {
        var chunks = Transcribe2.Chunks(Transcribe2.FrameLevels(TestPcm.TwoTones));

        Assert.Equal(2, chunks.Count);
        Assert.Equal(0.48, chunks[0].Start, 3);
        Assert.Equal(2.58, chunks[0].End, 3);
        Assert.Equal(3.06, chunks[1].Start, 3);
        Assert.Equal(5.16, chunks[1].End, 3);
    }

    /// <summary>Asserts a chunk's times (to a millisecond).</summary>
    private static void AssertChunk(double start, double end, TranscribeChunk chunk)
    {
        Assert.Equal(start, chunk.Start, 3);
        Assert.Equal(end, chunk.End, 3);
    }

    [Fact]
    public void Chunks_KeepsARunThatReachesTheEndOfTheRecording()
    {
        // silence, then a tone up to the last frame (no trailing silence)
        var chunks = Transcribe2.Chunks(Transcribe2.FrameLevels(TestPcm.Build(16, 70)));

        Assert.Single(chunks);
        AssertChunk(0.48, 2.58, chunks[0]);
    }

    [Fact]
    public void Chunks_SplitsOverlongRunsAtTheirMiddle()
    {
        // 60 s of tone (a constant level: the split falls on the middle): four chunks of 15 s
        var chunks = Transcribe2.Chunks(Transcribe2.FrameLevels(TestPcm.Build(60, 2000, 60)));

        Assert.Equal(4, chunks.Count);
        AssertChunk(1.8, 16.8, chunks[0]);
        AssertChunk(16.8, 31.8, chunks[1]);
        AssertChunk(31.8, 46.8, chunks[2]);
        AssertChunk(46.8, 61.8, chunks[3]);
    }

    [Fact]
    public void Chunks_SplitsOverlongRunsAtTheirQuietestFrameNearTheMiddle()
    {
        // 3.99 s of tone with a dip at frame 76 (2.28 s, -25 dB, still speech):
        // a 1 s limit splits the run at the dip (the middle's window), and
        // the overlong halves again at their middles
        var pcm = TestPcm.Build(16, 133, 16);
        TestPcm.Soften(pcm, 76);
        var chunks = Transcribe2.Chunks(Transcribe2.FrameLevels(pcm), maxSeconds: 1.0);

        Assert.Equal(0.48, chunks[0].Start, 3);
        Assert.Equal(4.47, chunks[^1].End, 3);
        Assert.Contains(chunks, c => Math.Abs(c.End - 2.28) < 0.0005); // the split at the dip
        Assert.All(chunks, c => Assert.InRange(c.End - c.Start, 0.3 - 1e-9, 1.0 + 1e-9));
        for (var i = 1; i < chunks.Count; i++)
        {
            Assert.Equal(chunks[i - 1].End, chunks[i].Start, 6); // no gap, no overlap
        }
    }

    [Fact]
    public void Chunks_DropsASplitThatLeavesNothing()
    {
        // 17 loud frames with the quietest one (frame 20, -25 dB) in the
        // middle's window: a 0.5 s limit splits at frame 20, and the 4 frames
        // in front of it are shorter than 0.3 s (dropped)
        var pcm = TestPcm.Build(16, 17, 16);
        TestPcm.Soften(pcm, 20);
        var chunks = Transcribe2.Chunks(Transcribe2.FrameLevels(pcm), maxSeconds: 0.5);

        Assert.Equal([new TranscribeChunk(0.6, 0.99)], chunks);
    }

    [Fact]
    public void WavOf_FramesTheChunkWithItsContext()
    {
        var pcm = TestPcm.TwoTones;
        var wav = Transcribe2.WavOf(pcm, new TranscribeChunk(0.48, 2.58));

        Assert.Equal(44 + 76800, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(36 + 76800, BitConverter.ToInt32(wav, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(wav, 12, 4));
        Assert.Equal(16, BitConverter.ToInt32(wav, 16));
        Assert.Equal((short)1, BitConverter.ToInt16(wav, 20));
        Assert.Equal((short)1, BitConverter.ToInt16(wav, 22));
        Assert.Equal(16000, BitConverter.ToInt32(wav, 24));
        Assert.Equal(32000, BitConverter.ToInt32(wav, 28));
        Assert.Equal((short)2, BitConverter.ToInt16(wav, 32));
        Assert.Equal((short)16, BitConverter.ToInt16(wav, 34));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal(76800, BitConverter.ToInt32(wav, 40));
        Assert.Equal(pcm.AsSpan(5280 * 2, 76800).ToArray(), wav[44..]);
    }

    [Fact]
    public void WavOf_ClampsTheContextToTheRecording()
    {
        var pcm = TestPcm.TwoTones; // 90240 samples

        var start = Transcribe2.WavOf(pcm, new TranscribeChunk(0, 1.0));
        Assert.Equal(44 + (33 * 480 + 2400) * 2, start.Length); // no context before the start
        var end = Transcribe2.WavOf(pcm, new TranscribeChunk(5.16, 5.64));
        Assert.Equal(44 + (90240 - (172 * 480 - 2400)) * 2, end.Length); // no context after the end
        Assert.Equal(pcm.AsSpan((172 * 480 - 2400) * 2, (90240 - (172 * 480 - 2400)) * 2).ToArray(), end[44..]);
    }

    [Fact]
    public void Multipart_CarriesTheFileTheLanguageAndTheDecodingSettings()
    {
        var wav = new byte[] { 1, 2, 3, 4 };
        var (body, contentType) = Transcribe2.Multipart(wav, "de", 767, "bound");

        Assert.Equal("multipart/form-data; boundary=bound", contentType);
        var text = Encoding.UTF8.GetString(body);
        Assert.Contains("Content-Disposition: form-data; name=\"response_format\"\r\n\r\njson\r\n", text);
        Assert.Contains("Content-Disposition: form-data; name=\"temperature\"\r\n\r\n0.0\r\n", text);
        Assert.Contains("Content-Disposition: form-data; name=\"max_tokens\"\r\n\r\n767\r\n", text);
        Assert.Contains("Content-Disposition: form-data; name=\"language\"\r\n\r\nde\r\n", text);
        Assert.Contains("Content-Disposition: form-data; name=\"file\"; filename=\"chunk.wav\"\r\nContent-Type: audio/wav\r\n\r\n", text);
        Assert.EndsWith("\r\n--bound--\r\n", text);
        Assert.True(body.AsSpan().IndexOf(wav) >= 0); // the wav bytes are the file's payload
    }

    [Fact]
    public void Multipart_OmitsTheLanguageWhenTheModelDetectsIt()
    {
        var (body, _) = Transcribe2.Multipart([1], null, 60, "b");

        Assert.DoesNotContain("name=\"language\"", Encoding.UTF8.GetString(body));
    }

    [Fact]
    public void ParseResponse_ReadsTheTextAndTheTokenCount()
    {
        var (text, tokens) = Transcribe2.ParseResponse(Answer("  Guten   Tag,\nwie geht es? ", 42));

        Assert.Equal("Guten Tag, wie geht es?", text);
        Assert.Equal(42, tokens);
    }

    [Theory]
    [InlineData("""{"text": "only text"}""", "only text", null)]
    [InlineData("""{"usage": {"output_tokens": 7}}""", "", 7)]
    [InlineData("""{"text": 42, "usage": {"output_tokens": "7"}}""", "", null)]
    [InlineData("""{"usage": "none"}""", "", null)]
    [InlineData("""{"text": "x", "usage": {"output_tokens": 1.5}}""", "x", null)]
    [InlineData("""[]""", "", null)]
    public void ParseResponse_ToleratesMissingAndMistypedParts(string json, string expectedText, int? expectedTokens)
    {
        var (text, tokens) = Transcribe2.ParseResponse(json);

        Assert.Equal(expectedText, text);
        Assert.Equal(expectedTokens, tokens);
    }

    [Fact]
    public void ParseResponse_RejectsInvalidJson() =>
        Assert.ThrowsAny<JsonException>(() => Transcribe2.ParseResponse("<html>oops</html>"));

    [Fact]
    public void Outputs_WritesTheTranscriptAndTheTimingTsv()
    {
        var (transcript, tsv) = Transcribe2.Outputs(
        [
            new(new TranscribeChunk(0.48, 2.58), "Guten Tag."),
            new(new TranscribeChunk(3.06, 5.16), "Wie geht es?"),
        ]);

        Assert.Equal("Guten Tag.\nWie geht es?\n", transcript);
        Assert.Equal(
            "start\tend\tspeaker\ttext\n0.480\t2.580\t\tGuten Tag.\n3.060\t5.160\t\tWie geht es?\n",
            tsv);
    }

    // -- the orchestration ------------------------------------------------------------

    [Fact]
    public async Task Transcribe_SendsEveryChunkAndWritesTheTranscriptAndTheTsv()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var endpoint = new Endpoint(200, Answer("Guten Tag.", 10), Answer("Wie geht es?", 12));
        var milestones = new List<string>();
        var progress = new List<int>();
        var outputs = new List<string>();
        var logs = new List<string>();
        var commands = new List<string[]>();
        var runner = Runner();
        var scratch = Path.Combine(dir.Path, "scratch");

        var transcript = await Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            scratch, (command, env, timeout) =>
            {
                commands.Add(command);
                return runner(command, env, timeout);
            }, milestones.Add, 8,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(endpoint.Send), language: "de", onProgress: progress.Add,
            onLogLine: logs.Add, onOutput: outputs.Add);

        Assert.Equal(Base(dir.Path) + ".txt", transcript);
        Assert.Equal("Guten Tag.\nWie geht es?\n", File.ReadAllText(transcript));
        Assert.Equal(
            "start\tend\tspeaker\ttext\n0.480\t2.580\t\tGuten Tag.\n3.060\t5.160\t\tWie geht es?\n",
            File.ReadAllText(Base(dir.Path) + ".tsv"));
        // the decode through the runner; its raw audio is deleted again
        var decode = commands.Single();
        Assert.Equal("ffmpeg", decode[0]);
        Assert.StartsWith(scratch, decode[^1]);
        Assert.False(File.Exists(decode[^1]));
        // the server through the starter, stopped at the end
        var server = starter.Commands.Single();
        Assert.Equal(
            ["llama-server", "-m", "dec.gguf", "--mmproj", "mmproj.gguf", "--host", "127.0.0.1", "--port", server[8], "-t", "8"],
            server);
        Assert.True(starter.Servers.Single().Disposed);
        // two requests to the transcription endpoint, each with the language
        Assert.Equal(2, endpoint.Transcriptions);
        Assert.All(endpoint.Bodies, body => Assert.Contains("name=\"language\"\r\n\r\nde\r\n", Encoding.UTF8.GetString(body)));
        Assert.All(endpoint.ContentTypes, type => Assert.StartsWith("multipart/form-data; boundary=", type));
        Assert.Equal($"/health", endpoint.Uris[0].AbsolutePath);
        Assert.All(endpoint.Uris.Skip(1), uri => Assert.Equal("/v1/audio/transcriptions", uri.AbsolutePath));
        Assert.All(endpoint.Uris, uri => Assert.Equal(server[8], uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal([50, 100], progress);
        Assert.Equal(["Guten Tag.\n", "Guten Tag.\nWie geht es?\n"], outputs);
        Assert.Equal(["llama-server loading the model ..."], logs);
        Assert.Contains(milestones, m => m == "rec.flac: 2 chunk(s) to transcribe");
        Assert.Contains(milestones, m => m == "rec.flac: Transcribe 2 is ready");
        Assert.Contains(milestones, m => m.StartsWith("rec.flac: Transcribe 2 server ready after", StringComparison.Ordinal));
        Assert.DoesNotContain(milestones, m => m.Contains("discarded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Transcribe_OmitsTheLanguageOnAutoAndForwardsNothingOnceReady()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var logs = new List<string>();
        // the endpoint reports a request line through the server's log while
        // it answers: the server is ready then, so the line is not forwarded
        var endpoint = new Endpoint(200, Answer("Hallo", 3)) { OnRequest = _ => starter.Log?.Invoke("srv: request received") };

        await Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(endpoint.Send), onLogLine: logs.Add);

        Assert.DoesNotContain(endpoint.Bodies, body => Encoding.UTF8.GetString(body).Contains("name=\"language\"", StringComparison.Ordinal));
        Assert.Equal(["llama-server loading the model ..."], logs);
    }

    [Fact]
    public async Task Transcribe_WithoutALogCallbackStillLoadsTheServer()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var endpoint = new Endpoint(200, Answer("Hallo", 3));

        await Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(endpoint.Send));

        Assert.True(starter.Servers.Single().Disposed);
    }

    [Fact]
    public async Task Transcribe_DiscardsLoopingCappedAndEmptyAnswers()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var loop = string.Join(' ', Enumerable.Repeat("ja nein", 30));
        var endpoint = new Endpoint(200,
            Answer(loop, 5),
            Answer("capped", Transcribe2.MaxTokensFor(new TranscribeChunk(3.06, 5.16))),
            Answer("  Dritter Eintrag  ", 4));
        var milestones = new List<string>();
        var outputs = new List<string>();

        await Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(TestPcm.ThreeTones), milestones.Add, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(endpoint.Send), onOutput: outputs.Add);

        // the first chunk loops (discarded); the second hits the cap
        // (discarded); the third is kept as one collapsed line
        Assert.Equal("Dritter Eintrag\n", File.ReadAllText(Base(dir.Path) + ".txt"));
        Assert.Equal("start\tend\tspeaker\ttext\n5.640\t7.740\t\tDritter Eintrag\n", File.ReadAllText(Base(dir.Path) + ".tsv"));
        Assert.Contains(milestones, m => m == "rec.flac: 2 looping answer(s) discarded");
        Assert.Equal(["Dritter Eintrag\n"], outputs);
    }

    [Fact]
    public async Task Transcribe_AnEmptyAnswerIsNotADiscardedLoop()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var endpoint = new Endpoint(200, Answer("  ", 1), Answer("Hallo", 2));
        var milestones = new List<string>();

        await Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), milestones.Add, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(endpoint.Send));

        Assert.Equal("Hallo\n", File.ReadAllText(Base(dir.Path) + ".txt"));
        Assert.DoesNotContain(milestones, m => m.Contains("discarded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Transcribe_FailsWhenEveryAnswerIsDiscarded()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var endpoint = new Endpoint(200, Answer(string.Join(' ', Enumerable.Repeat("ja", 40)), 5));
        var progress = new List<int>();

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(endpoint.Send), onProgress: progress.Add));

        Assert.Equal("Transcribe 2 finished, but produced no transcript", exc.Message);
        Assert.Equal([50, 100], progress);
        Assert.False(File.Exists(Base(dir.Path) + ".txt"));
        Assert.False(File.Exists(Base(dir.Path) + ".tsv"));
        Assert.True(starter.Servers.Single().Disposed);
    }

    [Fact]
    public async Task Transcribe_FailsWhenTheAudioHasNoSpeech()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        Write(Base(dir.Path) + ".tsv", "stale timing"); // a stale timing file

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(TestPcm.Build(50)), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams()));

        Assert.Equal("Transcribe 2 found no speech in the audio", exc.Message);
        Assert.Empty(starter.Commands); // the server is not started for silence
        Assert.False(File.Exists(Base(dir.Path) + ".tsv")); // the stale timing file is gone
    }

    [Fact]
    public async Task Transcribe_FailsWhenTheDecodeFails()
    {
        using var dir = new TempDir();
        var starter = new Starter();

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "missing.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(decodeError: "boom"), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams()));

        Assert.Equal("could not decode the audio for Transcribe 2 (exit code 1): boom", exc.Message);
        Assert.Empty(starter.Commands);
    }

    [Fact]
    public async Task Transcribe_FailsWhenTheDecodeWritesNothing()
    {
        using var dir = new TempDir();
        var starter = new Starter();

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(writeNothing: true), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams()));

        Assert.StartsWith("could not decode the audio for Transcribe 2 (exit code 0):", exc.Message);
        Assert.Empty(starter.Commands);
    }

    [Fact]
    public async Task Transcribe_FailsWhenTheLanguageIsNotSpoken()
    {
        using var dir = new TempDir();
        var starter = new Starter();

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(), language: "cs"));

        Assert.Equal("select the whisper transcriber for this profile (it handles every language)", exc.Hint);
        Assert.Empty(starter.Commands);
    }

    [Fact]
    public async Task Transcribe_FailsWhenTheServerCannotStart()
    {
        using var dir = new TempDir();
        var starter = new Starter { Fail = true };
        var outputs = new List<string>();

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(), onOutput: outputs.Add));

        Assert.Equal("the Transcribe 2 server (llama-server) could not be started", exc.Message);
        Assert.Equal([""], outputs);
    }

    [Fact]
    public async Task Transcribe_FailsWhenTheRealServerCannotStart()
    {
        using var dir = new TempDir();
        // the decode is faked (it writes the audio whatever the command);
        // no server seams: the real starter cannot start a server that does not exist
        SystemDetector.Runner runner = (command, _, _) =>
        {
            File.WriteAllBytes(command[^1], TestPcm.TwoTones);
            return (0, "");
        };

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", Path.Combine(dir.Path, "no-llama-server"), "Transcribe 2",
            "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), runner, _ => { }, 4, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("the Transcribe 2 server (llama-server) could not be started", exc.Message);
    }

    [Fact]
    public async Task Transcribe_FailsWhenTheServerExitsWhileLoadingAndRestoresThePreviousTranscript()
    {
        using var dir = new TempDir();
        var starter = new Starter { ExitLine = $"{Transcribe2.ServerExit} with code 1" };
        var endpoint = new Endpoint(0);
        Write(Base(dir.Path) + ".txt", "PREVIOUS TRANSCRIPT");

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(endpoint.Send)));

        Assert.Equal($"the Transcribe 2 server stopped while loading: {Transcribe2.ServerExit} with code 1", exc.Message);
        Assert.True(starter.Servers.Single().Disposed);
        Assert.Equal("PREVIOUS TRANSCRIPT", File.ReadAllText(Base(dir.Path) + ".txt")); // restored, also without a live-output callback
    }

    [Fact]
    public async Task Transcribe_FailsWhenTheServerIsNotReadyInTime()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var endpoint = new Endpoint(503);

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(endpoint.Send, (_, token) => Task.Delay(300, token), readyTimeoutMs: 200)));

        Assert.Equal("the Transcribe 2 server did not become ready within 0 s", exc.Message);
        Assert.True(starter.Servers.Single().Disposed);
    }

    [Fact]
    public async Task Transcribe_FailsWhenAChunkRequestFails()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var http = (Transcribe2.HttpSender)((url, body, type, token) =>
            Task.FromResult(url.AbsolutePath == "/health" ? (200, "ok") : (500, "server error: details")));

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(http)));

        Assert.Equal("Transcribe 2 failed on a chunk (500): server error: details", exc.Message);
        Assert.True(starter.Servers.Single().Disposed);
    }

    [Fact]
    public async Task Transcribe_FailsOnAnAnswerThatIsNotJson()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var http = (Transcribe2.HttpSender)((url, body, type, token) =>
            Task.FromResult(url.AbsolutePath == "/health" ? (200, "ok") : (200, "<html>not the API</html>")));

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(http)));

        Assert.Equal("Transcribe 2 returned an unexpected answer: <html>not the API</html>", exc.Message);
    }

    [Fact]
    public async Task Transcribe_AFailingRetranscriptionRestoresThePreviousTranscript()
    {
        using var dir = new TempDir();
        var starter = new Starter();
        var http = (Transcribe2.HttpSender)((url, body, type, token) =>
            Task.FromResult(url.AbsolutePath == "/health" ? (200, "ok") : (500, "boom")));
        Write(Base(dir.Path) + ".txt", "PREVIOUS TRANSCRIPT");
        Write(Base(dir.Path) + ".tsv", "previous timing");
        var outputs = new List<string>();

        var exc = await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(http), onOutput: outputs.Add));

        Assert.Equal("Transcribe 2 failed on a chunk (500): boom", exc.Message);
        Assert.Equal("PREVIOUS TRANSCRIPT", File.ReadAllText(Base(dir.Path) + ".txt"));
        Assert.Equal("previous timing", File.ReadAllText(Base(dir.Path) + ".tsv")); // kept: the text it times is restored
        Assert.Equal(["PREVIOUS TRANSCRIPT"], outputs);
    }

    [Fact]
    public async Task Transcribe_AnEmptyPreviousTranscriptIsNotRestored()
    {
        using var dir = new TempDir();
        var starter = new Starter { Fail = true };
        Write(Base(dir.Path) + ".txt", "");
        Write(Base(dir.Path) + ".tsv", "stale");
        var outputs = new List<string>();

        await Assert.ThrowsAsync<ProcessingException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            cancellationToken: TestContext.Current.CancellationToken, seams: starter.Seams(), onOutput: outputs.Add));

        Assert.False(File.Exists(Base(dir.Path) + ".txt")); // the empty file is not a transcript
        Assert.False(File.Exists(Base(dir.Path) + ".tsv"));
        Assert.Equal([""], outputs);
    }

    [Fact]
    public async Task Transcribe_ACancellationStopsTheServerAndLeavesNoTranscript()
    {
        using var dir = new TempDir();
        using var cts = new CancellationTokenSource();
        var starter = new Starter();
        var http = (Transcribe2.HttpSender)((url, body, type, token) =>
        {
            if (url.AbsolutePath == "/health")
            {
                return Task.FromResult((200, "ok"));
            }

            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult((200, Answer("never", 1)));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            seams: starter.Seams(http), cancellationToken: cts.Token));

        Assert.True(starter.Servers.Single().Disposed);
        Assert.False(File.Exists(Base(dir.Path) + ".txt"));
    }

    [Fact]
    public async Task Transcribe_ACancellationWhileLoadingStopsTheServer()
    {
        using var dir = new TempDir();
        using var cts = new CancellationTokenSource();
        var starter = new Starter();
        var http = (Transcribe2.HttpSender)((url, body, type, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult((200, "ok"));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transcribe2.Transcribe(
            "ffmpeg", "llama-server", "Transcribe 2", "dec.gguf", "mmproj.gguf", "rec.flac", Base(dir.Path),
            Path.Combine(dir.Path, "scratch"), Runner(), _ => { }, 4,
            seams: starter.Seams(http), cancellationToken: cts.Token));

        Assert.True(starter.Servers.Single().Disposed);
    }

    [Fact]
    public async Task StartServer_ReturnsTheRunningServer()
    {
        var starter = new Starter();
        var endpoint = new Endpoint(200);
        var milestones = new List<string>();

        using var server = await Transcribe2.StartServerAsync(
            "llama-server", "dec.gguf", "mmproj.gguf", 8765, 8, starter.Start, endpoint.Send, Task.Delay, Transcribe2.ServerReadyTimeoutMs,
            milestones.Add, null, TestContext.Current.CancellationToken);

        Assert.Same(starter.Servers.Single(), server);
        Assert.Equal(2, milestones.Count);
        Assert.StartsWith("Transcribe 2 server ready after", milestones[0], StringComparison.Ordinal);
        Assert.Equal("Transcribe 2 is ready", milestones[1]);
        Assert.Equal("http://127.0.0.1:8765/health", endpoint.Uris.Single().ToString());
    }
}

public class Transcribe2LlamaRuntimeTests
{
    [Theory]
    [InlineData("b13539", true)]
    [InlineData("src-b13539", true)]
    [InlineData("B20000", true)]
    [InlineData("b13538", false)]
    [InlineData("b12969", false)]
    [InlineData("v1.2.0", true)]
    [InlineData("src-v1.2.0", true)]
    [InlineData("V1.2.0", true)]
    [InlineData("v1.2.1", true)]
    [InlineData("v2.0.0", true)]
    [InlineData("v1.1.9", false)]
    [InlineData("v1.1.1", false)]
    [InlineData("b", false)]
    [InlineData("bx", false)]
    [InlineData("v", false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData(null, false)]
    [InlineData("nonsense", false)]
    public void SupportsTranscribe2_GatesTheLlamaCppVersion(string? version, bool expected) =>
        Assert.Equal(expected, LlamaRuntime.SupportsTranscribe2(version));
}

public class Transcribe2CatalogTests
{
    [Fact]
    public void TranscribeModels_ListsTheOfficialGgufs()
    {
        Assert.Equal(["Transcribe 2", "Transcribe 2 Nano"], Models.TranscribeModels.Select(m => m.Name));
        Assert.All(Models.TranscribeModels, m => Assert.Equal(Transcribe2.Family, m.Family));
        Assert.All(Models.TranscribeModels, m => Assert.StartsWith("ggml-org/cohere-transcribe-2.0", m.Repo, StringComparison.Ordinal));
        Assert.All(Models.TranscribeModels, m => Assert.Single(m.AdditionalFiles));
        Assert.All(Models.TranscribeModels, m => Assert.StartsWith("mmproj-", m.AdditionalFiles[0], StringComparison.Ordinal));
        Assert.All(Models.TranscribeModels, m => Assert.Equal(64, m.Sha256!.Length));
        Assert.All(Models.TranscribeModels, m => Assert.Equal(64, m.HashOf(m.AdditionalFiles[0])!.Length));
    }

    [Fact]
    public void Resolve_AndAll_KnowTheTranscribeFamily()
    {
        var big = Models.TranscribeModels[0];
        var nano = Models.TranscribeModels[1];
        var hub = new ModelInfo(Transcribe2.Family, "hub", "o/r", "hub.gguf", 1f, 1f, 1f, 1f, "Hugging Face: o/r");

        Assert.Same(nano, Models.Resolve(Transcribe2.Family, nano.File));
        Assert.Same(hub, Models.Resolve(Transcribe2.Family, "hub.gguf", [hub]));
        var local = Models.Resolve(Transcribe2.Family, "dropped.gguf");
        Assert.Equal("dropped.gguf", local.File);
        Assert.Equal(Transcribe2.Family, local.Family);
        Assert.Equal([big, nano, hub], Models.All(Transcribe2.Family, [hub, new("llama", "x", "y", "z.gguf", 0, 0, 0, 0)]));
        Assert.Equal([big, nano], Models.All(Transcribe2.Family));
    }

    [Fact]
    public void Estimate_ScalesWithTheAudioLengthLikeWhisper()
    {
        var big = Models.TranscribeModels[0];

        Assert.Equal("CPU: 10-min audio ≈ 2 min", big.Estimate("cpu"));
        Assert.Equal("GPU: 10-min audio ≈ 48 s", big.Estimate("vulkan"));
        Assert.Equal(0.48, Models.EstimateMinutes(big, 20, "cpu")!.Value, 6);
        Assert.Equal(0.16, Models.EstimateMinutes(big, 20, "cuda")!.Value, 6);
        Assert.Null(Models.EstimateMinutes(big, null, "cpu"));
        Assert.Equal("≈ 14 s", Models.EstimateRun(big, 10, "cpu"));
    }
}

public class Transcribe2ProfileTests
{
    [Fact]
    public void Profile_TranscriberDefaultsToWhisperAndNamesTranscribe2InTheSummary()
    {
        var whisper = new Profile("p");
        var transcribe = new Profile("p", Transcriber: Transcribe2.Engine);

        Assert.Equal(Transcribe2.WhisperEngine, whisper.Transcriber);
        Assert.False(whisper.UsesTranscribe2);
        Assert.DoesNotContain("Transcribe 2", whisper.Summary);
        Assert.True(transcribe.UsesTranscribe2);
        Assert.Contains(" - Transcribe 2 - ", transcribe.Summary);
    }

    [Fact]
    public void Resolve_CarriesTheProfileSEngineAndDefaultsToWhisper()
    {
        var transcribe = new Profile("p", Transcriber: Transcribe2.Engine);

        Assert.Equal(Transcribe2.Engine, Profile.Resolve(new FileSettings(Profile: "p"), [transcribe], null, false, false).Transcriber);
        Assert.True(Profile.Resolve(new FileSettings(Profile: "p"), [transcribe], null, false, false).UsesTranscribe2);
        Assert.Equal(Transcribe2.WhisperEngine, Profile.Resolve(new FileSettings(Profile: "p"), [new Profile("p")], null, false, false).Transcriber);
        Assert.Equal(Transcribe2.WhisperEngine, Profile.Resolve(null, [], null, false, false).Transcriber);
    }

    [Theory]
    [InlineData("""{"name": "p", "transcriber": "transcribe2"}""", Transcribe2.Engine)]
    [InlineData("""{"name": "p", "transcriber": "nonsense"}""", Transcribe2.WhisperEngine)]
    [InlineData("""{"name": "p", "transcriber": 42}""", Transcribe2.WhisperEngine)]
    [InlineData("""{"name": "p"}""", Transcribe2.WhisperEngine)]
    public void Load_ReadsTheTranscriberAndTreatsTheUnknownAsWhisper(string profileJson, string expected)
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            $$"""{"schema": 21, "recordings_dir": "D:\\recordings", "transcribe_model": "cohere-transcribe-2.0-nano-Q8_0.gguf", "profiles": [{{profileJson}}]}""");

        var settings = AppState.Load(dir.Path)!;

        Assert.Equal(expected, Assert.Single(settings.Profiles).Transcriber);
        Assert.Equal("cohere-transcribe-2.0-nano-Q8_0.gguf", settings.TranscribeModel);
    }

    [Fact]
    public void Save_WritesTheTranscriberOnlyWhenItIsTranscribe2()
    {
        using var dir = new TempDir();
        var settings = new AppSettings(@"D:\recordings", "ble", null, null, null, TranscribeModel: "cohere-transcribe-2.0-nano-Q8_0.gguf")
        {
            Profiles = [new Profile("w"), new Profile("t", Transcriber: Transcribe2.Engine)],
        };

        AppState.Save(settings, dir.Path);

        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
        var root = document.RootElement;
        Assert.Equal("cohere-transcribe-2.0-nano-Q8_0.gguf", root.GetProperty("transcribe_model").GetString());
        var profiles = root.GetProperty("profiles");
        Assert.False(profiles[0].TryGetProperty("transcriber", out _));
        Assert.Equal(Transcribe2.Engine, profiles[1].GetProperty("transcriber").GetString());
    }

    [Fact]
    public void Save_WritesNoTranscribeModelWhenNoneIsSelected()
    {
        using var dir = new TempDir();
        var settings = new AppSettings(@"D:\recordings", "ble", null, null, null);

        AppState.Save(settings, dir.Path);

        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.Path, AppState.FileName)));
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("transcribe_model").ValueKind);
    }

    [Fact]
    public void Load_Schema20IsAccepted()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, AppState.FileName),
            """{"schema": 20, "recordings_dir": "D:\\recordings"}""");

        Assert.NotNull(AppState.Load(dir.Path));
    }
}

public class Transcribe2EstimateTests
{
    private static readonly ModelInfo Whisper = Models.WhisperModels[0];
    private static readonly ModelInfo Llama = Models.LlamaModels[0];
    private static readonly ModelInfo Transcribe = Models.TranscribeModels[0];

    [Fact]
    public void ForRecording_Transcribe2RunsOnTheLlamaBackend()
    {
        using var lib = new Library();
        lib.Flac("1730000000", 600);

        var whisperSteps = ProcessingEstimate.ForRecording(
            lib.RecordingsDir, "1730000000", false, false, false, Whisper, Llama, "cpu", "vulkan");
        var transcribeSteps = ProcessingEstimate.ForRecording(
            lib.RecordingsDir, "1730000000", false, false, false, Whisper, Llama, "cpu", "vulkan", transcribe: Transcribe);

        Assert.Equal(Models.EstimateMinutes(Whisper, 10, "cpu")!.Value * 60, whisperSteps.Single(s => s.Step == ProcessingStep.Transcribe).Seconds, 6);
        Assert.Equal(Models.EstimateMinutes(Transcribe, 10, "vulkan")!.Value * 60, transcribeSteps.Single(s => s.Step == ProcessingStep.Transcribe).Seconds, 6);
    }

    [Fact]
    public void ForRun_EachRecordingTakesItsOwnEngine()
    {
        using var lib = new Library();
        lib.Flac("1730000000", 600);
        lib.Flac("1730000001", 600);

        var estimates = ProcessingEstimate.ForRun(
            [("1730000000", null, false, false, false, null), ("1730000001", null, false, false, false, Transcribe)],
            lib.RecordingsDir, Whisper, Llama, "cpu", "vulkan");

        var transcribeSteps = estimates.Where(e => e.Step == ProcessingStep.Transcribe).ToList();
        Assert.Equal(2, transcribeSteps.Count);
        Assert.Equal(Models.EstimateMinutes(Whisper, 10, "cpu")!.Value * 60, transcribeSteps[0].Seconds, 3);
        Assert.Equal(Models.EstimateMinutes(Transcribe, 10, "vulkan")!.Value * 60, transcribeSteps[1].Seconds, 3);
    }

    private sealed class Library : IDisposable
    {
        private readonly TempDir _tmp = new("estimate");

        public string RecordingsDir => System.IO.Path.Combine(_tmp.Path, "recordings");

        public Library()
        {
            Directory.CreateDirectory(RecordingsDir);
        }

        /// <summary>Writes the recording's audio as a FLAC header of the given length (and nothing else).</summary>
        public void Flac(string id, double seconds)
        {
            // "fLaC", then the STREAMINFO block header and its sample rate (20 bits) and total sample count (36 bits)
            var streamInfo = new byte[34];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(
                streamInfo.AsSpan(10), (16_000ul << 44) | ((ulong)(seconds * 16_000) & 0xFFFFFFFFFL));
            var dir = System.IO.Path.Combine(RecordingsDir, id);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(System.IO.Path.Combine(dir, id + ".flac"), [.. "fLaC"u8, 0x00, 0x00, 0x00, 34, .. streamInfo]);
        }

        public void Dispose() => _tmp.Dispose();
    }
}
