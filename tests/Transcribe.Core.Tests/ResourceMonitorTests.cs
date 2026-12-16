using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class ResourceMonitorTests
{
    private const long Gib = 1024L * 1024 * 1024;
    private const long Mib = 1024L * 1024;

    // -- the line ---------------------------------------------------------------------------

    [Fact]
    public void Describe_ShowsEveryValue()
    {
        var usage = new ResourceUsage(37.4, 25 * Gib, 32 * Gib, 68.2, 5 * Gib, 8 * Gib, 512 * Mib);

        Assert.Equal("CPU 37 % · RAM 25.0 GB / 32.0 GB · GPU 68 % · VRAM 5.0 GB / 8.0 GB + 512 MB shared", usage.Describe());
    }

    [Fact]
    public void Describe_ShowsAMachineWithoutAGpu()
    {
        var usage = new ResourceUsage(12, 10 * Gib, 16 * Gib, null, null, null, null);

        Assert.Equal("CPU 12 % · RAM 10.0 GB / 16.0 GB · GPU — · VRAM —", usage.Describe());
    }

    [Fact]
    public void Describe_ShowsTheSharedMemoryOfAGpuWithoutItsOwn()
    {
        // an integrated GPU: the shared memory is where its data lives
        Assert.Equal(
            "VRAM 3.0 GB (shared)",
            new ResourceUsage(0, 0, 0, 0, 400 * Mib, null, 3 * Gib).Describe().Split("· ")[^1]);
        // nothing shared in use: the small dedicated amount
        Assert.Equal(
            "VRAM 400 MB",
            new ResourceUsage(0, 0, 0, 0, 400 * Mib, null, 0).Describe().Split("· ")[^1]);
        Assert.Equal(
            "VRAM —",
            new ResourceUsage(0, 0, 0, 0, null, null, null).Describe().Split("· ")[^1]);
    }

    [Fact]
    public void Describe_ShowsWhatCouldNotBeRead()
    {
        Assert.Equal("CPU — · RAM — · GPU — · VRAM —", new ResourceUsage(null, 0, 0, null, null, null, null).Describe());
        // the total is unknown, the use is not
        Assert.Equal("RAM 12.5 GB", new ResourceUsage(0, 25 * Gib / 2, 0, 0, 0, 0, 0).Describe().Split(" · ")[1]);
        // a dedicated total without shared memory in use
        Assert.Equal("VRAM 1.0 GB / 8.0 GB", new ResourceUsage(0, 0, 0, 0, Gib, 8 * Gib, 0).Describe().Split(" · ")[^1]);
    }

    // -- the GPU counters -------------------------------------------------------------------

    [Fact]
    public void EngineType_IsTheEndOfTheInstanceName()
    {
        Assert.Equal("3d", ResourceMonitor.EngineType("pid_1764_luid_0x00000000_0x00019c9a_phys_0_eng_0_engtype_3d"));
        Assert.Equal("compute 1", ResourceMonitor.EngineType("pid_7_luid_0x1_phys_0_eng_3_engtype_compute 1"));
        Assert.Null(ResourceMonitor.EngineType("luid_0x1_phys_0"));
    }

    [Fact]
    public void Aggregate_TakesTheBusiestEngineTypeAndSumsTheMemory()
    {
        var samples = new GpuCounterSamples(
            [
                // two processes on the 3d engines: 70 % together
                ("pid_1_luid_a_phys_0_eng_0_engtype_3d", 30),
                ("pid_2_luid_a_phys_0_eng_1_engtype_3d", 40),
                ("pid_3_luid_a_phys_0_eng_2_engtype_copy", 20),
                ("pid_4_luid_a_phys_0_eng_3", 10), // no engine type: the instance is its own group
                ("pid_5_luid_a_phys_0_eng_4_engtype_3d", double.NaN), // no value yet: skipped
            ],
            [("luid_a_phys_0", 400 * Mib), ("luid_b_phys_0", 8 * Gib), ("luid_c_phys_0", double.NaN)],
            [("luid_a_phys_0", 3 * Gib), ("luid_b_phys_0", 0)]);

        var counters = ResourceMonitor.Aggregate(samples);

        Assert.Equal(70, counters.BusyPercent);
        Assert.Equal(8 * Gib + 400 * Mib, counters.DedicatedBytes);
        Assert.Equal(3 * Gib, counters.SharedBytes);
    }

    [Fact]
    public void Aggregate_CapsTheEngineTypesAndHandlesNoEngine()
    {
        var capped = ResourceMonitor.Aggregate(new GpuCounterSamples(
            [("pid_1_luid_a_eng_0_engtype_3d", 80), ("pid_2_luid_a_eng_1_engtype_3d", 80)], [], []));
        Assert.Equal(100, capped.BusyPercent);

        var none = ResourceMonitor.Aggregate(new GpuCounterSamples([], [], []));
        Assert.Null(none.BusyPercent);
        Assert.Equal(0, none.DedicatedBytes);
        Assert.Equal(0, none.SharedBytes);
    }

    // -- the samples ------------------------------------------------------------------------

    private static GpuCounterSamples Gpu() => new(
        [("pid_1_luid_a_eng_0_engtype_3d", 60)], [("luid_a", 5 * Gib)], [("luid_a", 512 * Mib)]);

    [Fact]
    public void Read_LeavesTheCpuRateToTheSecondSample()
    {
        var times = 0;
        var monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            Memory = () => (32 * Gib, 20 * Gib),
            SystemTimes = () => (++times == 1 ? (900, 1000, 100) : (940, 1100, 200)),
            Gpu = () => Gpu(),
            DedicatedGpuMemory = () => 8 * Gib,
        });

        var first = monitor.Read();

        Assert.Null(first.CpuPercent); // a rate needs a second sample
        Assert.Equal(12 * Gib, first.RamUsedBytes);
        Assert.Equal(32 * Gib, first.RamTotalBytes);
        Assert.Equal(60, first.GpuPercent);
        Assert.Equal(5 * Gib, first.VramUsedBytes);
        Assert.Equal(8 * Gib, first.VramTotalBytes);
        Assert.Equal(512 * Mib, first.SharedGpuBytes);

        // 200 time units passed (kernel + user), 40 of them idle: 80 % busy
        var second = monitor.Read();
        Assert.Equal(80, second.CpuPercent);
    }

    [Fact]
    public void Read_NeedsTheSecondSampleToBeLater()
    {
        var times = 0;
        var monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            SystemTimes = () => (++times == 1 ? (900, 1000, 100) : (900, 1000, 100)),
            Gpu = () => null,
        });

        Assert.Null(monitor.Read().CpuPercent);
        Assert.Null(monitor.Read().CpuPercent); // no time passed: no rate
        Assert.Null(monitor.Read().GpuPercent); // no GPU
        Assert.Null(monitor.Read().VramUsedBytes);
        Assert.Null(monitor.Read().VramTotalBytes); // the capacity is not even asked for without a GPU
        Assert.Null(monitor.Read().SharedGpuBytes);
    }

    [Fact]
    public void Read_ClampsTheCpuRate()
    {
        // the idle time grows faster than the total time (impossible, but the
        // numbers may move between the two reads): the rate stays in 0-100
        var times = 0;
        var monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            SystemTimes = () => (++times == 1 ? (100, 1000, 0) : (200, 1050, 0)),
        });
        monitor.Read();
        Assert.Equal(0, monitor.Read().CpuPercent);

        times = 0;
        monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            SystemTimes = () => (++times == 1 ? (100, 1000, 0) : (50, 1050, 0)),
        });
        monitor.Read();
        Assert.Equal(100, monitor.Read().CpuPercent);
    }

    [Fact]
    public void Read_KeepsWhatItCouldReadWhenAProbeFails()
    {
        var monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            Memory = () => throw new InvalidOperationException("no memory status"),
            SystemTimes = () => throw new InvalidOperationException("no system times"),
            Gpu = () => throw new InvalidOperationException("no counters"),
            DedicatedGpuMemory = () => throw new InvalidOperationException("no registry"),
            CpuTemperature = () => throw new InvalidOperationException("no sensor"),
            GpuTemperature = () => null,
        });

        var usage = monitor.Read();

        Assert.Equal("CPU — · RAM — · GPU — · VRAM —", usage.Describe());
    }

    [Fact]
    public void Read_IgnoresATokenDedicatedCapacity()
    {
        // 512 MiB of dedicated memory is an integrated GPU's token amount:
        // the shared memory is shown instead
        var monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            Gpu = () => Gpu(),
            DedicatedGpuMemory = () => 512 * Mib,
        });

        Assert.Null(monitor.Read().VramTotalBytes);
        Assert.Equal("VRAM 512 MB (shared)", monitor.Read().Describe().Split(" · ")[^1]);

        monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            Gpu = () => Gpu(),
            DedicatedGpuMemory = () => null,
        });
        Assert.Null(monitor.Read().VramTotalBytes);
    }

    [Fact]
    public void Read_UsesTheRealProbesWhenNoSeamIsGiven()
    {
        // the real memory probe works on every Windows host; the CPU rate
        // needs a second sample (the GPU probe is the OS's business)
        var monitor = new ResourceMonitor();

        var usage = monitor.Read();

        Assert.True(usage.RamTotalBytes > 0);
        Assert.True(usage.RamUsedBytes > 0 && usage.RamUsedBytes <= usage.RamTotalBytes);
        Assert.Null(usage.CpuPercent);
    }

    [Fact]
    public void Size_UsesMBelowAGigabyte()
    {
        Assert.Equal("0 MB", ResourceUsage.Size(0));
        Assert.Equal("512 MB", ResourceUsage.Size(512 * Mib));
        Assert.Equal("1.0 GB", ResourceUsage.Size(Gib));
        Assert.Equal("12.5 GB", ResourceUsage.Size(25 * Gib / 2));
    }

    [Fact]
    public void Read_ReportsTheTemperaturesThatWereRead()
    {
        var monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            CpuTemperature = () => 62.46,
            GpuTemperature = () => 0.0,
        });

        var usage = monitor.Read();

        Assert.Equal(62.5, usage.CpuTemperature); // one decimal
        Assert.Equal(0.0, usage.GpuTemperature);
        Assert.Equal((62.5, 0.0, 62.5, "CPU"), (usage.Temperatures.Cpu, usage.Temperatures.Gpu, usage.Temperatures.Hottest, usage.Temperatures.HottestSensor));
        Assert.Contains("CPU — (62 °C)", usage.Describe());
        Assert.Contains("(0 °C)", usage.Describe());
    }

    [Fact]
    public void ReadTemperatures_ReadsTheSensorsAlone()
    {
        var monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            CpuTemperature = () => 62.46,
            GpuTemperature = () => throw new InvalidOperationException("no sensor"),
        });

        var temperatures = monitor.ReadTemperatures();

        Assert.Equal(62.5, temperatures.Cpu); // one decimal
        Assert.Null(temperatures.Gpu);
        Assert.Equal(62.5, temperatures.Hottest);
    }

    [Theory]
    [InlineData(-0.5)]
    [InlineData(150.1)]
    public void Read_IgnoresAnImpossibleTemperature(double celsius)
    {
        var monitor = new ResourceMonitor(new ResourceMonitor.Seams { CpuTemperature = () => celsius });

        Assert.Null(monitor.Read().CpuTemperature);
    }

    [Fact]
    public void Read_LeavesATemperatureUnreadWhenItsProbeFailsOrHasNoValue()
    {
        var calls = 0;
        var monitor = new ResourceMonitor(new ResourceMonitor.Seams
        {
            CpuTemperature = () => ++calls == 1 ? null : throw new InvalidOperationException("no sensor"),
        });

        var first = monitor.Read();
        var second = monitor.Read();

        Assert.Null(first.CpuTemperature);
        Assert.Null(second.CpuTemperature);
    }

    [Fact]
    public void Read_UsesTheRealTemperatureProbesByDefault()
    {
        // the real probes on this host: a value or null, never an exception
        var cpu = TemperatureProbe.ReadCpu();
        var gpu = TemperatureProbe.ReadGpu();
        Assert.True(cpu is null || cpu is >= 0 and <= 150);
        Assert.True(gpu is null || gpu is >= 0 and <= 150);
    }

    [Fact]
    public void ThermalZones_PickTheHottestZoneOfADevice()
    {
        (string, double)[] zones = [("\\_TZ.CPUZ", 61.8), ("\\_TZ.CPUB", 62.4), ("\\_TZ.GFXZ", 45.0), ("\\_TZ.BATZ", 40.0)];

        Assert.Equal(62.4, ThermalZoneCounters.Cpu(zones));
        Assert.Equal(45.0, ThermalZoneCounters.Gpu(zones));
        Assert.Null(ThermalZoneCounters.Cpu(null));
        Assert.Null(ThermalZoneCounters.Gpu(null));
        Assert.Null(ThermalZoneCounters.Cpu([("\\_TZ.BATZ", 40.0)])); // no CPU zone
        Assert.Null(ThermalZoneCounters.Gpu([("\\_TZ.BATZ", 40.0)])); // no graphics zone
        Assert.Equal(41.0, ThermalZoneCounters.Gpu([("\\_TZ.GPU0", 41.0)])); // "GPU" names it too
    }

    // -- the usage bars ---------------------------------------------------------------------

    [Fact]
    public void Fractions_RelatesEveryValueToItsTotal()
    {
        var usage = new ResourceUsage(37.5, 25 * Gib, 32 * Gib, 68, 5 * Gib, 8 * Gib, 512 * Mib);

        var fractions = usage.Fractions();

        Assert.Equal(0.375, fractions.Cpu);
        Assert.Equal(25 / 32.0, fractions.Ram);
        Assert.Equal(0.68, fractions.Gpu);
        Assert.Equal(5 / 8.0, fractions.Vram); // the dedicated memory over its capacity
    }

    [Fact]
    public void Fractions_RelatesTheSharedMemoryOfAGpuWithoutItsOwnToTheRam()
    {
        // an integrated GPU: the shared memory is system RAM the GPU uses
        Assert.Equal(
            3 / 32.0,
            new ResourceUsage(0, 10 * Gib, 32 * Gib, 0, 400 * Mib, null, 3 * Gib).Fractions().Vram);
    }

    [Fact]
    public void Fractions_IsAGapForWhatCouldNotBeRead()
    {
        var none = new ResourceUsage(null, 0, 0, null, null, null, null).Fractions();
        Assert.Null(none.Cpu);
        Assert.Null(none.Ram);
        Assert.Null(none.Gpu);
        Assert.Null(none.Vram);

        // a used amount without a total is unknown, so is a total of zero
        Assert.Null(new ResourceUsage(0, 5 * Gib, 0, 0, 0, 0, 0).Fractions().Ram);
        Assert.Null(new ResourceUsage(0, 0, 0, 0, 5 * Gib, 0, 0).Fractions().Vram);
        Assert.Null(new ResourceUsage(0, 0, 32 * Gib, 0, null, 8 * Gib, null).Fractions().Vram);
        Assert.Null(new ResourceUsage(0, 0, 32 * Gib, 0, null, null, null).Fractions().Vram);
    }

    [Fact]
    public void Fractions_ClampsToTheWhole()
    {
        // more used than there is (a counter's rounding) is full, not over
        var full = new ResourceUsage(120, 40 * Gib, 32 * Gib, 100, 9 * Gib, 8 * Gib, 0).Fractions();
        Assert.Equal(1, full.Cpu);
        Assert.Equal(1, full.Ram);
        Assert.Equal(1, full.Gpu);
        Assert.Equal(1, full.Vram);
    }

    [Fact]
    public void History_KeepsTheNewestSamplesLast()
    {
        var history = new ResourceHistory();
        Assert.Empty(history.Samples());

        history.Add(0.1);
        history.Add(null);
        history.Add(0.3);
        history.Add(0.5);

        Assert.Equal(4, history.Count);
        Assert.Equal([0.1, null, 0.3, 0.5], history.Samples());
    }

    [Fact]
    public void History_DropsTheOldestSampleBeyondItsCapacity()
    {
        var history = new ResourceHistory();
        for (var i = 0; i < ResourceHistory.Capacity + 2; i++)
        {
            history.Add(i / 100.0);
        }

        var samples = history.Samples();
        Assert.Equal(ResourceHistory.Capacity, history.Count);
        Assert.Equal(ResourceHistory.Capacity, samples.Count);
        Assert.Equal(2 / 100.0, samples[0]); // the two oldest are gone
        Assert.Equal((ResourceHistory.Capacity + 1) / 100.0, samples[^1]); // the newest is last
    }

    [Theory]
    [InlineData(-0.5, 0)] // below nothing
    [InlineData(1.5, 1)] // above everything
    [InlineData(0.25, 0.25)] // as is
    public void History_ClampsASample(double fraction, double expected)
    {
        var history = new ResourceHistory();

        history.Add(fraction);

        Assert.Equal([expected], history.Samples());
    }

    [Fact]
    public void History_ClearsForANewRun()
    {
        var history = new ResourceHistory();
        history.Add(0.5);
        history.Add(null);

        history.Clear();

        Assert.Equal(0, history.Count);
        Assert.Empty(history.Samples());
        history.Add(0.75);
        Assert.Equal([0.75], history.Samples()); // starts over after the oldest
    }
}
