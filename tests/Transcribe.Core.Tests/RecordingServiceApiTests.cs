using System.Net;
using System.Text;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class RecordingServiceApiTests
{
    private const string LlamaStdout =
        "banner\n> prompt with TRANSCRIPT>>>\nSUMMARY TEXT\n[ Prompt: 1.0 t/s | Generation: 1.0 t/s ]\n";

    private static ApiEndpointSettings Api(string model = "test-model") =>
        new(true, "http://other-host:8080/v1", model, "secret");

    private static OpenAiApi FakeApi(string body, Action<HttpRequestMessage>? inspect = null) => new((request, _) =>
    {
        inspect?.Invoke(request);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
    });

    private static RecordingService CreateService(
        TempDir dir, OpenAiApi? api = null, string? version = "b12969",
        List<string[]>? commands = null, bool failLocalCalls = false,
        Action<LiveOutputUpdate>? liveOutput = null)
    {
        return new RecordingService(dir.Path, dir.Path, liveOutput: liveOutput, seams: new RecordingService.RecordingServiceSeams
        {
            OpenAi = api,
            CheckTool = _ => new ToolStatus(Tools.Llama, true, Version: version),
            Runner = (command, _, _) =>
            {
                if (failLocalCalls)
                {
                    throw new InvalidOperationException("local runner must not be called");
                }

                commands?.Add(command);
                return (0, LlamaStdout);
            },
            EnsureModel = (model, _) => failLocalCalls
                ? throw new InvalidOperationException("local model download must not be called")
                : Task.FromResult(model.File),
            FindTool = spec => failLocalCalls
                ? throw new InvalidOperationException("local tool lookup must not be called")
                : spec.Name,
        });
    }

    [Fact]
    public async Task TranscribeAsync_ApiWritesDeduplicatedTranscriptAndSegments()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/rec.wav", "wav");
        Uri? uri = null;
        var api = FakeApi(
            """{"text":"hallo\nhallo\nhallo\nwelt","segments":[{"start":0,"end":1.25,"text":" hallo"},{"start":1.25,"end":2.5,"text":"welt"}]}""",
            request => uri = request.RequestUri);
        var service = CreateService(dir, api, failLocalCalls: true);
        service.WhisperApi = Api("whisper-large-v3");

        var transcript = await service.TranscribeAsync("rec", Models.WhisperModels[0], cancellationToken: CancellationToken.None);

        Assert.Equal("http://other-host:8080/v1/audio/transcriptions", uri!.ToString());
        Assert.Equal("hallo\nwelt\n", File.ReadAllText(transcript));
        var tsv = File.ReadAllText(Path.ChangeExtension(transcript, ".tsv"));
        Assert.Contains("0.000\t1.250\t\t hallo", tsv);
        Assert.Contains("1.250\t2.500\t\twelt", tsv);
    }

    [Fact]
    public async Task TranscribeAsync_ApiCancellationLeavesNoTranscript()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/rec.wav", "wav");
        var api = new OpenAiApi((_, _) => throw new OperationCanceledException());
        var service = CreateService(dir, api, failLocalCalls: true);
        service.WhisperApi = Api();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.TranscribeAsync("rec", Models.WhisperModels[0], cancellationToken: new CancellationToken(canceled: true)));

        Assert.False(File.Exists(Recordings.TranscriptPath(dir.Path, "rec")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "rec", "transcript.tsv")));
    }

    [Fact]
    public async Task TranscribeAsync_ApiRejectsAnEmptyTranscript()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/rec.wav", "wav");
        var api = FakeApi("""{"text":"   ","segments":[]}""");
        var service = CreateService(dir, api, failLocalCalls: true);
        service.WhisperApi = Api();

        await Assert.ThrowsAsync<ProcessingException>(() =>
            service.TranscribeAsync("rec", Models.WhisperModels[0], cancellationToken: CancellationToken.None));

        Assert.False(File.Exists(Recordings.TranscriptPath(dir.Path, "rec")));
    }

    [Fact]
    public async Task SummarizeAsync_ApiDoesNotCheckTheLocalQwenRuntime()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/transcript.txt", "Das Transkript");
        var api = FakeApi("""{"choices":[{"message":{"content":" Die Zusammenfassung "}}]}""");
        var service = CreateService(dir, api, version: "b1", failLocalCalls: true);
        service.LlamaApi = Api("qwen4-35b-a3b");
        var qwen4 = Models.LlamaModels.Single(m => m.Name.Contains("IQ4_XS", StringComparison.Ordinal));
        var outPath = Recordings.SummaryPath(dir.Path, "rec");

        Assert.Equal(outPath, await service.SummarizeAsync("rec", qwen4, cancellationToken: CancellationToken.None));
        Assert.Equal("Die Zusammenfassung\n", File.ReadAllText(outPath));
    }

    [Fact]
    public async Task SummarizeAsync_ApiCancellationLeavesNoSummary()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/transcript.txt", "Das Transkript");
        var api = new OpenAiApi((_, _) => throw new OperationCanceledException());
        var service = CreateService(dir, api, failLocalCalls: true);
        service.LlamaApi = Api();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.SummarizeAsync("rec", Models.LlamaModels[0], cancellationToken: new CancellationToken(canceled: true)));

        Assert.False(File.Exists(Recordings.SummaryPath(dir.Path, "rec")));
    }

    [Fact]
    public async Task SummarizeAsync_ApiRejectsABlankTranscriptBeforeSending()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/transcript.txt", "   \n");
        var requests = 0;
        var api = new OpenAiApi((_, _) =>
        {
            requests++;
            throw new InvalidOperationException("must not send");
        });
        var service = CreateService(dir, api, failLocalCalls: true);
        service.LlamaApi = Api();

        var exc = await Assert.ThrowsAsync<ProcessingException>(() =>
            service.SummarizeAsync("rec", Models.LlamaModels[0], cancellationToken: CancellationToken.None));

        Assert.Contains("transcript is empty", exc.Message);
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task CorrectTranscriptAsync_ApiCorrectsWithoutLocalLlama()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/transcript.txt", "helo wrld");
        var api = FakeApi("""{"choices":[{"message":{"content":[{"type":"text","text":"hello world"}]}}]}""");
        var service = CreateService(dir, api, failLocalCalls: true);
        service.LlamaApi = Api();
        var transcript = Recordings.TranscriptPath(dir.Path, "rec");

        Assert.Equal(transcript, await service.CorrectTranscriptAsync("rec", Models.LlamaModels[0], cancellationToken: CancellationToken.None));
        Assert.Equal("hello world\n", File.ReadAllText(transcript));
        Assert.Equal("helo wrld", File.ReadAllText(Recordings.RawTranscriptPath(dir.Path, "rec")));
    }

    [Fact]
    public async Task CorrectTranscriptAsync_ApiCorrectionShowsTheWholeTranscriptFinished()
    {
        using var dir = new TempDir();
        dir.CreateFile("rec/transcript.txt", "helo wrld");
        var api = FakeApi("""{"choices":[{"message":{"content":[{"type":"text","text":"hello world"}]}}]}""");
        var updates = new List<LiveOutputUpdate>();
        var service = CreateService(dir, api, failLocalCalls: true, liveOutput: updates.Add);
        service.LlamaApi = Api();

        await service.CorrectTranscriptAsync("rec", Models.LlamaModels[0], cancellationToken: CancellationToken.None);

        // the API has no stream: the transcript being corrected, then the
        // whole corrected transcript as finished
        Assert.Equal(
            [
                ("helo wrld", null),
                ("hello world\n", 12),
            ],
            updates.Select(u => (u.Text, u.FinishedLength)));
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
}
