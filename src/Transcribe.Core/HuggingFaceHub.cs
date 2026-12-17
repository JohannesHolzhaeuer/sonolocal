using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Transcribe.Core;

/// <summary>
/// A request the Hugging Face Hub did not answer successfully: what happened,
/// and the Hub's own error code when its body carried one (the OAuth
/// endpoints answer <c>authorization_pending</c>, <c>slow_down</c> ...).
/// </summary>
public sealed class HubException(string message, string? error = null) : Exception(message)
{
    /// <summary>The Hub's error code, or <see langword="null"/> when it sent none.</summary>
    public string? Error { get; } = error;
}

/// <summary>
/// Fetches the body of a Hugging Face URL: the URL, the value of the
/// <c>Authorization</c> header (<see langword="null"/> = anonymous: public
/// repositories and a lower rate limit) and the token. Throws a <see
/// cref="HubException"/> for a status other than success.
/// </summary>
public delegate Task<string> HubFetch(Uri url, string? authorization, CancellationToken cancellationToken);

/// <summary>
/// One model repository the Hub search listed: its id (<c>owner/repo</c>), the
/// commit the listing describes (a download from it gets exactly the files the
/// listing describes), its downloads and likes, the architecture and the
/// parameter count the Hub read from one of its GGUF files (<see
/// langword="null"/> = not read), whether it is gated (the user has to accept
/// its terms once they are signed in), and the GGUF files it contains.
/// </summary>
public sealed record HubModel(
    string Repository,
    string Sha,
    long? Downloads,
    long? Likes,
    string? Architecture,
    long? Parameters,
    bool Gated,
    IReadOnlyList<string> GgufFiles);

/// <summary>
/// One GGUF file of a repository: its path inside the repository, its size and
/// the SHA-256 the Hub lists for it (<see langword="null"/> when it does not;
/// the download is then checked against its size only).
/// </summary>
public sealed record HubFile(string Path, long Size, string? Sha256);

/// <summary>
/// One version (quantization) of a repository: the GGUF files it consists of,
/// a split model's shards in order; its name is the file name without a split
/// suffix (<c>Qwen3-8B-Q4_K_M.gguf</c>).
/// </summary>
public sealed record HubVersion(string Name, IReadOnlyList<HubFile> Files)
{
    /// <summary>The bytes of every file of the version.</summary>
    public long Size => Files.Sum(file => file.Size);
}

/// <summary>
/// Searches the Hugging Face Hub for GGUF models the way Magnitude does
/// (<c>magnitude models search</c>): the most downloaded repositories matching
/// a text, each with the commit the listing describes, and the GGUF files of
/// one repository with their sizes and SHA-256. The fetch is injectable, so
/// no test reaches the Hub.
/// </summary>
public sealed class HuggingFaceHub(HubFetch? fetch = null)
{
    public const string Endpoint = "https://huggingface.co";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>How many results one search asks the Hub for (the most downloaded ones).</summary>
    public const int DefaultLimit = 30;

    /// <summary>The largest page the Hub hands out.</summary>
    public const int MaxLimit = 100;

    private static readonly Regex SplitSuffix = new(@"^(.*)-\d{5}-of-\d{5}(\.gguf)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly HubFetch _fetch = fetch ?? DefaultFetch;

    /// <summary>
    /// Lists the repositories matching <paramref name="query"/> (empty = the
    /// trending GGUF repositories), the most downloaded first; at most
    /// <paramref name="limit"/> of them. A signed-in request (<paramref
    /// name="token"/>) also sees private and gated repositories.
    /// </summary>
    public async Task<IReadOnlyList<HubModel>> SearchAsync(
        string query, int limit = DefaultLimit, string? token = null, CancellationToken cancellationToken = default)
    {
        var url = $"{Endpoint}/api/models?filter=gguf&sort={(query.Length == 0 ? "trendingScore" : "downloads")}"
            + $"&direction=-1&limit={Math.Clamp(limit, 1, MaxLimit)}"
            + (query.Length == 0 ? "" : $"&search={Uri.EscapeDataString(query)}")
            + "&expand=sha&expand=downloads&expand=likes&expand=tags&expand=gated&expand=private"
            + "&expand=gguf&expand=siblings&expand=baseModels";
        return ParseModels(await _fetch(new Uri(url), Authorization(token), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Lists the GGUF files of <paramref name="repository"/> at the commit
    /// <paramref name="revision"/> (as its search listing named it), with their
    /// sizes and SHA-256. Projector files (<c>mmproj</c>, the vision part of a
    /// multimodal model) are not models to summarize with and are left out.
    /// </summary>
    public async Task<IReadOnlyList<HubFile>> FilesAsync(
        string repository, string revision, string? token = null, CancellationToken cancellationToken = default)
    {
        var url = $"{Endpoint}/api/models/{repository}/revision/{revision}?blobs=true";
        var body = await _fetch(new Uri(url), Authorization(token), cancellationToken).ConfigureAwait(false);
        var files = new List<HubFile>();
        foreach (var sibling in JsonDocument.Parse(body).RootElement.GetProperty("siblings").EnumerateArray())
        {
            if (sibling.ValueKind == JsonValueKind.Object && Text(sibling, "rfilename") is { } path && IsModelFile(path))
            {
                files.Add(new HubFile(path, Long(sibling, "size") ?? 0, Sha256Of(sibling)));
            }
        }

        return files;
    }

    /// <summary>
    /// Groups the GGUF files of a repository into its versions, the smallest
    /// first: files that only differ in a split suffix belong to one version.
    /// </summary>
    public static IReadOnlyList<HubVersion> Versions(IEnumerable<HubFile> files)
    {
        var groups = new Dictionary<string, List<HubFile>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var name = VersionName(Path.GetFileName(file.Path));
            if (!groups.TryGetValue(name, out var group))
            {
                group = [];
                groups[name] = group;
            }

            group.Add(file);
        }

        return [.. groups
            .Select(group => new HubVersion(group.Key,
                [.. group.Value.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)]))
            .OrderBy(version => version.Size)];
    }

    /// <summary>
    /// The version a GGUF file belongs to: its name without a split suffix
    /// (<c>Model-Q4_K_M-00001-of-00002.gguf</c> is a shard of <c>Model-Q4_K_M.gguf</c>).
    /// </summary>
    public static string VersionName(string fileName)
    {
        var match = SplitSuffix.Match(fileName);
        return match.Success ? match.Groups[1].Value + match.Groups[2].Value : fileName;
    }

    /// <summary>
    /// Whether a repository file is a model to summarize with: a GGUF file
    /// that is not a projector (the vision part of a multimodal model).
    /// </summary>
    public static bool IsModelFile(string path) =>
        path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        && !Path.GetFileName(path).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>The <c>Authorization</c> header value for a token (<see langword="null"/> = anonymous).</summary>
    public static string? Authorization(string? token) =>
        string.IsNullOrWhiteSpace(token) ? null : "Bearer " + token.Trim();

    /// <summary>The RAM (GiB) a model needs beyond its weights: the context and the runtime's buffers.</summary>
    public const double ContextReserveGb = 2;

    /// <summary>The working set of a GGUF model of <paramref name="sizeBytes"/>: its weights plus <see cref="ContextReserveGb"/>.</summary>
    public static double WorkingSetGb(long sizeBytes) => sizeBytes / 1024d / 1024 / 1024 + ContextReserveGb;

    private static readonly (float ParamsB, float Tokens)[] CpuCurve = [(1f, 40f), (3f, 20f), (8f, 8f), (14f, 4.5f), (32f, 1.5f)];
    private static readonly (float ParamsB, float Tokens)[] GpuCurve = [(1f, 120f), (3f, 90f), (8f, 60f), (14f, 40f), (32f, 20f)];

    /// <summary>
    /// The estimated CPU speed (tok/s) of a dense model of <paramref
    /// name="paramsB"/> billion parameters: the catalog's speed curve (1B: 40,
    /// 3B: 20, 8B: 8, 14B: 4.5, 32B: 1.5 tok/s), interpolated between and
    /// extrapolated beyond its points; an unknown size gets the 8B speed.
    /// </summary>
    public static float CpuTokensPerSecond(float paramsB) => SpeedOn(CpuCurve, paramsB);

    /// <summary>The estimated GPU speed (tok/s) on the catalog's curve (1B: 120, 3B: 90, 8B: 60, 14B: 40, 32B: 20).</summary>
    public static float GpuTokensPerSecond(float paramsB) => SpeedOn(GpuCurve, paramsB);

    private static float SpeedOn((float ParamsB, float Tokens)[] curve, float paramsB)
    {
        if (paramsB <= 0)
        {
            return curve[2].Tokens;
        }

        // the segment to interpolate in: the first point at or past the size
        // and the one before it; beyond the last point the last segment's
        // slope continues, before the first point the first segment's
        var next = Array.FindIndex(curve, point => point.ParamsB >= paramsB);
        var upper = next < 0 ? curve.Length - 1 : Math.Max(1, next);
        var (low, high) = (curve[upper - 1], curve[upper]);
        var share = Math.Log(paramsB / low.ParamsB) / Math.Log(high.ParamsB / low.ParamsB);
        return (float)(low.Tokens * Math.Pow(high.Tokens / low.Tokens, share));
    }

    private static readonly Regex SizePattern = new(@"(\d+(?:\.\d+)?)B", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// The parameters (in billions) of one version of a model: read from its
    /// file name (<c>Qwen3-14B-...</c>), else what the Hub read from the
    /// repository's GGUF, else unknown (0).
    /// </summary>
    public static float ParametersOf(HubModel model, HubVersion version)
    {
        var match = SizePattern.Match(version.Name);
        if (match.Success && float.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var named))
        {
            return named;
        }

        return model.Parameters is { } total ? total / 1e9f : 0f;
    }

    /// <summary>
    /// The catalog-like entry of one version of a searched model: its files
    /// are downloaded from the commit the search listed and checked against
    /// the Hub's SHA-256; the estimates follow the files' size and the
    /// parameter count.
    /// </summary>
    public static ModelInfo ModelFor(HubModel model, HubVersion version)
    {
        var parameters = ParametersOf(model, version);
        return new ModelInfo(
            "llama", version.Name, model.Repository, version.Files[0].Path,
            parameters, (float)WorkingSetGb(version.Size), CpuTokensPerSecond(parameters), GpuTokensPerSecond(parameters),
            $"Hugging Face: {model.Repository}")
        {
            Revision = model.Sha,
            AdditionalFiles = version.Files.Skip(1).Select(file => file.Path).ToList(),
            Hashes = version.Files.Where(file => file.Sha256 is not null).ToDictionary(file => file.Path, file => file.Sha256!),
        };
    }

    /// <summary>
    /// Whether a version fits the machine's RAM the way the catalog's
    /// recommendation counts (see <see cref="Models.Recommend"/>): its working
    /// set plus the headroom for the OS, the app and the audio buffers. An
    /// unknown RAM size (<paramref name="ramGb"/> &lt;= 0) fits nothing and
    /// blocks nothing: the verdict names the working set only.
    /// </summary>
    public static string Verdict(HubVersion version, double ramGb)
    {
        var workingSet = WorkingSetGb(version.Size);
        if (ramGb <= 0)
        {
            return $"~{workingSet:0.0} GiB working set";
        }

        return workingSet + Models.HeadroomGb <= ramGb
            ? $"fits: ~{workingSet:0.0} GiB working set of {ramGb:0} GiB RAM"
            : $"too large for {ramGb:0} GiB RAM: ~{workingSet:0.0} GiB working set";
    }

    /// <summary>Parses a search listing (the Hub's <c>GET /api/models</c> body).</summary>
    public static IReadOnlyList<HubModel> ParseModels(string body)
    {
        var models = new List<HubModel>();
        foreach (var element in JsonDocument.Parse(body).RootElement.EnumerateArray())
        {
            if (ParseModel(element) is { } model)
            {
                models.Add(model);
            }
        }

        return models;
    }

    private static HubModel? ParseModel(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || Text(element, "id") is not { Length: > 0 } repository)
        {
            return null;
        }

        var listed = element.TryGetProperty("siblings", out var siblings) && siblings.ValueKind == JsonValueKind.Array;
        var files = new List<string>();
        if (listed)
        {
            foreach (var sibling in siblings.EnumerateArray())
            {
                if (sibling.ValueKind == JsonValueKind.Object && Text(sibling, "rfilename") is { } path && IsModelFile(path))
                {
                    files.Add(path);
                }
            }
        }

        // The listing names the repository's files but no GGUF among them:
        // nothing in it can be downloaded (the Hub's gguf filter also matches a
        // tag). No file list at all = the files are still unknown.
        if (listed && files.Count == 0)
        {
            return null;
        }

        string? architecture = null;
        long? parameters = null;
        if (element.TryGetProperty("gguf", out var gguf) && gguf.ValueKind == JsonValueKind.Object)
        {
            // the Hub describes a repository by one GGUF it picks: a
            // projector's architecture is never the model's
            if (Text(gguf, "architecture") is { } named && !named.Equals("clip", StringComparison.OrdinalIgnoreCase))
            {
                architecture = named;
            }

            parameters = Long(gguf, "total");
        }

        return new HubModel(
            repository,
            Text(element, "sha") ?? "",
            Long(element, "downloads"),
            Long(element, "likes"),
            architecture,
            parameters,
            // gated is false for an open repository and "auto" or "manual" otherwise
            element.TryGetProperty("gated", out var gated) && gated.ValueKind == JsonValueKind.String,
            files);
    }

    /// <summary>A string property, or <see langword="null"/> when it is missing or not a string.</summary>
    internal static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>An integer property, or <see langword="null"/> when it is missing or not a whole number.</summary>
    private static long? Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;

    /// <summary>The LFS SHA-256 the Hub lists for a file (<see langword="null"/> = not listed).</summary>
    private static string? Sha256Of(JsonElement sibling) =>
        sibling.TryGetProperty("lfs", out var lfs) && lfs.ValueKind == JsonValueKind.Object
        && Text(lfs, "sha256") is { } sha256
            ? sha256
            : null;

    private static readonly HttpClient Client = CreateClient();

    [ExcludeFromCodeCoverage]
    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("transcribe");
        return client;
    }

    /// <summary>The Hub fetch over HTTP: a GET with the app's user agent and the optional Authorization header.</summary>
    [ExcludeFromCodeCoverage] // network seam
    internal static async Task<string> DefaultFetch(Uri url, string? authorization, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (authorization is not null)
        {
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
        }

        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HubException(
                $"Hugging Face answered {(int)response.StatusCode} for {url}: {MessageOf(body)}", ErrorCodeOf(body));
        }

        return body;
    }

    /// <summary>
    /// The Hub's error code from a body (<c>{"error": "..."}</c>), or <see
    /// langword="null"/> when the body is not such an object.
    /// </summary>
    public static string? ErrorCodeOf(string body)
    {
        try
        {
            var root = JsonDocument.Parse(body).RootElement;
            return root.ValueKind == JsonValueKind.Object && Text(root, "error") is { Length: > 0 } code
                ? code
                : null;
        }
        catch (JsonException)
        {
            return null; // not JSON: no code
        }
    }

    /// <summary>The Hub's own error message from a body, or the start of a body that carries none.</summary>
    public static string MessageOf(string body) =>
        ErrorCodeOf(body) ?? (body.Length > 200 ? body[..200] + " ..." : body);
}
