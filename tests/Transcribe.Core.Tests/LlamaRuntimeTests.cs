using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class LlamaRuntimeTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("unknown")]
    [InlineData("b")]
    [InlineData("b12675")]
    [InlineData("src-b12968")]
    [InlineData("v1.1.0")]
    [InlineData("1.0.0")]
    public void SupportsQwen4_RejectsOldOrUnknownVersions(string? version)
    {
        Assert.False(LlamaRuntime.SupportsQwen4(version));
    }

    [Theory]
    [InlineData("b12969")]
    [InlineData("B13000")]
    [InlineData("src-b13041")]
    [InlineData("V2.0.0")]
    [InlineData("v1.1.1")]
    [InlineData("1.1.1")]
    [InlineData("v2.0.0")]
    public void SupportsQwen4_AcceptsQwen4BuildsAndReleases(string version)
    {
        Assert.True(LlamaRuntime.SupportsQwen4(version));
    }

    [Theory]
    [InlineData("ggml_vulkan: vk::Device::allocateMemory: ErrorOutOfDeviceMemory", true)]
    [InlineData("ggml_backend_buft_alloc_buffer_n_default: failed to allocate Vulkan0 buffer", true)]
    [InlineData("llama_model_load: unable to allocate CUDA0 buffer", true)]
    [InlineData("CUDA error: out of memory", true)]
    [InlineData("CUDA_ERROR_OUT_OF_MEMORY", true)]
    [InlineData("out of memory", false)]
    [InlineData("model file not found", false)]
    [InlineData("Vulkan device enumeration failed", false)]
    public void IsGpuMemoryFailure_OnlyMatchesGpuAllocationErrors(string output, bool expected)
    {
        Assert.Equal(expected, LlamaRuntime.IsGpuMemoryFailure(output));
    }

    [Fact]
    public void AddModelArguments_OrdinaryModelsKeepTheirCommandLine()
    {
        var plain = new List<string> { "llama" };
        var unknown = new List<string> { "llama" };
        LlamaRuntime.AddModelArguments(plain, null);
        LlamaRuntime.AddModelArguments(unknown, Models.LlamaModels[0]);
        Assert.Equal(["llama"], plain);
        Assert.Equal(["llama"], unknown);
        Assert.False(LlamaRuntime.IsQwen4(null));
        Assert.False(LlamaRuntime.IsQwen4(Models.LlamaModels[0]));
    }

    [Fact]
    public void AddModelArguments_Qwen4UsesLazyLoadingAndNoReasoning()
    {
        var model = Models.LlamaModels.Single(m => m.Name.Contains("IQ4_XS", StringComparison.Ordinal));
        var command = new List<string> { "llama" };
        LlamaRuntime.AddModelArguments(command, model);
        Assert.True(LlamaRuntime.IsQwen4(model));
        Assert.Equal(
        [
            "llama", "--load-mode", "mmap", "--lazy-mode", "on",
            "-ot", "per_layer_token_embd=CPU", "--reasoning", "off",
        ], command);
    }
}
