using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

public class ModelsTests
{
    private static SystemInfo System(long ramGb, bool cuda = false, long? vramGb = null)
    {
        var gpus = cuda
            ? new[] { new Gpu("NVIDIA A100", vramGb is null ? null : vramGb.Value * 1024 * 1024 * 1024, "555.0") }
            : Array.Empty<Gpu>();
        return new("windows", "x86_64", 8, ramGb * 1024 * 1024 * 1024, gpus);
    }

    [Fact]
    public void Estimate_WhisperUnderOneMinuteShowsSeconds()
    {
        // the factor is minutes per 10 minutes of audio: half a minute, a tenth
        var model = new ModelInfo("whisper", "tiny", "ggerganov/whisper.cpp", "ggml-tiny.bin", 0.039f, 0.5f, 0.5f, 0.1f);
        Assert.Equal("CPU: 10-min audio ≈ 30 s", model.Estimate("cpu"));
        Assert.Equal("GPU: 10-min audio ≈ 6 s", model.Estimate("vulkan"));
        Assert.Equal("GPU: 10-min audio ≈ 6 s", model.Estimate("sycl")); // the Intel GPU runtime
    }

    [Fact]
    public void Estimate_WhisperRoundsToMinutesOrSeconds()
    {
        // 1.4 min per 10 minutes of audio rounds to a minute, 0.12 min are 7 s
        var model = new ModelInfo("whisper", "medium", "ggerganov/whisper.cpp", "ggml-medium.bin", 0.769f, 5f, 1.4f, 0.12f);
        Assert.Equal("CPU: 10-min audio ≈ 1 min", model.Estimate("cpu"));
        Assert.Equal("GPU: 10-min audio ≈ 7 s", model.Estimate("cuda"));
    }

    [Theory]
    [InlineData("whisper", "ggml-large-v3.bin", "cpu", "CPU: 10-min audio ≈ 4 min")]
    [InlineData("whisper", "ggml-large-v3.bin", "vulkan", "GPU: 10-min audio ≈ 15 s")]
    [InlineData("transcribe", "cohere-transcribe-2.0-Q8_0.gguf", "cpu", "CPU: 10-min audio ≈ 2 min")]
    [InlineData("transcribe", "cohere-transcribe-2.0-nano-Q8_0.gguf", "cuda", "GPU: 10-min audio ≈ 34 s")]
    public void Estimate_ShowsTheRunClocksFigureForTenMinutesOfAudio(string family, string file, string backend, string expected)
    {
        // the catalog card and the run clock must not disagree: the card's time
        // for 10 minutes of audio is the run clock's estimate for those
        var model = Models.Resolve(family, file);
        var card = expected[expected.IndexOf("≈ ", StringComparison.Ordinal)..];
        Assert.Equal(expected, model.Estimate(backend));
        Assert.Equal(card, Models.EstimateRun(model, 10, backend));
    }

    [Fact]
    public void Estimate_LlamaShowsTokensPerSecond()
    {
        var model = new ModelInfo("llama", "Llama 3.2 3B", "bartowski/Llama-3.2-3B-Instruct-GGUF", "Llama-3.2-3B-Instruct-Q4_K_M.gguf", 3f, 2.5f, 20f, 90f);
        Assert.Equal("CPU: ≈ 20 tok/s", model.Estimate("cpu"));
        Assert.Equal("GPU: ≈ 90 tok/s", model.Estimate("cuda"));
    }

    [Fact]
    public void Estimate_UnknownBackendFallsBackToCpu()
    {
        var model = new ModelInfo("llama", "x", "local", "x.gguf", 1f, 1f, 20f, 90f);
        Assert.Equal("CPU: ≈ 20 tok/s", model.Estimate("metal"));
    }

    [Theory]
    [InlineData("whisper", "ggml-large-v3.bin", "cpu", 60.0, "≈ 24 min")]    // 60/10 * 4 min
    [InlineData("whisper", "ggml-large-v3.bin", "vulkan", 60.0, "≈ 2 min")]  // 60/10 * 0.25 min
    [InlineData("whisper", "ggml-large-v3.bin", "vulkan", 10.0, "≈ 15 s")]   // under a minute -> seconds
    [InlineData("llama", "Qwen3-14B-Q4_K_M.gguf", "cpu", 60.0, "≈ 37 min")]  // (60*160+500) / 4.5 tok/s
    [InlineData("llama", "Qwen3-14B-Q4_K_M.gguf", "cuda", 60.0, "≈ 4 min")]  // same at 40 tok/s
    [InlineData("llama", "Qwen3-14B-Q4_K_M.gguf", "sycl", 60.0, "≈ 4 min")]  // SYCL is estimated like the other GPUs
    public void EstimateRun_ScalesWithTheAudioLength(string family, string file, string backend, double minutes, string expected)
    {
        Assert.Equal(expected, Models.EstimateRun(Models.Resolve(family, file), minutes, backend));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    public void EstimateRun_WithoutAKnownLengthIsNull(double? minutes)
    {
        Assert.Null(Models.EstimateRun(Models.Resolve("whisper", "ggml-large-v3.bin"), minutes, "cpu"));
    }

    [Theory]
    [InlineData(0.001, "1 s")]
    [InlineData(0.5, "30 s")]
    [InlineData(8.4, "8 min")]
    [InlineData(62.0, "1 h 2 min")]
    public void FormatMinutes_HumanReadable(double minutes, string expected)
    {
        Assert.Equal(expected, Models.FormatMinutes(minutes));
    }

    // The models run sequentially, so each only has to fit in the RAM on its
    // own (largest fitting model wins, 8 GiB headroom): a "32 GiB" machine
    // (which reports ~31.3 GiB to the OS) already gets whisper large-v3.
    [Theory]
    [InlineData(8, false, 0, "tiny", "Llama 3.2 1B")] // nothing fits: smallest-model floor
    [InlineData(10, false, 0, "small", "Llama 3.2 1B")] // small fits exactly (2 + 8 = 10)
    [InlineData(14, false, 0, "medium", "Llama 3.2 3B")]
    [InlineData(24, false, 0, "large-v3", "Qwen4 35B-A3B IQ2_XS")]
    [InlineData(31, false, 0, "large-v3", "Qwen4 35B-A3B IQ4_XS")] // a 32 GiB machine reports ~31.3 (BIOS reserve)
    [InlineData(64, false, 0, "large-v3", "Qwen4 35B-A3B Q4_K_XL")] // Qwen3 32B stays excluded on CPU
    [InlineData(64, true, 24, "large-v3", "Qwen4 35B-A3B Q4_K_XL")]
    [InlineData(64, true, 8, "large-v3", "Qwen4 35B-A3B Q4_K_XL")]
    [InlineData(64, true, 0, "large-v3", "Qwen4 35B-A3B Q4_K_XL")] // VRAM reported as 0: stay CPU-tier, RAM still selects the quant
    public void Recommend_LargestFittingModelPerFamily(long ramGb, bool cuda, long vramGb, string whisper, string llama)
    {
        var recommendation = Models.Recommend(System(ramGb, cuda, vramGb), backend: cuda ? "cuda" : "cpu");
        Assert.Equal(whisper, recommendation.Whisper.Name);
        Assert.Equal(llama, recommendation.Llama.Name);
        Assert.NotEmpty(recommendation.Reason);
    }

    [Fact]
    public void Languages_AutoIsFirstAndTheCodesAreUnique()
    {
        Assert.Equal("auto", Models.Languages[0].Code);
        Assert.Contains(Models.Languages, l => l.Code == "de");
        Assert.Contains(Models.Languages, l => l.Code == "en");
        Assert.Equal(Models.Languages.Count, Models.Languages.Select(l => l.Code).Distinct().Count());
    }

    [Theory]
    [InlineData(14, "de", "Qwen3 8B")]    // without a language: Llama 3.2 3B (2.5 + 8 fits in 14)
    [InlineData(8, "de", "Qwen3 8B")]     // without a language: the Llama 3.2 1B floor
    [InlineData(24, "ja", "Qwen4 35B-A3B IQ2_XS")]
    [InlineData(64, "fr", "Qwen4 35B-A3B Q4_K_XL")] // Qwen3 32B stays excluded on CPU
    [InlineData(14, "en", "Llama 3.2 3B")]  // English: English-centric models are fine
    [InlineData(14, "auto", "Llama 3.2 3B")] // auto-detect: no preference
    public void Recommend_ANonEnglishLanguagePrefersTheMultilingualLlamaModels(
        long ramGb, string language, string expectedLlama)
    {
        var recommendation = Models.Recommend(System(ramGb), backend: "cpu", language: language);
        Assert.Equal(expectedLlama, recommendation.Llama.Name);
        // the whisper choice does not depend on the language
        Assert.Equal(Models.Recommend(System(ramGb), backend: "cpu").Whisper, recommendation.Whisper);
        if (language is not ("auto" or "en"))
        {
            Assert.Contains("English-centric", recommendation.Reason);
        }
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("en")]
    [InlineData(null)]
    [InlineData("  ")]
    public void LlamaForLanguage_NoPreferenceForAutoEnglishOrNoLanguage(string? language)
    {
        Assert.Null(Models.LlamaForLanguage(System(16), backend: "cpu", language));
    }

    [Theory]
    [InlineData(64, "de", "Qwen4 35B-A3B Q4_K_XL")]
    [InlineData(24, "de", "Qwen4 35B-A3B IQ2_XS")]
    [InlineData(16, "fr", "Qwen3 8B")]    // 14B needs 11 + 8 GiB, too much for 16
    [InlineData(14, "de", "Qwen3 8B")]    // nothing fits: the smallest Qwen3 is the floor
    [InlineData(6, "ja", "Qwen3 8B")]
    public void LlamaForLanguage_NonEnglishPicksTheLargestFittingQwen3(long ramGb, string language, string expected)
    {
        var model = Models.LlamaForLanguage(System(ramGb), backend: "cpu", language);
        Assert.Equal(expected, model!.Name);
        Assert.StartsWith("Qwen", model.Name, StringComparison.Ordinal); // no English-centric model for non-English
    }

    [Fact]
    public void LlamaForLanguage_CudaWithEnoughVramPicksQwen4()
    {
        var model = Models.LlamaForLanguage(System(64, cuda: true, vramGb: 24), backend: "cuda", "de");
        Assert.Equal("Qwen4 35B-A3B Q4_K_XL", model!.Name);
    }

    [Fact]
    public void LlamaForRecordingLanguage_PreservesTheSelectedQwenQuantization()
    {
        var selected = Models.LlamaModels.Single(m => m.Name.EndsWith("IQ3_XXS", StringComparison.Ordinal));
        var system = System(32);
        var recommendedInstead = Models.LlamaForLanguage(system, "cpu", "de");
        Assert.NotNull(recommendedInstead);
        Assert.NotEqual(selected.File, recommendedInstead.File);

        var choice = Models.LlamaForRecordingLanguage(selected, system, "cpu", "de");

        Assert.Same(selected, choice);
    }

    [Theory]
    [InlineData("de", "Qwen3-8B-Q4_K_M.gguf")]
    [InlineData("en", "Llama-3.2-3B-Instruct-Q4_K_M.gguf")]
    [InlineData("auto", "Llama-3.2-3B-Instruct-Q4_K_M.gguf")]
    public void LlamaForRecordingLanguage_ReplacesOnlyTheEnglishCentricFallbackWhenNeeded(
        string language, string expectedFile)
    {
        var selected = Models.LlamaModels[1];

        var choice = Models.LlamaForRecordingLanguage(selected, System(16), "cpu", language);

        Assert.Equal(expectedFile, choice.File);
    }

    [Fact]
    public void LlamaForRecordingLanguage_WithoutSystemKeepsTheCurrentChoice()
    {
        var selected = Models.LlamaModels[0];

        Assert.Same(selected, Models.LlamaForRecordingLanguage(selected, null, "cpu", "de"));
    }

    [Fact]
    public void Recommend_AKnownNonEnglishLanguageKeepsCudaQwen332B()
    {
        // Qwen3 32B is multilingual: it is still recommended on a big CUDA GPU
        var recommendation = Models.Recommend(System(64, cuda: true, vramGb: 24), backend: "cuda", language: "de");
        Assert.Equal("Qwen4 35B-A3B Q4_K_XL", recommendation.Llama.Name);
        Assert.Contains("English-centric", recommendation.Reason);
    }

    [Fact]
    public void Recommend_CudaBackendWithoutGpuStaysOnCpuTier()
    {
        var recommendation = Models.Recommend(System(64, cuda: false), backend: "cuda");
        Assert.Equal("large-v3", recommendation.Whisper.Name);
        Assert.Equal("Qwen4 35B-A3B Q4_K_XL", recommendation.Llama.Name);
    }

    [Fact]
    public void Recommend_CudaWithUnknownVramStaysOnCpuTier()
    {
        var recommendation = Models.Recommend(System(64, cuda: true, vramGb: null), backend: "cuda");
        Assert.Equal("large-v3", recommendation.Whisper.Name);
        Assert.Equal("Qwen4 35B-A3B Q4_K_XL", recommendation.Llama.Name);
    }

    [Fact]
    public void Catalog_ExposesRepoFileAndSizeFields()
    {
        var tiny = Models.WhisperModels[0];
        Assert.Equal("ggerganov/whisper.cpp", tiny.Repo);
        Assert.Equal("ggml-tiny.bin", tiny.File);
        Assert.Equal(0.039f, tiny.ParamsB);
        var llama = Models.LlamaModels[^1];
        Assert.Equal("unsloth/Qwen4-35B-A3B-GGUF", llama.Repo);
        Assert.Equal("UD-Q4_K_XL/Qwen4-35B-A3B-UD-Q4_K_XL-00001-of-00002.gguf", llama.File);
        Assert.Equal("UD-Q4_K_XL/Qwen4-35B-A3B-UD-Q4_K_XL-00002-of-00002.gguf", Assert.Single(llama.AdditionalFiles));
        Assert.Equal("qwen4", llama.RuntimeProfile);
        Assert.Equal(56.0f, llama.ParamsB);
    }

    [Fact]
    public void DownloadUrl_IsTheHfResolveEndpoint()
    {
        var tiny = Models.WhisperModels[0];
        Assert.Equal(
            new Uri("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.bin"),
            tiny.DownloadUrl);
        var qwen = Models.LlamaModels.Single(m => m.Name == "Qwen3 8B");
        Assert.Equal(
            new Uri("https://huggingface.co/Qwen/Qwen3-8B-GGUF/resolve/main/Qwen3-8B-Q4_K_M.gguf"),
            qwen.DownloadUrl);
    }

    [Fact]
    public void Resolve_KnownFilesComeFromTheCatalog()
    {
        var whisper = Models.Resolve("whisper", "ggml-small.bin");
        Assert.Equal("small", whisper.Name);
        Assert.Equal("ggerganov/whisper.cpp", whisper.Repo);
        var llama = Models.Resolve("llama", "Qwen3-14B-Q4_K_M.gguf");
        Assert.Equal("Qwen3 14B", llama.Name);
    }

    [Fact]
    public void Resolve_UnknownFilesBecomeMinimalEntries()
    {
        var model = Models.Resolve("llama", "my-model-Q4_K_M.gguf");
        Assert.Equal("my-model-Q4_K_M.gguf", model.File);
        Assert.Equal("llama", model.Family);
        Assert.Equal("local", model.Repo);
        Assert.Equal(0f, model.RamGb);
        Assert.Contains("added manually", model.Note);
    }

    [Fact]
    public void Resolve_FindsASearchedModelAfterTheCatalog()
    {
        var searched = new ModelInfo("llama", "Mistral-7B-Q4_K_M.gguf", "o/r", "Mistral-7B-Q4_K_M.gguf", 7f, 6f, 9f, 70f, "Hugging Face: o/r")
        {
            Revision = "abc",
            Hashes = new Dictionary<string, string> { ["Mistral-7B-Q4_K_M.gguf"] = "ff" },
        };
        var llamaOfAnotherFamily = new ModelInfo("whisper", "w", "o/w", "w", 1f, 1f, 1f, 1f);

        Assert.Equal("o/r", Models.Resolve("llama", "Mistral-7B-Q4_K_M.gguf", [searched, llamaOfAnotherFamily]).Repo);
        Assert.Equal("Qwen3 14B", Models.Resolve("llama", "Qwen3-14B-Q4_K_M.gguf", [searched]).Name);
        Assert.Equal("local", Models.Resolve("llama", "my-model-Q4_K_M.gguf", [searched]).Repo);
        // a model of another family does not answer for a whisper file of the same name
        Assert.Equal("local", Models.Resolve("whisper", llamaOfAnotherFamily.File, [llamaOfAnotherFamily with { Family = "llama" }]).Repo);
        Assert.Equal("main", Models.Resolve("llama", "Qwen3-14B-Q4_K_M.gguf").Revision);
        Assert.Null(Models.Resolve("llama", "Qwen3-14B-Q4_K_M.gguf").HashOf("other.gguf"));
        Assert.Equal("500a8806e85ee9c83f3ae08420295592451379b4f8cf2d0f41c15dffeb6b81f0",
            Models.Resolve("llama", "Qwen3-14B-Q4_K_M.gguf").HashOf("Qwen3-14B-Q4_K_M.gguf"));
    }

    [Fact]
    public void All_ListsTheCatalogThenTheSearchedModelsOfTheFamily()
    {
        var searched = new ModelInfo("llama", "M.gguf", "o/r", "M.gguf", 1f, 1f, 1f, 1f);
        var whisper = new ModelInfo("whisper", "w", "o/w", "w", 1f, 1f, 1f, 1f);

        var llama = Models.All("llama", [whisper, searched]);

        Assert.Equal(Models.LlamaModels.Count + 1, llama.Count);
        Assert.Same(searched, llama[^1]);
        Assert.Equal(Models.WhisperModels, Models.All("whisper", [searched]));
        Assert.Equal(Models.LlamaModels, Models.All("llama"));
    }

    [Fact]
    public void DownloadUrl_UsesTheRevision()
    {
        var searched = new ModelInfo("llama", "M.gguf", "o/r", "sub/M.gguf", 1f, 1f, 1f, 1f) { Revision = "abc" };

        Assert.Equal("https://huggingface.co/o/r/resolve/abc/sub/M.gguf", searched.DownloadUrl.ToString());
        Assert.Equal("https://huggingface.co/Qwen/Qwen3-8B-GGUF/resolve/main/Qwen3-8B-Q4_K_M.gguf",
            Models.Resolve("llama", "Qwen3-8B-Q4_K_M.gguf").DownloadUrl.ToString());
    }

    [Fact]
    public void Catalog_ListsAllModelsWithEstimates()
    {
        var lines = Models.Catalog();
        Assert.StartsWith("Model catalog (estimates", lines[0]);
        Assert.Contains(lines, l => l.Contains("whisper (transcription):"));
        Assert.Contains(lines, l => l.Contains("llama (summarization):"));
        Assert.Equal(1 + 2 + Models.WhisperModels.Count + Models.LlamaModels.Count, lines.Count);
    }
}
