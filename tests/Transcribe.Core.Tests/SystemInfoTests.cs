using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class SystemInfoTests
{
    private static SystemDetector.Runner FakeRunner(
        (int Rc, string Out)? nvidiaSmi = null,
        (int Rc, string Out)? vulkanInfo = null,
        (int Rc, string Out)? videoControllers = null)
    {
        return (cmd, _, _) =>
        {
            if (cmd[0] == "nvidia-smi")
            {
                return nvidiaSmi is null ? (1, "") : nvidiaSmi.Value;
            }

            if (cmd[0] == "vulkaninfo")
            {
                return vulkanInfo is null ? (1, "") : vulkanInfo.Value;
            }

            if (cmd[0] == "powershell.exe")
            {
                return videoControllers is null ? (1, "") : videoControllers.Value;
            }

            return (1, "");
        };
    }

    [Fact]
    public void ParseNvidiaSmi_ParsesTwoGpusWithVramAndDriver()
    {
        var output = "NVIDIA GeForce RTX 3060, 12288, 555.85\n"
            + "NVIDIA RTX A4000, 16384, 550.54\n";
        var gpus = SystemDetector.ParseNvidiaSmi(output);
        Assert.Equal(2, gpus.Count);
        Assert.Equal("NVIDIA GeForce RTX 3060", gpus[0].Name);
        Assert.Equal(12288L * 1024 * 1024, gpus[0].VramBytes);
        Assert.Equal("555.85", gpus[0].DriverVersion);
        Assert.Equal("NVIDIA RTX A4000", gpus[1].Name);
        Assert.Equal(16384L * 1024 * 1024, gpus[1].VramBytes);
    }

    [Fact]
    public void ParseNvidiaSmi_SkipsMalformedLines()
    {
        var output = "\n, 1024, 550.0\nNVIDIA T4, notanumber\n";
        var gpus = SystemDetector.ParseNvidiaSmi(output);
        Assert.Single(gpus);
        Assert.Equal("NVIDIA T4", gpus[0].Name);
        Assert.Null(gpus[0].VramBytes); // unparseable MiB
        Assert.Null(gpus[0].DriverVersion);
    }

    [Fact]
    public void ParseNvidiaSmi_EmptyOutput()
    {
        Assert.Empty(SystemDetector.ParseNvidiaSmi(""));
    }

    [Theory]
    [InlineData("amd64", "x86_64")]
    [InlineData("x64", "x86_64")]
    [InlineData("i386", "x86_64")]
    [InlineData("i686", "x86_64")]
    [InlineData("arm64", "aarch64")]
    [InlineData("aarch64", "aarch64")]
    [InlineData("riscv64", "riscv64")]
    [InlineData("AMD64", "x86_64")]
    public void NormalizeArch_MapsAliases(string input, string expected)
    {
        Assert.Equal(expected, SystemDetector.NormalizeArch(input));
    }

    [Fact]
    public void DetectGpus_ReturnsGpusWhenNvidiaSmiSucceeds()
    {
        var gpus = SystemDetector.DetectGpus(FakeRunner(nvidiaSmi: (0, "NVIDIA T4000, 8192, 551.86")));
        Assert.Single(gpus);
        Assert.Equal("NVIDIA T4000", gpus[0].Name);
    }

    [Fact]
    public void DetectGpus_EmptyWhenNvidiaSmiMissing()
    {
        Assert.Empty(SystemDetector.DetectGpus(FakeRunner()));
    }

    [Fact]
    public void DetectVulkan_RequiresZeroExitAndDeviceName()
    {
        Assert.True(SystemDetector.DetectVulkan(FakeRunner(vulkanInfo: (0, "deviceName : Intel UHD\n"))));
        Assert.False(SystemDetector.DetectVulkan(FakeRunner(vulkanInfo: (0, "no devices here"))));
        Assert.False(SystemDetector.DetectVulkan(FakeRunner()));
    }

    [Fact]
    public void ParseVideoControllers_FindsIntelAmongOtherAdapters()
    {
        var output = "NVIDIA GeForce RTX 4060\nIntel(R) Arc(TM) Pro A30 Graphics\n";
        Assert.Equal("Intel(R) Arc(TM) Pro A30 Graphics", SystemDetector.ParseVideoControllers(output));
    }

    [Fact]
    public void ParseVideoControllers_CaseInsensitiveAndTrimsLines()
    {
        Assert.Equal("INTEL UHD 770", SystemDetector.ParseVideoControllers("  INTEL UHD 770  \n"));
    }

    [Fact]
    public void ParseVideoControllers_NullWhenNoIntelAdapter()
    {
        Assert.Null(SystemDetector.ParseVideoControllers("NVIDIA GeForce RTX 4060\nAMD Radeon RX 7600\n"));
        Assert.Null(SystemDetector.ParseVideoControllers(""));
    }

    [Fact]
    public void DetectIntelGpu_RequiresZeroExit()
    {
        Assert.Equal(
            "Intel(R) Core(TM) Ultra 7 155U vPro",
            SystemDetector.DetectIntelGpu(FakeRunner(videoControllers: (0, "Intel(R) Core(TM) Ultra 7 155U vPro\n"))));
        Assert.Null(SystemDetector.DetectIntelGpu(FakeRunner(videoControllers: (1, "Intel Arc"))));
        Assert.Null(SystemDetector.DetectIntelGpu(FakeRunner()));
    }

    [Theory]
    [InlineData("AMD Radeon RX 7900 XTX", "AMD Radeon RX 7900 XTX")]
    [InlineData("Radeon Graphics", "Radeon Graphics")]
    public void ParseAmdGpu_FindsAmdOrRadeon(string output, string expected)
    {
        Assert.Equal(expected, SystemDetector.ParseAmdGpu(output));
    }

    [Fact]
    public void ParseAmdGpu_NullWhenThereIsNoAmdAdapter()
    {
        Assert.Null(SystemDetector.ParseAmdGpu("NVIDIA GeForce RTX 4060\nIntel Arc\n"));
        Assert.Null(SystemDetector.ParseAmdGpu("\n"));
    }

    [Fact]
    public void DetectAmdGpu_RequiresZeroExit()
    {
        Assert.Equal("AMD Radeon", SystemDetector.DetectAmdGpu(FakeRunner(videoControllers: (0, "AMD Radeon"))));
        Assert.Null(SystemDetector.DetectAmdGpu(FakeRunner(videoControllers: (1, "AMD Radeon"))));
    }

    [Fact]
    public void Detect_RecordsAmdGpuOnWindows()
    {
        var system = SystemDetector.Detect(
            runner: FakeRunner(videoControllers: (0, "AMD Radeon RX 7900 XTX\n")),
            ramBytes: 32L << 30,
            osName: "windows",
            arch: "amd64",
            cpuCount: 8);
        Assert.True(system.HasAmdGpu);
        Assert.Equal("AMD Radeon RX 7900 XTX", system.AmdGpu);
    }

    [Fact]
    public void Detect_AmdGpuOverrideWins()
    {
        var system = SystemDetector.Detect(
            runner: FakeRunner(videoControllers: (0, "AMD Radeon\n")), ramBytes: 16L << 30,
            osName: "windows", arch: "amd64", amdGpu: "Custom AMD GPU");
        Assert.Equal("Custom AMD GPU", system.AmdGpu);
    }

    [Fact]
    public void Detect_RecordsIntelGpuOnWindows()
    {
        var system = SystemDetector.Detect(
            runner: FakeRunner(videoControllers: (0, "Intel(R) UHD Graphics 770\n")),
            ramBytes: 32L * 1024 * 1024 * 1024,
            osName: "windows",
            arch: "amd64",
            cpuCount: 8);
        Assert.True(system.HasIntelGpu);
        Assert.Equal("Intel(R) UHD Graphics 770", system.IntelGpu);
    }

    [Fact]
    public void Detect_SkipsIntelProbeOffWindows()
    {
        var called = 0;
        SystemDetector.Runner counting = (cmd, _, _) =>
        {
            if (cmd[0] == "powershell.exe")
            {
                called++;
            }

            return (1, "");
        };
        var system = SystemDetector.Detect(runner: counting, ramBytes: 8L * 1024 * 1024 * 1024, osName: "linux", arch: "amd64");
        Assert.Equal(0, called);
        Assert.False(system.HasIntelGpu);
    }

    [Fact]
    public void Detect_IntelGpuOverrideWins()
    {
        var system = SystemDetector.Detect(
            runner: FakeRunner(videoControllers: (0, "NVIDIA GeForce RTX 4060\n")),
            ramBytes: 16L * 1024 * 1024 * 1024,
            osName: "windows",
            arch: "amd64",
            intelGpu: "Intel(R) Arc(TM) 140V");
        Assert.Equal("Intel(R) Arc(TM) 140V", system.IntelGpu);
        Assert.True(system.HasIntelGpu);
    }

    [Fact]
    public void Describe_WithIntelGpu()
    {
        var system = new SystemInfo("windows", "x86_64", 8, 32L * 1024 * 1024 * 1024,
            [], VulkanAvailable: true, IntelGpu: "Intel(R) Core(TM) Ultra 7 155U");
        var text = system.Describe();
        Assert.Contains("Intel(R) Core(TM) Ultra 7 155U (Intel)", text);
    }

    [Fact]
    public void Describe_WithAmdGpu()
    {
        var system = new SystemInfo("windows", "x86_64", 8, 32L << 30,
            [], AmdGpu: "AMD Radeon RX 7900 XTX");
        Assert.Contains("AMD Radeon RX 7900 XTX (AMD)", system.Describe());
    }

    [Fact]
    public void Detect_UsesInjectedRunnerAndOverrides()
    {
        var system = SystemDetector.Detect(
            runner: FakeRunner(nvidiaSmi: (0, "NVIDIA T4000, 8192, 551.86"), vulkanInfo: (0, "deviceName : x")),
            ramBytes: 32L * 1024 * 1024 * 1024,
            osName: "linux",
            arch: "amd64",
            cpuCount: 8);
        Assert.Equal("linux", system.OsName);
        Assert.Equal("x86_64", system.Arch);
        Assert.Equal(8, system.CpuCount);
        Assert.Equal(32d, system.RamGb);
        Assert.True(system.HasGpu);
        Assert.True(system.VulkanAvailable);
    }

    [Fact]
    public void Detect_DefaultsWithoutGpu()
    {
        var system = SystemDetector.Detect(runner: FakeRunner(), ramBytes: 8L * 1024 * 1024 * 1024, osName: "windows", arch: "x64");
        Assert.Equal("windows", system.OsName);
        Assert.Equal("x86_64", system.Arch);
        Assert.Equal(8d, system.RamGb);
        Assert.False(system.HasGpu);
        Assert.False(system.VulkanAvailable);
    }

    [Fact]
    public void Detect_NoArgumentsUsesRealProbes()
    {
        // No GPU assertions: CI runners have none; the dev machine may.
        var system = SystemDetector.Detect();
        Assert.NotEmpty(system.OsName);
        Assert.NotEmpty(system.Arch);
        Assert.True(system.CpuCount > 0);
        Assert.True(system.TotalRamBytes > 0);
    }

    [Fact]
    public void ParseMeminfo_ReadsMemTotal()
    {
        var text = "MemTotal:       16384000 kB\nMemFree:         1000 kB\n";
        Assert.Equal(16384000L * 1024, SystemDetector.ParseMeminfo(text));
    }

    [Fact]
    public void ParseMeminfo_ZeroWhenNoMemTotal()
    {
        Assert.Equal(0, SystemDetector.ParseMeminfo("MemFree: 1 kB\n"));
        Assert.Equal(0, SystemDetector.ParseMeminfo("MemTotal: garbage kB\n"));
        Assert.Equal(0, SystemDetector.ParseMeminfo("MemTotal:\n"));
    }

    [Fact]
    public void Describe_WithGpuVramAndDriver()
    {
        var system = new SystemInfo("windows", "x86_64", 8, 32L * 1024 * 1024 * 1024,
            [new Gpu("NVIDIA T4000", 8L * 1024 * 1024 * 1024, "551.86")], VulkanAvailable: true);
        var text = system.Describe();
        Assert.Contains("OS:          windows (x86_64, 8 CPUs)", text);
        Assert.Contains("RAM:         32.0 GiB", text);
        Assert.Contains("NVIDIA T4000, 8.0 GiB VRAM (NVIDIA, driver 551.86)", text);
        Assert.Contains("Vulkan:      available", text);
    }

    [Fact]
    public void Describe_WithoutGpuAndUnknownVramDriver()
    {
        var system = new SystemInfo("linux", "aarch64", 4, 0, [new Gpu("NVIDIA Something")], VulkanAvailable: false);
        var text = system.Describe();
        Assert.Contains("RAM:         0.0 GiB", text);
        Assert.Contains("NVIDIA Something (NVIDIA, driver ?)", text);
        Assert.Contains("Vulkan:      not detected", text);
    }
}
