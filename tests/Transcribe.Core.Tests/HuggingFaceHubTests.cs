using System.Globalization;
using System.Text.Json;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class HuggingFaceHubTests
{
    private const string Listing = """
        [
          {"id":"Qwen/Qwen3-8B-GGUF","sha":"abc123","downloads":1200,"likes":7,"gated":false,
           "siblings":[{"rfilename":"Qwen3-8B-Q4_K_M.gguf"},{"rfilename":"README.md"},{"rfilename":"mmproj-F16.gguf"}],
           "gguf":{"architecture":"qwen3","total":8190000000,"context_length":40960}},
          {"id":"gated/Model","sha":"def","gated":"auto","likes":null,"downloads":"many",
           "siblings":[{"rfilename":"Model-Q8_0.gguf"}],"gguf":{"architecture":"clip","total":"x"}},
          {"id":"unsloth/Qwen3-GGUF","sha":"ghi","gguf":{"architecture":"qwen3","total":8000000000}},
          {"id":"no/gguf","sha":"jkl","siblings":[{"rfilename":"README.md"},{"rfilename":"not-model.bin"}]},
          {"id":"","siblings":[]},
          {"sha":" mno "},
          "just a string",
          {"id":"z/z","sha":null,"gated":"manual"},
          {"id":"arch/number","siblings":[{"rfilename":"m.gguf"}],"gguf":{"architecture":7}}
        ]
        """;

    /// <summary>A fetch that answers every request with one body and remembers the last request.</summary>
    private sealed class Answer(string body)
    {
        public Uri? Url { get; private set; }
        public string? Authorization { get; private set; }

        public Task<string> Fetch(Uri url, string? authorization, CancellationToken cancellationToken)
        {
            Url = url;
            Authorization = authorization;
            return Task.FromResult(body);
        }
    }

    [Fact]
    public async Task SearchAsync_AsksTheHubForTheMostDownloadedMatches()
    {
        var answer = new Answer(Listing);
        var hub = new HuggingFaceHub(answer.Fetch);

        var models = await hub.SearchAsync("qwen 3", token: " hf_x ", cancellationToken: TestContext.Current.CancellationToken);

        var url = answer.Url!;
        Assert.Equal("https://huggingface.co", url.GetLeftPart(UriPartial.Authority));
        Assert.Equal("/api/models", url.AbsolutePath);
        Assert.Contains("filter=gguf", url.Query);
        Assert.Contains("sort=downloads", url.Query);
        Assert.Contains("direction=-1", url.Query);
        Assert.Contains("limit=30", url.Query);
        Assert.Contains("search=qwen%203", url.Query);
        Assert.Contains("expand=sha", url.Query);
        Assert.Contains("expand=gguf", url.Query);
        Assert.Contains("expand=siblings", url.Query);
        Assert.Equal("Bearer hf_x", answer.Authorization);

        Assert.Equal(5, models.Count);
        AssertModel(new HubModel(
            "Qwen/Qwen3-8B-GGUF", "abc123", 1200, 7, "qwen3", 8190000000, false,
            ["Qwen3-8B-Q4_K_M.gguf"]), models[0]);

        // gated: a string, false; a non-number is unknown; the clip
        // architecture belongs to a projector and is not the model's
        AssertModel(new HubModel("gated/Model", "def", null, null, null, null, true, ["Model-Q8_0.gguf"]), models[1]);

        // no siblings at all: the files are still unknown, the model is listed
        AssertModel(new HubModel("unsloth/Qwen3-GGUF", "ghi", null, null, "qwen3", 8000000000, false, []), models[2]);

        // a missing sha is empty, a manual gate is gated too
        AssertModel(new HubModel("z/z", "", null, null, null, null, true, []), models[3]);
        // an architecture that is not a string is not one
        AssertModel(new HubModel("arch/number", "", null, null, null, null, false, ["m.gguf"]), models[4]);
    }

    /// <summary>Compares a listing entry field by field (its file list is a list, which records compare by reference).</summary>
    private static void AssertModel(HubModel expected, HubModel actual)
    {
        Assert.Equal(expected with { GgufFiles = [] }, actual with { GgufFiles = [] });
        Assert.Equal(expected.GgufFiles, actual.GgufFiles);
    }

    [Fact]
    public async Task SearchAsync_AnEmptyQueryListsTheTrendingModelsAnonymously()
    {
        var answer = new Answer("[]");
        var hub = new HuggingFaceHub(answer.Fetch);

        var models = await hub.SearchAsync("", limit: 500, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("sort=trendingScore", answer.Url!.Query);
        Assert.DoesNotContain("search=", answer.Url.Query);
        Assert.Contains("limit=100", answer.Url.Query);
        Assert.Null(answer.Authorization);
        Assert.Empty(models);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task SearchAsync_LimitsAreClamped(int limit)
    {
        var answer = new Answer("[]");
        var hub = new HuggingFaceHub(answer.Fetch);

        await hub.SearchAsync("x", limit, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("limit=1", answer.Url!.Query);
    }

    [Fact]
    public void ParseModels_SkipsEntriesWithoutAUsableId()
    {
        var models = HuggingFaceHub.ParseModels("""[1, {"id": 5}, {"id": ""}, {"id": "ok"}]""");

        Assert.Single(models);
        Assert.Equal("ok", models[0].Repository);
    }

    [Fact]
    public void ParseModels_ToleratesAStrangeSiblingsList()
    {
        var models = HuggingFaceHub.ParseModels("""
            [{"id":"a/b","siblings":[{}, {"rfilename": null}, {"rfilename": "x.gguf"}]},
             {"id":"c/d","siblings":"nope"}]
            """);

        Assert.Equal(2, models.Count);
        Assert.Equal(["x.gguf"], models[0].GgufFiles);
        Assert.Empty(models[1].GgufFiles);
    }

    private const string Files = """
        {
          "siblings": [
            {"rfilename": "Model-Q4_K_M.gguf", "size": 1000, "lfs": {"sha256": "aa", "size": 1000}},
            {"rfilename": "Model-Q8_0.gguf", "size": 2000, "lfs": null},
            {"rfilename": "Model-UD-IQ4_XS-00001-of-00002.gguf", "size": 3000},
            {"rfilename": "Model-UD-IQ4_XS-00002-of-00002.gguf", "size": 3100, "lfs": {"sha256": null}},
            {"rfilename": "mmproj-F16.gguf", "size": 50},
            {"rfilename": "README.md", "size": 10},
            {"rfilename": null, "size": 1},
            {"size": 1}
          ]
        }
        """;

    [Fact]
    public async Task FilesAsync_ListsTheModelFilesWithSizeAndHash()
    {
        var answer = new Answer(Files);
        var hub = new HuggingFaceHub(answer.Fetch);

        var files = await hub.FilesAsync("owner/repo", "abc", "tok", TestContext.Current.CancellationToken);

        Assert.Equal("https://huggingface.co/api/models/owner/repo/revision/abc?blobs=true", answer.Url!.ToString());
        Assert.Equal("Bearer tok", answer.Authorization);
        Assert.Equal(
        [
            new HubFile("Model-Q4_K_M.gguf", 1000, "aa"),
            new HubFile("Model-Q8_0.gguf", 2000, null),
            new HubFile("Model-UD-IQ4_XS-00001-of-00002.gguf", 3000, null),
            new HubFile("Model-UD-IQ4_XS-00002-of-00002.gguf", 3100, null),
        ], files);
    }

    [Fact]
    public void Versions_GroupsSplitShardsAndOrdersBySize()
    {
        var versions = HuggingFaceHub.Versions(
        [
            new HubFile("big/Model-Q8_0.gguf", 2000, null),
            new HubFile("big/Model-UD-IQ4_XS-00002-of-00002.gguf", 3100, null),
            new HubFile("big/Model-UD-IQ4_XS-00001-of-00002.gguf", 3000, null),
            new HubFile("big/model-q4_k_m.GGUF", 1000, null),
        ]);

        Assert.Equal(["model-q4_k_m.GGUF", "Model-Q8_0.gguf", "Model-UD-IQ4_XS.gguf"], versions.Select(v => v.Name));
        Assert.Equal(1000, versions[0].Size);
        Assert.Equal(6100, versions[2].Size);
        Assert.Equal(
            ["big/Model-UD-IQ4_XS-00001-of-00002.gguf", "big/Model-UD-IQ4_XS-00002-of-00002.gguf"],
            versions[2].Files.Select(f => f.Path));
    }

    [Theory]
    [InlineData("Model-Q4_K_M.gguf", "Model-Q4_K_M.gguf")]
    [InlineData("Model-Q4_K_M-00001-of-00003.gguf", "Model-Q4_K_M.gguf")]
    [InlineData("model-q4_k_m-00002-of-00002.GGUF", "model-q4_k_m.GGUF")]
    [InlineData("model.gguf", "model.gguf")]
    public void VersionName_StripsTheSplitSuffix(string file, string expected) =>
        Assert.Equal(expected, HuggingFaceHub.VersionName(file));

    [Theory]
    [InlineData("Model-Q4_K_M.gguf", true)]
    [InlineData("folder/MODEL.GGUF", true)]
    [InlineData("mmproj-F16.gguf", false)]
    [InlineData("folder/mmproj-model-F16.gguf", false)]
    [InlineData("README.md", false)]
    [InlineData("ggml-large-v3.bin", false)]
    [InlineData("Model.gguf.txt", false)]
    public void IsModelFile_IsAGgufThatIsNoProjector(string path, bool expected) =>
        Assert.Equal(expected, HuggingFaceHub.IsModelFile(path));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData(" abc ", "Bearer abc")]
    public void Authorization_IsNullWithoutAToken(string? token, string? expected) =>
        Assert.Equal(expected, HuggingFaceHub.Authorization(token));

    [Fact]
    public void MessageOf_PrefersTheHubsError()
    {
        Assert.Equal("nope", HuggingFaceHub.MessageOf("""{"error": "nope"}"""));
        Assert.Equal("""{"error": 5}""", HuggingFaceHub.MessageOf("""{"error": 5}"""));
        Assert.Equal("{}", HuggingFaceHub.MessageOf("{}"));
        Assert.Equal("[1]", HuggingFaceHub.MessageOf("[1]"));
        Assert.Equal("Bad Gateway", HuggingFaceHub.MessageOf("Bad Gateway"));
        Assert.Equal("""{"error": ""}""", HuggingFaceHub.MessageOf("""{"error": ""}"""));
        Assert.Null(HuggingFaceHub.ErrorCodeOf("""{"error": ""}"""));
    }

    [Fact]
    public void MessageOf_TruncatesAlongBody() =>
        Assert.Equal(new string('x', 200) + " ...", HuggingFaceHub.MessageOf(new string('x', 300)));

    [Fact]
    public void ErrorCodeOf_ReadsTheCode()
    {
        Assert.Equal("authorization_pending", HuggingFaceHub.ErrorCodeOf("""{"error": "authorization_pending"}"""));
        Assert.Null(HuggingFaceHub.ErrorCodeOf("""{"error": 5}"""));
        Assert.Null(HuggingFaceHub.ErrorCodeOf("{}"));
        Assert.Null(HuggingFaceHub.ErrorCodeOf("[1]"));
        Assert.Null(HuggingFaceHub.ErrorCodeOf("Bad Gateway"));
        Assert.Null(HuggingFaceHub.ErrorCodeOf("""{"error": ""}"""));
    }

    [Fact]
    public void WorkingSetGb_AddsTheContextReserve()
    {
        Assert.Equal(HuggingFaceHub.ContextReserveGb, HuggingFaceHub.WorkingSetGb(0));
        Assert.Equal(2 + 1, HuggingFaceHub.WorkingSetGb(1024L * 1024 * 1024));
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(1, 40)]
    [InlineData(3, 20)]
    [InlineData(8, 8)]
    [InlineData(14, 4.5)]
    [InlineData(32, 1.5)]
    public void CpuTokensPerSecond_HitsTheCatalogsPoints(float paramsB, float expected) =>
        Assert.Equal(expected, HuggingFaceHub.CpuTokensPerSecond(paramsB), 1e-4);

    [Fact]
    public void CpuTokensPerSecond_InterpolatesAndExtrapolates()
    {
        var two = HuggingFaceHub.CpuTokensPerSecond(2);
        Assert.InRange(two, 20, 40);
        Assert.InRange(HuggingFaceHub.CpuTokensPerSecond(0.5f), 40, 200);
        Assert.InRange(HuggingFaceHub.CpuTokensPerSecond(70), 0.1f, 1.5f);
        Assert.InRange(HuggingFaceHub.GpuTokensPerSecond(2), 90, 120);
        Assert.Equal(60, HuggingFaceHub.GpuTokensPerSecond(0));
    }

    [Theory]
    [InlineData("Qwen3-14B-Q4_K_M.gguf", 14)]
    [InlineData("Qwen4-35B-A3B-UD-IQ4_XS.gguf", 35)]
    [InlineData("Llama-3.2-1B-Instruct-Q4_K_M.gguf", 1)]
    [InlineData("Phi-3-mini-4k-instruct-Q4_K_M.gguf", 0)]
    public void ParametersOf_ReadsTheSizeFromTheFileName(string name, float expected)
    {
        var model = new HubModel("o/r", "s", null, null, "llama", 0, false, []);
        var version = new HubVersion(name, []);

        Assert.Equal(expected, HuggingFaceHub.ParametersOf(model, version));
    }

    [Fact]
    public void ParametersOf_FallsBackToTheHubsCount()
    {
        var model = new HubModel("o/r", "s", null, null, "llama", 8_200_000_000, false, []);

        Assert.Equal(8.2f, HuggingFaceHub.ParametersOf(model, new HubVersion("phi-Q4_K_M.gguf", [])), 1e-5);
        Assert.Equal(0, HuggingFaceHub.ParametersOf(model with { Parameters = null }, new HubVersion("phi-Q4_K_M.gguf", [])));
    }

    [Fact]
    public void ModelFor_DescribesTheVersionLikeACatalogEntry()
    {
        var model = new HubModel("unsloth/Qwen3-GGUF", "abc", null, null, "qwen3", 8_000_000_000, true,
            ["Qwen3-8B-Q4_K_M.gguf"]);
        var version = HuggingFaceHub.Versions(
        [
            new HubFile("Qwen3-8B-UD-Q4_K_XL-00001-of-00002.gguf", 1024L * 1024 * 1024 * 4, "aa"),
            new HubFile("Qwen3-8B-UD-Q4_K_XL-00002-of-00002.gguf", 1024L * 1024 * 1024 * 1, null),
        ])[0];

        var entry = HuggingFaceHub.ModelFor(model, version);

        Assert.Equal("llama", entry.Family);
        Assert.Equal("Qwen3-8B-UD-Q4_K_XL.gguf", entry.Name);
        Assert.Equal("unsloth/Qwen3-GGUF", entry.Repo);
        Assert.Equal("abc", entry.Revision);
        Assert.Equal("Qwen3-8B-UD-Q4_K_XL-00001-of-00002.gguf", entry.File);
        Assert.Equal(["Qwen3-8B-UD-Q4_K_XL-00002-of-00002.gguf"], entry.AdditionalFiles);
        Assert.Equal(8, entry.ParamsB);
        Assert.Equal(7, entry.RamGb, 1e-5);
        Assert.Equal(8, entry.CpuFactor, 1e-4);
        Assert.Equal(60, entry.GpuFactor, 1e-4);
        Assert.Equal("Hugging Face: unsloth/Qwen3-GGUF", entry.Note);
        Assert.Equal("aa", entry.HashOf(entry.File));
        Assert.Null(entry.HashOf(entry.AdditionalFiles[0]));
        Assert.Null(entry.HashOf("other.gguf"));
        Assert.Equal("https://huggingface.co/unsloth/Qwen3-GGUF/resolve/abc/Qwen3-8B-UD-Q4_K_XL-00001-of-00002.gguf",
            entry.DownloadUrl.ToString());
    }

    [Theory]
    [InlineData(0, "~{0:0.0} GiB working set")]
    [InlineData(31.3, "fits: ~{0:0.0} GiB working set of {1:0} GiB RAM")]
    [InlineData(14, "too large for {1:0} GiB RAM: ~{0:0.0} GiB working set")]
    public void Verdict_JudgesTheWorkingSetAgainstTheRam(double ramGb, string expected)
    {
        var version = new HubVersion("v", [new HubFile("v-00001-of-00002.gguf", 1024L * 1024 * 1024 * 4, null),
            new HubFile("v-00002-of-00002.gguf", 1024L * 1024 * 1024, null)]);

        // formatted in the running culture, like the catalog's own figures
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, expected, 7.0, ramGb), HuggingFaceHub.Verdict(version, ramGb));
    }

    [Fact]
    public void HubException_CarriesTheHubsCode()
    {
        var exc = new HubException("message", "slow_down");

        Assert.Equal("message", exc.Message);
        Assert.Equal("slow_down", exc.Error);
        Assert.Null(new HubException("m").Error);
    }

    [Fact]
    public void Constructor_DefaultsToTheHttpFetch() =>
        Assert.NotNull(new HuggingFaceHub());

    [Fact]
    public void HubModel_DeconstructsIntoItsParts()
    {
        var model = new HubModel("o/r", "s", 1L, 2L, "llama", 3L, true, ["m.gguf"]);

        var (repository, sha, downloads, likes, architecture, parameters, gated, files) = model;

        Assert.Equal(("o/r", "s", 1L, 2L, "llama", 3L, true), (repository, sha, downloads, likes, architecture, parameters, gated));
        Assert.Equal(["m.gguf"], files);
    }
}
