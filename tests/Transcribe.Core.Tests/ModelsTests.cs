using Transcribe.Core;

namespace Transcribe.Core.Tests;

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
        var model = new ModelInfo("whisper", "tiny", "ggerganov/whisper.cpp", "ggml-tiny.bin", 0.039f, 0.5f, 0.05f, 0.01f);
        Assert.Equal("CPU: 10-min audio ≈ 30 s", model.Estimate("cpu"));
        Assert.Equal("GPU: 10-min audio ≈ 6 s", model.Estimate("vulkan"));
    }

    [Fact]
    public void Estimate_WhisperOverOneMinuteShowsMinutes()
    {
        var model = new ModelInfo("whisper", "medium", "ggerganov/whisper.cpp", "ggml-medium.bin", 0.769f, 5f, 1.4f, 0.12f);
        Assert.Equal("CPU: 10-min audio ≈ 14 min", model.Estimate("cpu"));
        Assert.Equal("GPU: 10-min audio ≈ 1 min", model.Estimate("cuda"));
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
    [InlineData(8, false, 0, "base", "Llama 3.2 1B")]
    [InlineData(14, false, 0, "small", "Llama 3.2 3B")]
    [InlineData(24, false, 0, "medium", "Qwen3 8B")]
    [InlineData(64, false, 0, "large-v3", "Qwen3 14B")]
    [InlineData(64, true, 24, "large-v3", "Qwen3 32B")]
    [InlineData(64, true, 8, "large-v3", "Qwen3 14B")]
    [InlineData(64, true, 0, "large-v3", "Qwen3 14B")] // VRAM unknown: stay CPU-tier
    public void Recommend_MemoryTiers(long ramGb, bool cuda, long vramGb, string whisper, string llama)
    {
        var recommendation = Models.Recommend(System(ramGb, cuda, vramGb), backend: cuda ? "cuda" : "cpu");
        Assert.Equal(whisper, recommendation.Whisper.Name);
        Assert.Equal(llama, recommendation.Llama.Name);
        Assert.NotEmpty(recommendation.Reason);
    }

    [Fact]
    public void Catalog_ExposesRepoFileAndSizeFields()
    {
        var tiny = Models.WhisperModels[0];
        Assert.Equal("ggerganov/whisper.cpp", tiny.Repo);
        Assert.Equal("ggml-tiny.bin", tiny.File);
        Assert.Equal(0.039f, tiny.ParamsB);
        var llama = Models.LlamaModels[^1];
        Assert.Equal("Qwen/Qwen3-32B-GGUF", llama.Repo);
        Assert.Equal("Qwen3-32B-Q4_K_M.gguf", llama.File);
        Assert.Equal(32.0f, llama.ParamsB);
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
    public void Catalog_ListsAllModelsWithEstimates()
    {
        var lines = Models.Catalog();
        Assert.StartsWith("Model catalog (estimates", lines[0]);
        Assert.Contains(lines, l => l.Contains("whisper (transcription):"));
        Assert.Contains(lines, l => l.Contains("llama (summarization):"));
        Assert.Equal(1 + 2 + Models.WhisperModels.Count + Models.LlamaModels.Count, lines.Count);
    }
}
