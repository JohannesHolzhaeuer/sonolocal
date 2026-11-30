using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class BackendsTests
{
    private static readonly string[] ExpectedBackends = ["cuda", "sycl", "vulkan", "cpu"];

    private static SystemInfo System(bool gpu = false, bool vulkan = false, string? intelGpu = null, long ramGb = 16) =>
        new("windows", "x86_64", 8, ramGb * 1024 * 1024 * 1024,
            gpu ? [new Gpu("NVIDIA T4000", 8L * 1024 * 1024 * 1024, "551")] : [],
            VulkanAvailable: vulkan, IntelGpu: intelGpu);

    [Fact]
    public void Pick_NvidiaGpuMeansCuda()
    {
        Assert.Equal("cuda", Backends.Pick(System(gpu: true)));
    }

    [Fact]
    public void Pick_VulkanWithoutGpuMeansVulkan()
    {
        Assert.Equal("vulkan", Backends.Pick(System(vulkan: true)));
    }

    [Fact]
    public void Pick_NoGpuNoVulkanMeansCpu()
    {
        Assert.Equal("cpu", Backends.Pick(System()));
    }

    [Fact]
    public void Pick_IntelAloneIsStillNotCuda()
    {
        Assert.Equal("cpu", Backends.Pick(System(intelGpu: "Intel(R) Arc(TM) 140V")));
    }

    [Theory]
    [InlineData("cuda")]
    [InlineData("sycl")]
    [InlineData("vulkan")]
    [InlineData("cpu")]
    public void Pick_OverrideWins(string backend)
    {
        Assert.Equal(backend, Backends.Pick(System(gpu: true), backend));
    }

    [Fact]
    public void Pick_UnknownOverrideThrows()
    {
        Assert.Throws<ArgumentException>(() => Backends.Pick(System(), "metal"));
    }

    [Fact]
    public void All_IsInPreferenceOrder()
    {
        Assert.Equal(ExpectedBackends, Backends.All);
    }

    // -- per-tool selection -----------------------------------------------------

    [Fact]
    public void PickForTool_Whisper_NvidiaMeansCuda()
    {
        Assert.Equal("cuda", Backends.PickForTool(System(gpu: true, intelGpu: "Intel Arc"), "whisper"));
    }

    [Fact]
    public void PickForTool_Whisper_IntelAloneIsVulkanWhenAvailable()
    {
        Assert.Equal("vulkan", Backends.PickForTool(System(vulkan: true, intelGpu: "Intel UHD 770"), "whisper"));
    }

    [Fact]
    public void PickForTool_Whisper_IntelWithoutVulkanIsCpu()
    {
        Assert.Equal("cpu", Backends.PickForTool(System(intelGpu: "Intel UHD 770"), "whisper"));
    }

    [Fact]
    public void PickForTool_Llama_NvidiaMeansCuda()
    {
        Assert.Equal("cuda", Backends.PickForTool(System(gpu: true, intelGpu: "Intel Arc"), "llama"));
    }

    [Fact]
    public void PickForTool_Llama_IntelMeansSycl()
    {
        Assert.Equal("sycl", Backends.PickForTool(System(intelGpu: "Intel(R) Arc(TM) 140V"), "llama"));
    }

    [Fact]
    public void PickForTool_Llama_IntelWithoutVulkanIsSycl()
    {
        Assert.Equal("sycl", Backends.PickForTool(System(intelGpu: "Intel UHD 770"), "llama"));
    }

    [Fact]
    public void PickForTool_Llama_NoIntelIsVulkanWhenAvailable()
    {
        Assert.Equal("vulkan", Backends.PickForTool(System(vulkan: true), "llama"));
    }

    [Fact]
    public void PickForTool_Llama_NoGpuAtAllIsCpu()
    {
        Assert.Equal("cpu", Backends.PickForTool(System(), "llama"));
    }

    [Fact]
    public void PickForTool_UnknownToolUsesLlamaRules()
    {
        Assert.Equal("sycl", Backends.PickForTool(System(intelGpu: "Intel Arc"), "something"));
    }

    [Theory]
    [InlineData("cuda")]
    [InlineData("sycl")]
    [InlineData("vulkan")]
    [InlineData("cpu")]
    public void PickForTool_OverrideWins(string backend)
    {
        Assert.Equal(backend, Backends.PickForTool(System(gpu: true), "whisper", backend));
    }

    [Fact]
    public void PickForTool_UnknownOverrideThrows()
    {
        Assert.Throws<ArgumentException>(() => Backends.PickForTool(System(), "llama", "metal"));
    }
}
