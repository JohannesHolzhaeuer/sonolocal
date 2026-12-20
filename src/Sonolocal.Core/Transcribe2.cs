using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sonolocal.Core;

/// <summary>One speech segment of the recording: the time range (seconds) of the audio sent in one request.</summary>
public sealed record TranscribeChunk(double Start, double End);

/// <summary>A selectable speech recognition engine: its profile value and its display name.</summary>
public sealed record TranscribeEngine(string Value, string Name);

/// <summary>
/// The injectable seams of a Transcribe 2 run (<see cref="Transcribe2.Transcribe"/>):
/// the defaults are the real process and HTTP I/O, the tests inject fakes.
/// </summary>
public sealed record Transcribe2Seams
{
    /// <summary>
    /// Starts the server process and reports its lines while it loads; its
    /// exit is reported through the same callback as a line starting with
    /// <see cref="Transcribe2.ServerExit"/>. Returns the running server
    /// (disposed = stopped), or <see langword="null"/> when it could not start.
    /// </summary>
    public Transcribe2.ServerStarter? Start { get; init; }

    /// <summary>Sends one HTTP request (a GET without a body) and returns the status code and the body.</summary>
    public Transcribe2.HttpSender? Http { get; init; }

    /// <summary>The wait between two server health checks.</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    /// <summary>How long the server may take to load the model (the default: <see cref="Transcribe2.ServerReadyTimeoutMs"/>).</summary>
    public int? ServerReadyTimeoutMs { get; init; }
}

/// <summary>
/// Transcribes one audio file with Cohere Transcribe 2 through llama.cpp's
/// server (<c>llama-server</c>, its OpenAI-compatible
/// <c>/v1/audio/transcriptions</c> endpoint) - the optional speech recognition
/// engine a profile selects instead of whisper (<see cref="Profile.Transcriber"/>).
/// The model takes about 35 s of audio per request, so the recording is cut
/// at pauses into chunks of at most <see cref="MaxChunkSeconds"/> (an energy
/// VAD, see <see cref="Chunks"/>); every chunk is one request and its answer
/// one line of the transcript. The per-line timing TSV the speaker attribution
/// needs is written from the chunk times. The decoder is greedy and can loop
/// on a loud non-speech burst, so an answer's length is capped per chunk (<see
/// cref="MaxTokensFor"/>) and a repetitive answer (<see cref="IsLoop"/>) is
/// discarded like an empty one. The server listens on the loopback interface
/// only and is stopped when the transcription ends.
/// </summary>
public static class Transcribe2
{
    /// <summary>The model family of the Transcribe 2 models (<see cref="Models.TranscribeModels"/>).</summary>
    public const string Family = "transcribe";

    /// <summary>The engine's value in the profile settings (<see cref="Profile.Transcriber"/>).</summary>
    public const string Engine = "transcribe2";

    /// <summary>The whisper engine's value in the profile settings.</summary>
    public const string WhisperEngine = "whisper";

    /// <summary>The sample rate the model takes (the audio is decoded to it).</summary>
    public const int SampleRate = 16000;

    /// <summary>The analysis frame: 30 ms of audio (480 samples).</summary>
    public const int FrameSamples = 480;

    /// <summary>The frame length in seconds.</summary>
    public const double FrameSeconds = 0.03;

    /// <summary>The longest chunk sent to the server (the model handles ~35 s).</summary>
    public const double MaxChunkSeconds = 28.0;

    /// <summary>Context added on both sides of a chunk (the answer's text is still timed by the chunk).</summary>
    public const double PadSeconds = 0.15;

    /// <summary>The answer cap: <see cref="TokensPerSecond"/> tokens per second of audio plus <see cref="TokenCapBase"/>.</summary>
    public const int TokensPerSecond = 25;

    /// <summary>The fixed part of the answer cap.</summary>
    public const int TokenCapBase = 60;

    /// <summary>How long the ffmpeg decode of the audio may take.</summary>
    public const int DecodeTimeoutMs = 30 * 60 * 1000;

    /// <summary>How long the server may take to load the model.</summary>
    public const int ServerReadyTimeoutMs = 5 * 60 * 1000;

    /// <summary>The wait between two server health checks.</summary>
    public const int PollIntervalMs = 500;

    /// <summary>The marker the server's exit is reported with (see <see cref="ServerStarter"/>).</summary>
    public const string ServerExit = "llama-server exited";

    /// <summary>
    /// The languages the model speaks (ISO 639-1 codes); <c>auto</c> lets it
    /// detect the language. Whisper handles every other language.
    /// </summary>
    public static readonly IReadOnlyList<string> Languages =
        ["ar", "de", "el", "en", "es", "fr", "it", "ja", "ko", "nl", "pl", "pt", "vi", "zh"];

    /// <summary>The selectable engines of a profile (<see cref="Profile.Transcriber"/>), whisper first (the default).</summary>
    public static readonly IReadOnlyList<TranscribeEngine> Engines =
        [new(WhisperEngine, "Whisper"), new(Engine, "Cohere Transcribe 2")];

    /// <summary>The engine value of a profile setting (<see cref="Engines"/>); an unknown value is whisper.</summary>
    public static string EngineOf(string? value) => value == Engine ? Engine : WhisperEngine;

    /// <summary>Starts the server (<paramref name="command"/>) and reports its lines; returns the running server or <see langword="null"/>.</summary>
    public delegate IDisposable? ServerStarter(string[] command, Action<string> onLogLine);

    /// <summary>Sends one HTTP request and returns the status code (0 when the connection failed) and the body.</summary>
    public delegate Task<(int Status, string Body)> HttpSender(Uri url, byte[]? body, string? contentType, CancellationToken cancellationToken);

    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled);

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>
    /// The language code a request names (<see cref="Languages"/>), or <see
    /// langword="null"/> when the model detects the language (<c>auto</c>). A
    /// language the model does not speak fails with a hint: whisper handles it.
    /// </summary>
    public static string? RequestLanguage(string language)
    {
        if (string.IsNullOrWhiteSpace(language) || language == "auto")
        {
            return null;
        }

        return Languages.Contains(language)
            ? language
            : throw new ProcessingException(
                $"Transcribe 2 does not speak {language}",
                "select the whisper transcriber for this profile (it handles every language)");
    }

    /// <summary>The llama-server command line for one transcription: the decoder as the model, the encoder as its projector, the loopback interface and the port.</summary>
    public static string[] BuildServerCommand(string llamaServer, string decoder, string encoder, int port, int threads) =>
    [
        llamaServer,
        "-m", decoder,
        "--mmproj", encoder,
        "--host", "127.0.0.1",
        "--port", port.ToString(CultureInfo.InvariantCulture),
        "-t", threads.ToString(CultureInfo.InvariantCulture),
    ];

    /// <summary>The ffmpeg command line that decodes <paramref name="audio"/> to 16 kHz mono 16-bit PCM at <paramref name="rawPath"/>.</summary>
    public static string[] BuildDecodeCommand(string ffmpeg, string audio, string rawPath) =>
    [
        ffmpeg,
        "-v", "error",
        "-i", audio,
        "-f", "s16le",
        "-acodec", "pcm_s16le",
        "-ac", "1",
        "-ar", SampleRate.ToString(CultureInfo.InvariantCulture),
        "-y", rawPath,
    ];

    /// <summary>A free TCP port on the loopback interface (the server's).</summary>
    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// The installed llama.cpp's server (<c>llama-server</c>, beside
    /// <c>llama-cli</c>) under <paramref name="toolDir"/>, or <see
    /// langword="null"/> when the installed build does not ship it.
    /// </summary>
    public static string? LlamaServerPath(string toolDir) =>
        Provisioner.FindBinary(toolDir, ["llama-server"]);

    /// <summary>The answer cap of a chunk (<see cref="TokensPerSecond"/> per second of audio, padded, plus <see cref="TokenCapBase"/>).</summary>
    public static int MaxTokensFor(TranscribeChunk chunk) =>
        (int)(TokensPerSecond * (chunk.End - chunk.Start + 2 * PadSeconds)) + TokenCapBase;

    /// <summary>
    /// Whether an answer is a decoder loop (a greedy decoder stuck on a loud
    /// non-speech burst repeats a few words hundreds of times): more than 30
    /// words of which fewer than 35 % are distinct.
    /// </summary>
    public static bool IsLoop(string text)
    {
        var words = text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 30 && words.Distinct().Count() / (double)words.Length < 0.35;
    }

    /// <summary>
    /// The RMS level in dBFS of every <see cref="FrameSeconds"/> frame of
    /// 16-bit PCM (<see cref="SampleRate"/>, mono); a silent frame is -120 dB.
    /// </summary>
    public static float[] FrameLevels(ReadOnlySpan<byte> pcm)
    {
        var frames = pcm.Length / 2 / FrameSamples;
        var levels = new float[frames];
        for (var frame = 0; frame < frames; frame++)
        {
            double sum = 0;
            for (var i = 0; i < FrameSamples; i++)
            {
                var offset = (frame * FrameSamples + i) * 2;
                var sample = (short)(pcm[offset] | (pcm[offset + 1] << 8));
                sum += sample * (double)sample;
            }

            var rms = Math.Sqrt(sum / FrameSamples) / 32768.0;
            levels[frame] = rms > 0 ? (float)(20 * Math.Log10(rms)) : -120f;
        }

        return levels;
    }

    /// <summary>
    /// The speech chunks of a recording from its frame levels (<see
    /// cref="FrameLevels"/>): frames above a threshold (8 dB over the noise
    /// floor - the quietest 5 % of the frames - and at most 45 dB under the
    /// peak) form speech runs; runs separated by less than 0.4 s are merged,
    /// runs shorter than 0.3 s are dropped, and runs longer than <paramref
    /// name="maxSeconds"/> are split at their quietest frame near the middle
    /// until every chunk is short enough. The times are in seconds.
    /// </summary>
    public static IReadOnlyList<TranscribeChunk> Chunks(IReadOnlyList<float> levels, double maxSeconds = MaxChunkSeconds)
    {
        if (levels.Count == 0)
        {
            return [];
        }

        var ordered = levels.OrderBy(level => level).ToList();
        var floor = ordered[ordered.Count / 20];
        var threshold = Math.Max(floor + 8.0, ordered[^1] - 45.0);
        var speech = levels.Select(level => level > threshold).ToList();

        // the speech runs, with the short silences bridged
        var minSilence = (int)(0.4 / FrameSeconds);
        var minSpeech = (int)(0.3 / FrameSeconds);
        var runs = new List<(int Start, int End)>();
        var start = -1;
        for (var i = 0; i < speech.Count; i++)
        {
            if (speech[i])
            {
                if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                runs.Add((start, i));
                start = -1;
            }
        }

        if (start >= 0)
        {
            runs.Add((start, speech.Count));
        }

        var merged = new List<(int Start, int End)>();
        foreach (var run in runs)
        {
            if (merged.Count > 0 && run.Start - merged[^1].End < minSilence)
            {
                merged[^1] = (merged[^1].Start, run.End);
            }
            else
            {
                merged.Add(run);
            }
        }

        // the overlong runs are split at their quietest frame near the middle
        var limit = (int)(maxSeconds / FrameSeconds);
        var chunks = new List<TranscribeChunk>();
        void Add(int from, int to)
        {
            if (to - from < minSpeech)
            {
                return; // a pause, or a split that leaves nothing
            }

            if (to - from <= limit)
            {
                chunks.Add(new TranscribeChunk(from * FrameSeconds, to * FrameSeconds));
                return;
            }

            var middle = (from + to) / 2;
            var quietest = middle;
            for (var i = Math.Max(from, middle - limit / 4); i < Math.Min(to, middle + limit / 4); i++)
            {
                if (levels[i] < levels[quietest])
                {
                    quietest = i;
                }
            }

            // never split at the very edges: the halves would not shrink
            quietest = Math.Clamp(quietest, from + 1, to - 1);
            Add(from, quietest);
            Add(quietest, to);
        }

        foreach (var run in merged)
        {
            Add(run.Start, run.End);
        }

        return chunks;
    }

    /// <summary>
    /// The WAV file (16 kHz mono 16-bit PCM) of one chunk: the chunk's audio
    /// plus <see cref="PadSeconds"/> of context on both sides.
    /// </summary>
    public static byte[] WavOf(ReadOnlySpan<byte> pcm, TranscribeChunk chunk)
    {
        var pad = (int)Math.Round(PadSeconds / FrameSeconds) * FrameSamples;
        var totalSamples = pcm.Length / 2;
        var start = Math.Clamp((int)Math.Round(chunk.Start / FrameSeconds) * FrameSamples - pad, 0, totalSamples);
        var end = Math.Clamp((int)Math.Round(chunk.End / FrameSeconds) * FrameSamples + pad, start, totalSamples);
        var data = pcm.Slice(start * 2, (end - start) * 2).ToArray();

        var header = new byte[44];
        "RIFF"u8.CopyTo(header.AsSpan(0, 4));
        "WAVE"u8.CopyTo(header.AsSpan(8, 4));
        "fmt "u8.CopyTo(header.AsSpan(12, 4));
        "data"u8.CopyTo(header.AsSpan(36, 4));
        Number(header, 4, 36 + data.Length);
        Number(header, 16, 16); // the fmt chunk's size
        Short(header, 20, 1); // PCM
        Short(header, 22, 1); // mono
        Number(header, 24, SampleRate);
        Number(header, 28, SampleRate * 2); // byte rate
        Short(header, 32, 2); // block align
        Short(header, 34, 16); // bits per sample
        Number(header, 40, data.Length);
        return [.. header, .. data];

        static void Number(byte[] target, int offset, int value) =>
            BitConverter.GetBytes(value).CopyTo(target, offset);

        static void Short(byte[] target, int offset, short value) =>
            BitConverter.GetBytes(value).CopyTo(target, offset);
    }

    /// <summary>
    /// The multipart request body of one transcription (<c>file</c>, the
    /// optional <c>language</c>, the JSON answer format, greedy decoding and
    /// the answer cap) with its content type.
    /// </summary>
    public static (byte[] Body, string ContentType) Multipart(byte[] wav, string? language, int maxTokens, string boundary)
    {
        var builder = new StringBuilder();
        void Field(string name, string value)
        {
            builder.Append("--").Append(boundary).Append("\r\n");
            builder.Append("Content-Disposition: form-data; name=\"").Append(name).Append("\"\r\n\r\n");
            builder.Append(value).Append("\r\n");
        }

        Field("response_format", "json");
        Field("temperature", "0.0");
        Field("max_tokens", maxTokens.ToString(CultureInfo.InvariantCulture));
        if (language is not null)
        {
            Field("language", language);
        }

        builder.Append("--").Append(boundary).Append("\r\n");
        builder.Append("Content-Disposition: form-data; name=\"file\"; filename=\"chunk.wav\"\r\n");
        builder.Append("Content-Type: audio/wav\r\n\r\n");
        var text = Encoding.UTF8.GetBytes(builder.ToString());
        var end = Encoding.UTF8.GetBytes("\r\n--" + boundary + "--\r\n");
        return ([.. text, .. wav, .. end], "multipart/form-data; boundary=" + boundary);
    }

    /// <summary>
    /// The text and the output token count of one transcription answer
    /// (<c>{"text": "...", "usage": {"output_tokens": N}}</c>): whitespace is
    /// collapsed (one line per chunk), an answer without a text is empty,
    /// without a usage block (or with a token count that is not a whole
    /// number) it has no token count.
    /// </summary>
    public static (string Text, int? OutputTokens) ParseResponse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var text = Property(root, "text") is { ValueKind: JsonValueKind.String } textElement
            ? textElement.GetString()!
            : "";
        int? tokens = Property(Property(root, "usage"), "output_tokens") is { ValueKind: JsonValueKind.Number } count
            && count.TryGetInt32(out var number)
                ? number
                : null;
        return (WhitespacePattern.Replace(text, " ").Trim(), tokens);
    }

    /// <summary>The value of the property <paramref name="name"/> of <paramref name="element"/>; <see langword="null"/> when it has no such property.</summary>
    private static JsonElement? Property(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } owner && owner.TryGetProperty(name, out var value) ? value : null;

    /// <summary>The transcript text (<paramref name="lines"/> in order, one per line) and the per-line timing TSV the speaker attribution merges.</summary>
    public static (string Transcript, string Tsv) Outputs(IReadOnlyList<(TranscribeChunk Chunk, string Text)> lines)
    {
        var transcript = new StringBuilder();
        var tsv = new StringBuilder("start\tend\tspeaker\ttext\n");
        foreach (var (chunk, text) in lines)
        {
            transcript.Append(text).Append('\n');
            tsv.Append(chunk.Start.ToString("0.000", CultureInfo.InvariantCulture))
                .Append('\t')
                .Append(chunk.End.ToString("0.000", CultureInfo.InvariantCulture))
                .Append("\t\t")
                .Append(text)
                .Append('\n');
        }

        return (transcript.ToString(), tsv.ToString());
    }

    /// <summary>
    /// Transcribes <paramref name="audio"/> with Transcribe 2 (<paramref
    /// name="model"/> names the model: its decoder <paramref name="decoder"/>
    /// and encoder <paramref name="encoder"/>) through <paramref
    /// name="llamaServer"/>, writing <c>&lt;transcriptBase&gt;.txt</c> and
    /// <c>.tsv</c>; returns the transcript path. The audio is decoded by
    /// <paramref name="ffmpeg"/> through <paramref name="runner"/>. The
    /// server, the HTTP requests and the waits are the seams of <paramref
    /// name="seams"/> (the defaults are the real ones). <paramref
    /// name="language"/> is the recording's language (<c>auto</c> = the model
    /// detects it). With <paramref name="onProgress"/>, the percentage of
    /// finished chunks is reported; with <paramref name="onOutput"/>, the
    /// transcript so far after every chunk; with <paramref name="onLogLine"/>,
    /// the server's lines while it loads. A failure or cancellation removes a
    /// new partial transcript, or restores the previous non-empty transcript
    /// when this was a re-transcription.
    /// </summary>
    public static async Task<string> Transcribe(
        string ffmpeg,
        string llamaServer,
        string model,
        string decoder,
        string encoder,
        string audio,
        string transcriptBase,
        string scratchDir,
        SystemDetector.Runner runner,
        Action<string> milestone,
        int threads,
        Transcribe2Seams? seams = null,
        string language = "auto",
        Action<int>? onProgress = null,
        Action<string>? onLogLine = null,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default)
    {
        milestone($"transcribing {Path.GetFileName(audio)} with {model} (Transcribe 2) ...");
        var transcript = transcriptBase + ".txt";
        var previousTranscript = File.Exists(transcript) && new FileInfo(transcript).Length > 0
            ? File.ReadAllText(transcript)
            : null;
        // a fresh transcription must not leave an older timing file behind
        // (the attribution would relabel the new transcript with old times)
        if (previousTranscript is null)
        {
            Provisioner.TryDelete(transcriptBase + ".tsv");
        }

        try
        {
            // the seams, resolved once: the injected ones or the real process/HTTP I/O
            var starter = seams?.Start ?? DefaultStarter;
            var http = seams?.Http ?? DefaultHttp;
            var delay = seams?.Delay ?? Task.Delay;
            var readyTimeoutMs = seams?.ServerReadyTimeoutMs ?? ServerReadyTimeoutMs;
            var requestLanguage = RequestLanguage(language);
            var pcm = await Task.Run(() => Decode(ffmpeg, audio, scratchDir, runner), cancellationToken).ConfigureAwait(false);
            var chunks = Chunks(FrameLevels(pcm));
            milestone($"{Path.GetFileName(audio)}: {chunks.Count} chunk(s) to transcribe");
            if (chunks.Count == 0)
            {
                throw new ProcessingException("Transcribe 2 found no speech in the audio");
            }

            var port = FreePort();
            var origin = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}";
            var milestoneText = Path.GetFileName(audio);
            using var server = await StartServerAsync(
                llamaServer, decoder, encoder, port, threads, starter, http, delay, readyTimeoutMs,
                line => milestone($"{milestoneText}: {line}"), onLogLine, cancellationToken).ConfigureAwait(false);

            var lines = new List<(TranscribeChunk Chunk, string Text)>();
            var preview = new StringBuilder();
            var discarded = 0;
            for (var i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];
                var cap = MaxTokensFor(chunk);
                var (body, contentType) = Multipart(WavOf(pcm, chunk), requestLanguage, cap, Guid.NewGuid().ToString("N"));
                var (status, response) = await http(new Uri(origin + "/v1/audio/transcriptions"), body, contentType, cancellationToken).ConfigureAwait(false);
                if (status != 200)
                {
                    throw new ProcessingException($"Transcribe 2 failed on a chunk ({status}): {Transcriber.Tail(response)}");
                }

                string text;
                int? tokens;
                try
                {
                    (text, tokens) = ParseResponse(response);
                }
                catch (JsonException)
                {
                    throw new ProcessingException($"Transcribe 2 returned an unexpected answer: {Transcriber.Tail(response)}");
                }

                // a looping decoder (a non-speech burst): discard the answer like an empty one
                if (IsLoop(text) || tokens >= cap)
                {
                    discarded++;
                    text = "";
                }

                if (text.Length > 0)
                {
                    lines.Add((chunk, text));
                    preview.Append(text).Append('\n');
                    onOutput?.Invoke(preview.ToString());
                }

                onProgress?.Invoke((int)Math.Round(100.0 * (i + 1) / chunks.Count));
            }

            if (discarded > 0)
            {
                milestone($"{milestoneText}: {discarded} looping answer(s) discarded");
            }

            if (lines.Count == 0)
            {
                throw new ProcessingException("Transcribe 2 finished, but produced no transcript");
            }

            var (fullText, tsv) = Outputs(lines);
            File.WriteAllText(transcript, fullText);
            File.WriteAllText(transcriptBase + ".tsv", tsv);
            return transcript;
        }
        catch
        {
            // Retranscribing an older transcript must not destroy the last good
            // version; a newly started run must not leave an idempotent partial.
            if (previousTranscript is null)
            {
                Provisioner.TryDelete(transcript);
                onOutput?.Invoke("");
            }
            else
            {
                File.WriteAllText(transcript, previousTranscript);
                onOutput?.Invoke(previousTranscript);
            }

            throw;
        }
    }

    /// <summary>
    /// Starts the Transcribe 2 server (<paramref name="llamaServer"/> with
    /// the decoder and the encoder on <paramref name="port"/>) through
    /// <paramref name="starter"/> and waits until it has loaded the model
    /// (its health check, sent through <paramref name="http"/>, answers 200;
    /// the probes wait <paramref name="delay"/> between them and give up
    /// after <paramref name="readyTimeoutMs"/>); the returned handle stops
    /// it. A server that cannot start, exits while loading or is not ready
    /// in time fails with a <see cref="ProcessingException"/>. The server's
    /// lines while it loads go to <paramref name="onLogLine"/>;
    /// <paramref name="onMilestone"/> receives the transcription's log
    /// lines ("ready after N s").
    /// </summary>
    public static async Task<IDisposable> StartServerAsync(
        string llamaServer,
        string decoder,
        string encoder,
        int port,
        int threads,
        ServerStarter starter,
        HttpSender http,
        Func<TimeSpan, CancellationToken, Task> delay,
        int readyTimeoutMs,
        Action<string> onMilestone,
        Action<string>? onLogLine,
        CancellationToken cancellationToken)
    {
        var log = new ServerLog(onLogLine);
        var server = starter(BuildServerCommand(llamaServer, decoder, encoder, port, threads), log.Line);
        if (server is null)
        {
            throw new ProcessingException("the Transcribe 2 server (llama-server) could not be started");
        }

        try
        {
            await WaitForServerAsync(
                http, new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/health"),
                log, delay, readyTimeoutMs, onMilestone, cancellationToken).ConfigureAwait(false);
            log.Ready();
            onMilestone("Transcribe 2 is ready");
            return server;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    /// <summary>Decodes the audio to 16 kHz mono PCM through ffmpeg; the raw file is deleted again.</summary>
    private static byte[] Decode(string ffmpeg, string audio, string scratchDir, SystemDetector.Runner runner)
    {
        Directory.CreateDirectory(scratchDir);
        var raw = Path.Combine(scratchDir, $"transcribe-{Guid.NewGuid():N}.pcm");
        try
        {
            var (rc, output) = runner(BuildDecodeCommand(ffmpeg, audio, raw), null, DecodeTimeoutMs);
            if (rc != 0 || !File.Exists(raw))
            {
                throw new ProcessingException($"could not decode the audio for Transcribe 2 (exit code {rc}): {Transcriber.Tail(output)}");
            }

            return File.ReadAllBytes(raw);
        }
        finally
        {
            Provisioner.TryDelete(raw);
        }
    }

    /// <summary>
    /// Waits until the server answers its health check with 200 (the model is
    /// loaded). A server that exits while loading fails right away; so does
    /// one that is not ready within <paramref name="timeoutMs"/>.
    /// </summary>
    private static async Task WaitForServerAsync(
        HttpSender http, Uri health, ServerLog log, Func<TimeSpan, CancellationToken, Task> delay, int timeoutMs,
        Action<string> milestone, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var (status, _) = await http(health, null, null, cancellationToken).ConfigureAwait(false);
            if (status == 200)
            {
                milestone($"Transcribe 2 server ready after {watch.Elapsed.TotalSeconds:0} s");
                return;
            }

            if (log.Exit is { } exit)
            {
                throw new ProcessingException($"the Transcribe 2 server stopped while loading: {exit}");
            }

            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                throw new ProcessingException($"the Transcribe 2 server did not become ready within {timeoutMs / 1000} s");
            }

            await delay(TimeSpan.FromMilliseconds(PollIntervalMs), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The server's lines while it loads (forwarded to the log) and its exit
    /// line; once it is ready, its per-request lines are not forwarded (they
    /// would flood the log).
    /// </summary>
    private sealed class ServerLog(Action<string>? forward)
    {
        public volatile string? Exit;

        private volatile bool _ready;

        public void Line(string line)
        {
            if (line.StartsWith(ServerExit, StringComparison.Ordinal))
            {
                Exit = line;
                return;
            }

            if (!_ready)
            {
                forward?.Invoke(line);
            }
        }

        public void Ready() => _ready = true;
    }

    /// <summary>The real server: the process, its lines on a reader thread, and its exit line.</summary>
    [ExcludeFromCodeCoverage] // process I/O seam; the orchestration is tested with an injected starter
    public static IDisposable? DefaultStarter(string[] command, Action<string> onLogLine)
    {
        try
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = command[0],
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                },
            };
            foreach (var argument in command[1..])
            {
                process.StartInfo.ArgumentList.Add(argument);
            }

            process.Start();
            ProcessControl.Started?.Invoke(process);
            var reader = new Thread(() =>
            {
                string? line;
                while ((line = process.StandardError.ReadLine()) is not null)
                {
                    onLogLine(line);
                }

                process.WaitForExit();
                ProcessControl.Exited?.Invoke();
                onLogLine($"{ServerExit} with code {process.ExitCode}");
            })
            {
                IsBackground = true,
            };
            reader.Start();

            // the stdout is drained too (a full pipe would block the server)
            var drain = new Thread(() => process.StandardOutput.ReadToEnd()) { IsBackground = true };
            drain.Start();
            return new ProcessHandle(process);
        }
        catch (Exception exc) when (exc is not OperationCanceledException)
        {
            return null;
        }
    }

    [ExcludeFromCodeCoverage] // process I/O seam (the handle only stops the process)
    private sealed class ProcessHandle(Process process) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // the process already exited
            }

            process.Dispose();
        }
    }

    /// <summary>The real HTTP: one request with a 10-minute timeout; a failed connection is status 0.</summary>
    [ExcludeFromCodeCoverage] // network seam; the request building and answer parsing are tested directly
    public static async Task<(int Status, string Body)> DefaultHttp(Uri url, byte[]? body, string? contentType, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }

            using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (HttpRequestException exc)
        {
            return (0, exc.Message);
        }
    }
}
