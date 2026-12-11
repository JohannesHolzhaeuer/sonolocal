using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class OpenAiApiTests
{
    private const string BaseUrl = "http://127.0.0.1:8080/v1";

    private static ApiEndpointSettings Enabled(string model = "whisper-1", string? apiKey = null) =>
        new(true, BaseUrl, model, apiKey);

    /// <summary>Records the request (including the body) and replays a canned response.</summary>
    private sealed class FakeSender
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Json { get; set; } = "{}";
        public Exception? Error { get; set; }

        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Authorization { get; private set; }
        public string? Body { get; private set; }
        public string? MediaType { get; private set; }

        public async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            MediaType = request.Content?.Headers.ContentType?.MediaType;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            if (Error is not null)
            {
                throw Error;
            }

            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(Json, Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>Runs a test body with a comma-decimal culture to prove the invariant formatting.</summary>
    private sealed class GermanCulture : IDisposable
    {
        private readonly CultureInfo _saved = CultureInfo.CurrentCulture;

        public GermanCulture() => CultureInfo.CurrentCulture = new CultureInfo("de-DE");

        public void Dispose() => CultureInfo.CurrentCulture = _saved;
    }

    // -- settings ---------------------------------------------------------------

    [Fact]
    public void ApiEndpointSettings_DefaultsAreDisabledAndUseTheLocalServer()
    {
        var defaults = new ApiEndpointSettings();

        Assert.False(defaults.Enabled);
        Assert.Equal(BaseUrl, defaults.BaseUrl);
        Assert.Equal("", defaults.Model);
        Assert.Null(defaults.ApiKey);
        Assert.Equal(ApiEndpointSettings.DefaultBaseUrl, defaults.BaseUrl);
    }

    [Fact]
    public void ApiEndpointSettings_ProviderDefaultsCarryTheirModelsAndStayDisabled()
    {
        Assert.False(ApiEndpointSettings.WhisperDefault.Enabled);
        Assert.Equal("whisper-1", ApiEndpointSettings.WhisperDefault.Model);
        Assert.Equal(BaseUrl, ApiEndpointSettings.WhisperDefault.BaseUrl);

        Assert.False(ApiEndpointSettings.LlamaDefault.Enabled);
        Assert.Equal("qwen4-35b-a3b", ApiEndpointSettings.LlamaDefault.Model);
        Assert.Equal(BaseUrl, ApiEndpointSettings.LlamaDefault.BaseUrl);
    }

    [Fact]
    public void ConfigurationError_DisabledSettingsAreAlwaysUsable()
    {
        Assert.Null(new ApiEndpointSettings(false, "not a url", "", "key").ConfigurationError);
        Assert.Null(new ApiEndpointSettings(false, "ftp://host/v1", " ").ConfigurationError);
    }

    [Fact]
    public void ConfigurationError_EnabledSettingsRequireAModel()
    {
        Assert.NotNull(new ApiEndpointSettings(true, BaseUrl, "").ConfigurationError);
        Assert.NotNull(new ApiEndpointSettings(true, BaseUrl, "   ").ConfigurationError);
        Assert.Null(new ApiEndpointSettings(true, BaseUrl, "whisper-1").ConfigurationError);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("/relative/v1")]
    [InlineData("ftp://host/v1")]
    public void ConfigurationError_EnabledSettingsRequireAnAbsoluteHttpUrl(string baseUrl)
    {
        Assert.NotNull(new ApiEndpointSettings(true, baseUrl, "model").ConfigurationError);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/v1")]
    [InlineData("https://api.example.com/v1/")]
    public void ConfigurationError_AcceptsAbsoluteHttpAndHttpsUrls(string baseUrl)
    {
        Assert.Null(new ApiEndpointSettings(true, baseUrl, "model").ConfigurationError);
    }

    [Fact]
    public void UriEndpoint_AppendsTheRouteWithoutDuplicatingV1()
    {
        var settings = new ApiEndpointSettings(true, BaseUrl + "/", "model");

        var uri = settings.UriEndpoint(OpenAiApi.ModelsRoute);

        Assert.Equal("http://127.0.0.1:8080/v1/models", uri);
        Assert.Equal(1, uri.Split("/v1/").Length - 1);
    }

    // -- TSV --------------------------------------------------------------------

    [Fact]
    public void Tsv_WritesTheHeaderAndInvariantSeconds()
    {
        using var culture = new GermanCulture();

        var tsv = OpenAiApi.Tsv([new TranscriptLine(1.5, 2.25, "Hello")]);

        Assert.Equal("start\tend\tspeaker\ttext\n1.500\t2.250\t\tHello\n", tsv);
    }

    [Fact]
    public void Tsv_EmptyInputIsHeaderOnly()
    {
        Assert.Equal("start\tend\tspeaker\ttext\n", OpenAiApi.Tsv([]));
    }

    [Fact]
    public void Tsv_ReplacesLineBreaksSoEveryRowStaysOnOneLine()
    {
        var tsv = OpenAiApi.Tsv([new TranscriptLine(0, 1, "a\r\nb\rc\nd")]);

        Assert.Equal("start\tend\tspeaker\ttext\n0.000\t1.000\t\ta  b c d\n", tsv);
    }

    // -- transcription ----------------------------------------------------------

    private const string TranscriptionJson = """
        {"text":"hello world","segments":[
          {"start":0.0,"end":1.5,"text":"hello"},
          {"start":1.5,"end":3.25,"text":"world"}]}
        """;

    [Fact]
    public async Task TranscribeAsync_SendsVerboseJsonMultipartAndParsesTheSegments()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var sender = new FakeSender { Json = TranscriptionJson };
        var api = new OpenAiApi(sender.Send);

        var result = await api.TranscribeAsync(Enabled(apiKey: "secret"), audio, "earlier words", " de ", TestContext.Current.CancellationToken);

        Assert.Equal(HttpMethod.Post, sender.Method);
        Assert.Equal(BaseUrl + "/audio/transcriptions", sender.Uri!.ToString());
        Assert.StartsWith("multipart/form-data", sender.MediaType);
        Assert.Contains("sample.wav", sender.Body!);
        Assert.Contains("AUDIO-DATA", sender.Body!);
        Assert.Contains("name=model", sender.Body!);
        Assert.Contains("whisper-1", sender.Body!);
        Assert.Contains("verbose_json", sender.Body!);
        Assert.Contains("timestamp_granularities[]", sender.Body!);
        Assert.Contains("name=language", sender.Body!);
        Assert.Contains("\nde", sender.Body!.Replace("\r", ""));
        Assert.Contains("earlier words", sender.Body!);
        Assert.Equal("Bearer secret", sender.Authorization);

        Assert.Equal("hello world", result.Text);
        Assert.Equal(
            [new TranscriptLine(0.0, 1.5, "hello"), new TranscriptLine(1.5, 3.25, "world")],
            result.Segments);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TranscribeAsync_AutoOrBlankLanguageAndBlankPromptAreOmitted(string language)
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var sender = new FakeSender { Json = "{}" };
        var api = new OpenAiApi(sender.Send);

        await api.TranscribeAsync(Enabled(apiKey: "   "), audio, "  ", language, TestContext.Current.CancellationToken);

        Assert.DoesNotContain("name=language", sender.Body!);
        Assert.DoesNotContain("name=prompt", sender.Body!);
        Assert.Null(sender.Authorization);
    }

    [Fact]
    public async Task TranscribeAsync_SkipsMalformedSegments()
    {
        const string json = """
            {"text":"text","segments":[
              {"start":0,"end":1,"text":"kept"},
              1,
              {},
              {"start":"0","end":1,"text":"bad start"},
              {"start":0},
              {"start":0,"end":"1","text":"bad end"},
              {"start":0,"end":1},
              {"start":0,"end":1,"text":5}]}
            """;
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var api = new OpenAiApi(new FakeSender { Json = json }.Send);

        var result = await api.TranscribeAsync(Enabled(), audio, null, "auto", TestContext.Current.CancellationToken);

        Assert.Equal("text", result.Text);
        Assert.Equal([new TranscriptLine(0, 1, "kept")], result.Segments);
    }

    [Fact]
    public async Task TranscribeAsync_MissingTextAndSegmentsYieldEmptyResults()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var api = new OpenAiApi(new FakeSender { Json = "{}" }.Send);

        var result = await api.TranscribeAsync(Enabled(), audio, null, "auto", TestContext.Current.CancellationToken);

        Assert.Equal("", result.Text);
        Assert.Empty(result.Segments);
    }

    [Fact]
    public async Task TranscribeAsync_NonStringTextAndNonArraySegmentsAreIgnored()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var api = new OpenAiApi(new FakeSender { Json = """{"text":5,"segments":{}}""" }.Send);

        var result = await api.TranscribeAsync(Enabled(), audio, null, "auto", TestContext.Current.CancellationToken);

        Assert.Equal("", result.Text);
        Assert.Empty(result.Segments);
    }

    [Fact]
    public async Task TranscribeAsync_NonObjectRootFails()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var api = new OpenAiApi(new FakeSender { Json = "[]" }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.TranscribeAsync(Enabled(), audio, null, "auto", TestContext.Current.CancellationToken));

        Assert.Contains("unexpected JSON payload", ex.Message);
        Assert.Equal(OpenAiApi.FailureHint, ex.Hint);
    }

    [Fact]
    public async Task TranscribeAsync_InvalidJsonFails()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var api = new OpenAiApi(new FakeSender { Json = "not json" }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.TranscribeAsync(Enabled(), audio, null, "auto", TestContext.Current.CancellationToken));

        Assert.Contains("invalid JSON", ex.Message);
    }

    [Fact]
    public async Task TranscribeAsync_MissingAudioFileFails()
    {
        using var dir = new TempDir();
        var missing = Path.Combine(dir.Path, "missing.wav");
        var api = new OpenAiApi(new FakeSender { Json = "{}" }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.TranscribeAsync(Enabled(), missing, null, "auto", TestContext.Current.CancellationToken));

        Assert.Contains("could not read the audio file", ex.Message);
        Assert.Contains("missing.wav", ex.Message);
        Assert.Equal(OpenAiApi.FailureHint, ex.Hint);
    }

    [Fact]
    public async Task TranscribeAsync_NonSuccessStatusFailsWithTheBodyAndNeverLeaksTheKey()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var sender = new FakeSender
        {
            Status = HttpStatusCode.Unauthorized,
            Json = """{"error":"invalid api key"}""",
        };
        var api = new OpenAiApi(sender.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.TranscribeAsync(Enabled(apiKey: "super-secret-key"), audio, null, "auto", TestContext.Current.CancellationToken));

        Assert.Contains("401", ex.Message);
        Assert.Contains("invalid api key", ex.Message);
        Assert.DoesNotContain("super-secret-key", ex.Message);
        Assert.Equal(OpenAiApi.FailureHint, ex.Hint);
    }

    [Fact]
    public async Task TranscribeAsync_NetworkFailureFails()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var api = new OpenAiApi(new FakeSender { Error = new HttpRequestException("connection refused") }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.TranscribeAsync(Enabled(), audio, null, "auto", TestContext.Current.CancellationToken));

        Assert.Contains("could not reach the transcription API", ex.Message);
        Assert.Contains("connection refused", ex.Message);
    }

    [Fact]
    public async Task TranscribeAsync_TimeoutBecomesAProcessingFailure()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var api = new OpenAiApi(new FakeSender { Error = new OperationCanceledException() }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.TranscribeAsync(Enabled(), audio, null, "auto", TestContext.Current.CancellationToken));

        Assert.Contains("timed out", ex.Message);
    }

    [Fact]
    public async Task TranscribeAsync_CancellationIsPassedThroughUntouched()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var api = new OpenAiApi(new FakeSender { Error = new OperationCanceledException(cts.Token) }.Send);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => api.TranscribeAsync(Enabled(), audio, null, "auto", cts.Token));
    }

    [Fact]
    public async Task TranscribeAsync_InvalidSettingsFailBeforeAnyRequest()
    {
        using var dir = new TempDir();
        var audio = dir.CreateFile("sample.wav", "AUDIO-DATA");
        var sender = new FakeSender();
        var api = new OpenAiApi(sender.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.TranscribeAsync(new ApiEndpointSettings(true, BaseUrl, ""), audio, null, "auto", TestContext.Current.CancellationToken));

        Assert.Contains("no model is configured", ex.Message);
        Assert.Null(sender.Method);
    }

    // -- chat -------------------------------------------------------------------

    private static string AnswerJson(string content) =>
        "{\"choices\":[{\"message\":{\"content\":" + content + "}}]}";

    [Fact]
    public async Task CompleteAsync_SendsAUserMessageAndReturnsTheTrimmedText()
    {
        var sender = new FakeSender { Json = AnswerJson("\"  the answer  \"") };
        var api = new OpenAiApi(sender.Send);

        var answer = await api.CompleteAsync(Enabled("qwen3-8b"), "summarize this", 256, 0.25, TestContext.Current.CancellationToken);

        Assert.Equal("the answer", answer);
        Assert.Equal(HttpMethod.Post, sender.Method);
        Assert.Equal(BaseUrl + "/chat/completions", sender.Uri!.ToString());
        Assert.Equal("application/json", sender.MediaType);
        Assert.Null(sender.Authorization);

        using var body = JsonDocument.Parse(sender.Body!);
        var root = body.RootElement;
        Assert.Equal("qwen3-8b", root.GetProperty("model").GetString());
        Assert.Equal("summarize this", root.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("user", root.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal(256, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0.25, root.GetProperty("temperature").GetDouble());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.False(root.TryGetProperty("chat_template_kwargs", out _));
    }

    [Fact]
    public async Task CompleteAsync_Qwen4ModelsTurnTheReasoningModeOff()
    {
        var sender = new FakeSender { Json = AnswerJson("\"answer\"") };
        var api = new OpenAiApi(sender.Send);

        await api.CompleteAsync(Enabled("Qwen4-35B-A3B", apiKey: "secret"), "prompt", 512, 0.3, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(sender.Body!);
        var kwargs = body.RootElement.GetProperty("chat_template_kwargs");
        Assert.Equal("off", kwargs.GetProperty("reasoning_effort").GetString());
        Assert.Equal("Bearer secret", sender.Authorization);
    }

    [Fact]
    public async Task CompleteAsync_ConcatenatesTheTextOfContentParts()
    {
        const string content = """
            [{"type":"text","text":"first "},
             {"type":"image_url"},
             {"type":5},
             {"type":"text"},
             {"type":"text","text":5},
             {"type":"text","text":"second"},
             1]
            """;
        var sender = new FakeSender { Json = AnswerJson(content) };
        var api = new OpenAiApi(sender.Send);

        var answer = await api.CompleteAsync(Enabled(), "prompt", 16, 0.0, TestContext.Current.CancellationToken);

        Assert.Equal("first second", answer);
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""{}""")]
    [InlineData("""{"choices":{}}""")]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[1]}""")]
    [InlineData("""{"choices":[{}]}""")]
    [InlineData("""{"choices":[{"message":"x"}]}""")]
    [InlineData("""{"choices":[{"message":{}}]}""")]
    public async Task CompleteAsync_MalformedResponsesFail(string json)
    {
        var api = new OpenAiApi(new FakeSender { Json = json }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.CompleteAsync(Enabled(), "prompt", 16, 0.0, TestContext.Current.CancellationToken));

        Assert.Equal(OpenAiApi.FailureHint, ex.Hint);
    }

    [Theory]
    [InlineData("\"   \"")]
    [InlineData("[]")]
    [InlineData("""[{"type":"image_url"}]""")]
    [InlineData("42")]
    public async Task CompleteAsync_ResponsesWithoutTextFail(string content)
    {
        var api = new OpenAiApi(new FakeSender { Json = AnswerJson(content) }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.CompleteAsync(Enabled(), "prompt", 16, 0.0, TestContext.Current.CancellationToken));

        Assert.Contains("no text", ex.Message);
    }

    [Fact]
    public async Task CompleteAsync_InvalidJsonFails()
    {
        var api = new OpenAiApi(new FakeSender { Json = "{broken" }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.CompleteAsync(Enabled(), "prompt", 16, 0.0, TestContext.Current.CancellationToken));

        Assert.Contains("invalid JSON", ex.Message);
    }

    [Fact]
    public async Task CompleteAsync_NonSuccessStatusFails()
    {
        var sender = new FakeSender { Status = HttpStatusCode.InternalServerError, Json = "boom" };
        var api = new OpenAiApi(sender.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.CompleteAsync(Enabled(), "prompt", 16, 0.0, TestContext.Current.CancellationToken));

        Assert.Contains("500", ex.Message);
        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public async Task CompleteAsync_NetworkFailureFails()
    {
        var api = new OpenAiApi(new FakeSender { Error = new HttpRequestException("no route") }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.CompleteAsync(Enabled(), "prompt", 16, 0.0, TestContext.Current.CancellationToken));

        Assert.Contains("could not reach the chat API", ex.Message);
    }

    // -- models -----------------------------------------------------------------

    [Fact]
    public async Task ListModelsAsync_ReturnsTrimmedSortedUniqueIds()
    {
        const string json = """
            {"data":[
              {"id":" b "},
              {"id":"a"},
              {"id":"B"},
              {"id":""},
              {"id":"   "},
              {},
              {"id":5},
              7,
              {"id":"C"}]}
            """;
        var sender = new FakeSender { Json = json };
        var api = new OpenAiApi(sender.Send);

        var models = await api.ListModelsAsync(Enabled(apiKey: "secret"), TestContext.Current.CancellationToken);

        Assert.Equal(["a", "b", "C"], models);
        Assert.Equal(HttpMethod.Get, sender.Method);
        Assert.Equal(BaseUrl + "/models", sender.Uri!.ToString());
        Assert.Equal("Bearer secret", sender.Authorization);
        Assert.Null(sender.Body);
    }

    [Fact]
    public async Task ListModelsAsync_EmptyDataIsAnEmptyList()
    {
        var api = new OpenAiApi(new FakeSender { Json = """{"data":[]}""" }.Send);

        Assert.Empty(await api.ListModelsAsync(Enabled(), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"data":{}}""")]
    public async Task ListModelsAsync_MalformedResponsesFail(string json)
    {
        var api = new OpenAiApi(new FakeSender { Json = json }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(() => api.ListModelsAsync(Enabled(), TestContext.Current.CancellationToken));

        Assert.Contains("unexpected JSON payload", ex.Message);
    }

    [Fact]
    public async Task ListModelsAsync_InvalidJsonFails()
    {
        var api = new OpenAiApi(new FakeSender { Json = "nope" }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(() => api.ListModelsAsync(Enabled(), TestContext.Current.CancellationToken));

        Assert.Contains("invalid JSON", ex.Message);
    }

    [Fact]
    public async Task ListModelsAsync_NonSuccessStatusFails()
    {
        var api = new OpenAiApi(new FakeSender { Status = HttpStatusCode.NotFound, Json = "no such route" }.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(() => api.ListModelsAsync(Enabled(), TestContext.Current.CancellationToken));

        Assert.Contains("404", ex.Message);
        Assert.Contains("no such route", ex.Message);
    }

    [Fact]
    public async Task ListModelsAsync_CancellationIsPassedThroughUntouched()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var api = new OpenAiApi(new FakeSender { Error = new OperationCanceledException(cts.Token) }.Send);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.ListModelsAsync(Enabled(), cts.Token));
    }

    [Fact]
    public async Task ListModelsAsync_InvalidSettingsFailBeforeAnyRequest()
    {
        var sender = new FakeSender();
        var api = new OpenAiApi(sender.Send);

        var ex = await Assert.ThrowsAsync<ProcessingException>(
            () => api.ListModelsAsync(new ApiEndpointSettings(true, "nope", "model"), TestContext.Current.CancellationToken));

        Assert.Contains("not an absolute http(s) URL", ex.Message);
        Assert.Null(sender.Method);
    }
}
