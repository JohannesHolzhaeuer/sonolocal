using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Transcribe.Core;

/// <summary>
/// Settings of one optional OpenAI-compatible API endpoint: the local
/// whisper server (transcription) or an OpenAI-compatible chat server
/// (summarization). Both are disabled by default - transcription and
/// summarization stay local unless the user enables the API explicitly. When
/// enabled, the audio (whisper API) or the transcript and prompts (LLM API)
/// leave the machine; the API key is stored in <c>transcribe.json</c>.
/// </summary>
/// <param name="Enabled">Whether the provider is used instead of the local tool.</param>
/// <param name="BaseUrl">Absolute http(s) base URL, including the <c>/v1</c> suffix.</param>
/// <param name="Model">The model name sent to the API (required when enabled).</param>
/// <param name="ApiKey">Optional bearer token; never logged or embedded in errors.</param>
public sealed record ApiEndpointSettings(
    bool Enabled = false,
    string BaseUrl = ApiEndpointSettings.DefaultBaseUrl,
    string Model = "",
    string? ApiKey = null)
{
    /// <summary>The base URL of a local OpenAI-compatible server (llama.cpp / faster-whisper).</summary>
    public const string DefaultBaseUrl = "http://127.0.0.1:8080/v1";

    /// <summary>The default settings of the whisper (transcription) API.</summary>
    public static ApiEndpointSettings WhisperDefault { get; } = new(false, DefaultBaseUrl, "whisper-1");

    /// <summary>The default settings of the chat (summarization) API.</summary>
    public static ApiEndpointSettings LlamaDefault { get; } = new(false, DefaultBaseUrl, "qwen4-35b-a3b");

    /// <summary>
    /// What is wrong with these settings, or <see langword="null"/> when they
    /// are usable: disabled settings are always fine (the local tool runs
    /// instead); enabled settings need a model and an absolute http(s) base URL.
    /// </summary>
    public string? ConfigurationError
    {
        get
        {
            if (Enabled is false)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(Model))
            {
                return "the OpenAI-compatible API is enabled, but no model is configured";
            }

            return IsHttpUrl(BaseUrl)
                ? null
                : $"the OpenAI-compatible API base URL '{BaseUrl}' is not an absolute http(s) URL";
        }
    }

    /// <summary>
    /// The full endpoint URL for <paramref name="route"/> (such as
    /// <c>audio/transcriptions</c>). The base URL already carries the
    /// <c>/v1</c> suffix, so it is never appended here.
    /// </summary>
    public string UriEndpoint(string route) => BaseUrl.TrimEnd('/') + "/" + route;

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}

/// <summary>One transcription of the whisper API, with the per-segment times (seconds).</summary>
/// <param name="Text">The full transcript text.</param>
/// <param name="Segments">The segments with their times; malformed entries are skipped.</param>
public sealed record ApiTranscription(string Text, IReadOnlyList<TranscriptLine> Segments);

/// <summary>
/// The optional OpenAI-compatible API client: transcription through
/// <c>POST /audio/transcriptions</c> (whisper) and completions through
/// <c>POST /chat/completions</c>. The HTTP round trip goes through the
/// injectable <see cref="SendAsync"/> seam, so the request/response handling
/// is fully unit-testable and no test touches the network. Every failure
/// becomes a <see cref="ProcessingException"/> with an actionable hint; a
/// cancelled <see cref="CancellationToken"/> is passed through untouched.
/// </summary>
public sealed class OpenAiApi
{
    /// <summary>The route (relative to the <c>/v1</c> base URL) of the whisper API.</summary>
    public const string TranscriptionRoute = "audio/transcriptions";

    /// <summary>The route (relative to the <c>/v1</c> base URL) of the chat API.</summary>
    public const string ChatRoute = "chat/completions";

    /// <summary>The route (relative to the <c>/v1</c> base URL) of the model listing.</summary>
    public const string ModelsRoute = "models";

    /// <summary>The hint shown under every API failure.</summary>
    public const string FailureHint =
        "check the API settings (base URL, model, key) and that the server is running";

    /// <summary>How long one API round trip may take (a long whisper job can need minutes).</summary>
    [ExcludeFromCodeCoverage]
    private static TimeSpan RequestTimeout => TimeSpan.FromMinutes(30);

    [ExcludeFromCodeCoverage] // allocated only for the real network seam, never by injected tests
    private static HttpClient NetworkClient { get; } = CreateNetworkClient();

    /// <summary>The HTTP round trip seam: sends one request and returns the response.</summary>
    public delegate Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken);

    private readonly SendAsync _send;

    /// <summary>Creates a client; <paramref name="sender"/> defaults to the real network client.</summary>
    public OpenAiApi(SendAsync? sender = null) => _send = sender ?? DefaultSendAsync;

    /// <summary>
    /// Transcribes <paramref name="audioPath"/> with the whisper API and
    /// returns the text plus the segment times. The file is sent as a
    /// multipart form with <c>verbose_json</c> segment granularity;
    /// <paramref name="language"/> is omitted for <c>auto</c>/empty (whisper
    /// then detects it) and <paramref name="initialPrompt"/> only when set.
    /// </summary>
    public async Task<ApiTranscription> TranscribeAsync(
        ApiEndpointSettings settings,
        string audioPath,
        string? initialPrompt,
        string language,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured(settings);
        using var request = CreateTranscriptionRequest(settings, audioPath, initialPrompt, language);
        var body = await SendForBodyAsync(request, "transcription", cancellationToken).ConfigureAwait(false);
        return ParseTranscription(body);
    }

    /// <summary>
    /// Sends one chat completion for <paramref name="prompt"/> and returns the
    /// trimmed answer text. For the Qwen4 models the reasoning mode is turned
    /// off (<c>chat_template_kwargs.reasoning_effort = "off"</c>), so the whole
    /// output budget goes to the answer.
    /// </summary>
    public async Task<string> CompleteAsync(
        ApiEndpointSettings settings,
        string prompt,
        int maxTokens,
        double temperature,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured(settings);
        using var request = CreateChatRequest(settings, prompt, maxTokens, temperature);
        var body = await SendForBodyAsync(request, "chat", cancellationToken).ConfigureAwait(false);
        return ParseCompletion(body);
    }

    /// <summary>
    /// Lists the model ids the API offers (<c>GET {base}/models</c>). The ids
    /// are trimmed, de-duplicated case-insensitively and sorted
    /// case-insensitively; malformed entries are skipped.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListModelsAsync(
        ApiEndpointSettings settings, CancellationToken cancellationToken = default)
    {
        EnsureConfigured(settings);
        using var request = new HttpRequestMessage(HttpMethod.Get, settings.UriEndpoint(ModelsRoute));
        AddAuthorization(request, settings);
        var body = await SendForBodyAsync(request, "models", cancellationToken).ConfigureAwait(false);
        return ParseModels(body);
    }

    /// <summary>
    /// The per-line timing file (<c>start end speaker text</c>) for the given
    /// transcript lines, in the format of <see cref="Diarization.ParseTsv"/>.
    /// Times are invariant seconds with three decimals; the speaker column is
    /// empty (the API assigns none) and line breaks in the text are replaced by
    /// spaces so every row stays on one line.
    /// </summary>
    public static string Tsv(IEnumerable<TranscriptLine> lines)
    {
        var builder = new StringBuilder("start\tend\tspeaker\ttext\n");
        foreach (var line in lines)
        {
            builder
                .Append(line.Start.ToString("0.000", CultureInfo.InvariantCulture)).Append('\t')
                .Append(line.End.ToString("0.000", CultureInfo.InvariantCulture)).Append('\t')
                .Append('\t')
                .Append(SingleLine(line.Text)).Append('\n');
        }

        return builder.ToString();
    }

    private static string SingleLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ');

    private static void EnsureConfigured(ApiEndpointSettings settings)
    {
        var error = settings.ConfigurationError;
        if (error is not null)
        {
            throw new ProcessingException(error, FailureHint);
        }
    }

    private static bool WantsLanguage(string language) =>
        string.IsNullOrWhiteSpace(language) is false
        && string.Equals(language.Trim(), "auto", StringComparison.OrdinalIgnoreCase) is false;

    private static HttpRequestMessage CreateTranscriptionRequest(
        ApiEndpointSettings settings, string audioPath, string? initialPrompt, string language)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, settings.UriEndpoint(TranscriptionRoute));
        try
        {
            var content = new MultipartFormDataContent();
            request.Content = content;
            content.Add(new StreamContent(OpenAudio(audioPath)), "file", Path.GetFileName(audioPath));
            content.Add(new StringContent(settings.Model), "model");
            content.Add(new StringContent("verbose_json"), "response_format");
            content.Add(new StringContent("segment"), "timestamp_granularities[]");
            if (WantsLanguage(language))
            {
                content.Add(new StringContent(language.Trim()), "language");
            }

            if (string.IsNullOrWhiteSpace(initialPrompt) is false)
            {
                content.Add(new StringContent(initialPrompt.Trim()), "prompt");
            }

            AddAuthorization(request, settings);
            return request;
        }
        catch (Exception)
        {
            // never leak the file handle when the request cannot be built
            request.Dispose();
            throw;
        }
    }

    private static FileStream OpenAudio(string audioPath)
    {
        try
        {
            return File.OpenRead(audioPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ProcessingException(
                $"could not read the audio file '{Path.GetFileName(audioPath)}': {ex.Message}", FailureHint);
        }
    }

    private static HttpRequestMessage CreateChatRequest(
        ApiEndpointSettings settings, string prompt, int maxTokens, double temperature)
    {
        var payload = new JsonObject
        {
            ["model"] = settings.Model,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
            ["max_tokens"] = maxTokens,
            ["temperature"] = temperature,
            ["stream"] = false,
        };
        if (settings.Model.Contains("qwen4", StringComparison.OrdinalIgnoreCase))
        {
            payload["chat_template_kwargs"] = new JsonObject { ["reasoning_effort"] = "off" };
        }

        var request = new HttpRequestMessage(HttpMethod.Post, settings.UriEndpoint(ChatRoute))
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        AddAuthorization(request, settings);
        return request;
    }

    private static void AddAuthorization(HttpRequestMessage request, ApiEndpointSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey) is false)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
        }
    }

    /// <summary>Sends the request and returns the body; non-success responses and transport failures become errors.</summary>
    private async Task<string> SendForBodyAsync(
        HttpRequestMessage request, string operation, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _send(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is false)
        {
            throw new ProcessingException($"the {operation} request timed out", FailureHint);
        }
        catch (HttpRequestException ex)
        {
            throw new ProcessingException($"could not reach the {operation} API: {ex.Message}", FailureHint);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode is false)
            {
                throw new ProcessingException(
                    $"the {operation} API returned {(int)response.StatusCode} ({response.ReasonPhrase}): " +
                    Transcriber.Tail(body),
                    FailureHint);
            }

            return body;
        }
    }

    private static ApiTranscription ParseTranscription(string body)
    {
        using var doc = ParseJson(body, "transcription");
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ProcessingException(
                $"the transcription API returned an unexpected JSON payload: {Transcriber.Tail(body)}", FailureHint);
        }

        var text = root.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String
            ? textElement.GetString()!
            : "";
        var segments = new List<TranscriptLine>();
        if (root.TryGetProperty("segments", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in array.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || entry.TryGetProperty("start", out var start) is false
                    || start.ValueKind != JsonValueKind.Number
                    || entry.TryGetProperty("end", out var end) is false
                    || end.ValueKind != JsonValueKind.Number
                    || entry.TryGetProperty("text", out var segmentText) is false
                    || segmentText.ValueKind != JsonValueKind.String)
                {
                    continue; // a malformed segment must not fail the whole transcription
                }

                segments.Add(new TranscriptLine(start.GetDouble(), end.GetDouble(), segmentText.GetString()!));
            }
        }

        return new ApiTranscription(text, segments);
    }

    private static string ParseCompletion(string body)
    {
        using var doc = ParseJson(body, "chat");
        var content = CompletionContent(doc.RootElement, body);
        var text = Flatten(content).Trim();
        if (text.Length == 0)
        {
            throw new ProcessingException($"the chat API returned no text: {Transcriber.Tail(body)}", FailureHint);
        }

        return text;
    }

    private static List<string> ParseModels(string body)
    {
        using var doc = ParseJson(body, "models");
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || root.TryGetProperty("data", out var data) is false
            || data.ValueKind != JsonValueKind.Array)
        {
            throw new ProcessingException(
                $"the models API returned an unexpected JSON payload: {Transcriber.Tail(body)}", FailureHint);
        }

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in data.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || entry.TryGetProperty("id", out var id) is false
                || id.ValueKind != JsonValueKind.String)
            {
                continue; // a malformed entry must not fail the listing
            }

            var value = id.GetString()!.Trim();
            if (value.Length != 0 && seen.Add(value))
            {
                ids.Add(value);
            }
        }

        ids.Sort(StringComparer.OrdinalIgnoreCase);
        return ids;
    }

    private static JsonDocument ParseJson(string body, string operation)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new ProcessingException($"the {operation} API returned invalid JSON: {ex.Message}", FailureHint);
        }
    }

    private static JsonElement CompletionContent(JsonElement root, string body)
    {
        if (root.ValueKind != JsonValueKind.Object
            || root.TryGetProperty("choices", out var choices) is false
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            throw new ProcessingException(
                $"the chat API returned no choices: {Transcriber.Tail(body)}", FailureHint);
        }

        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object
            || choice.TryGetProperty("message", out var message) is false
            || message.ValueKind != JsonValueKind.Object
            || message.TryGetProperty("content", out var content) is false)
        {
            throw new ProcessingException(
                $"the chat API returned an unexpected response: {Transcriber.Tail(body)}", FailureHint);
        }

        return content;
    }

    /// <summary>The answer text of a <c>content</c> value: a plain string or an array of <c>text</c> parts.</summary>
    private static string Flatten(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString()!;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        var builder = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object
                && part.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && string.Equals(type.GetString(), "text", StringComparison.Ordinal)
                && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                builder.Append(text.GetString());
            }
        }

        return builder.ToString();
    }

    [ExcludeFromCodeCoverage] // network seam; tests inject a fake sender
    private static Task<HttpResponseMessage> DefaultSendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken) =>
        NetworkClient.SendAsync(request, cancellationToken);

    [ExcludeFromCodeCoverage] // only used by the excluded network seam
    private static HttpClient CreateNetworkClient() => new() { Timeout = RequestTimeout };
}
