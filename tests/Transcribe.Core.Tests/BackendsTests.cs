using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class BackendsTests
{
    private static SystemInfo System(bool gpu = false, bool vulkan = false, long ramGb = 16) =>
        new("windows", "x86_64", 8, ramGb * 1024 * 1024 * 1024,
            gpu ? [new Gpu("NVIDIA T4000", 8L * 1024 * 1024 * 1024, "551")] : []);

    [Fact]
    public void Pick_NvidiaGpuMeansCuda()
    {
        Assert.Equal("cuda", Backends.Pick(System(gpu: true)));
    }

    [Fact]
    public void Pick_VulkanWithoutGpuMeansVulkan()
    {
        Assert.Equal("vulkan", Backends.Pick(new SystemInfo("windows", "x86_64", 8, 16L << 30, [], VulkanAvailable: true)));
    }

    [Fact]
    public void Pick_NoGpuNoVulkanMeansCpu()
    {
        Assert.Equal("cpu", Backends.Pick(System()));
    }

    [Theory]
    [InlineData("cuda")]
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
        Assert.Equal(new[] { "cuda", "vulkan", "cpu" }, Backends.All);
    }
}
