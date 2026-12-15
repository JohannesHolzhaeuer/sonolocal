using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Transcribe.Core;

/// <summary>
/// The raw values of one sample of the Windows GPU performance counters:
/// the utilization of every "GPU Engine" instance (a process on one engine;
/// the instance name ends in the engine type, see <see
/// cref="ResourceMonitor.EngineType"/>) and the memory every GPU adapter
/// holds, dedicated (its own) and shared (system RAM the GPU uses).
/// </summary>
public sealed record GpuCounterSamples(
    IReadOnlyList<(string Instance, double Percent)> Engines,
    IReadOnlyList<(string Adapter, double Bytes)> Dedicated,
    IReadOnlyList<(string Adapter, double Bytes)> Shared);

/// <summary>
/// The GPU usage of one sample: the utilization of the busiest engine type
/// (0-100), the dedicated GPU memory in use and the shared GPU memory in use
/// (bytes, summed over the adapters). <see langword="null"/> utilization when
/// no engine reported a value.
/// </summary>
public sealed record GpuCounters(double? BusyPercent, long DedicatedBytes, long SharedBytes);

/// <summary>
/// One sample of the machine's usage while a recording is processed: the CPU
/// and GPU utilization (percent), the RAM in use and its size, and the GPU
/// memory in use: the dedicated memory (<see cref="VramUsedBytes"/>) with the
/// capacity (<see cref="VramTotalBytes"/>) when a GPU has at least 1 GiB of
/// its own, and the shared GPU memory (<see cref="SharedGpuBytes"/>, system
/// RAM the GPU uses - where a model on a GPU without much dedicated memory
/// lives). A value is <see langword="null"/> when it could not be read: no
/// GPU, the CPU percentage before a second sample.
/// </summary>
public sealed record ResourceUsage(
    double? CpuPercent,
    long RamUsedBytes,
    long RamTotalBytes,
    double? GpuPercent,
    long? VramUsedBytes,
    long? VramTotalBytes,
    long? SharedGpuBytes,
    double? CpuTemperature = null,
    double? GpuTemperature = null)
{
    /// <summary>Below this a GPU's dedicated memory is a token amount (an integrated GPU); the shared memory is its real store.</summary>
    public const long MinDedicatedBytes = 1024L * 1024 * 1024;

    /// <summary>The two temperatures of the sample (for the thermal throttle).</summary>
    public Temperatures Temperatures => new(CpuTemperature, GpuTemperature);

    /// <summary>
    /// One line for the processing view, invariant formatting, e.g.
    /// "CPU 37 % (62 °C) · RAM 12.5 / 32.0 GB · GPU 68 % (55 °C) · VRAM 5.0 / 8.0 GB + 512 MB shared".
    /// A GPU without its own memory shows its shared memory instead ("VRAM
    /// 3.0 GB (shared)"); what could not be read is "—". A temperature that
    /// was read follows its utilization in parentheses.
    /// </summary>
    public string Describe() => $"CPU {Cpu()} · RAM {Ram()} · GPU {Gpu()} · {Vram()}";

    /// <summary>
    /// The usage as the fractions (0..1) of the usage bars in the processing
    /// view (<see cref="ResourceHistory"/>): CPU, RAM, GPU and GPU memory.
    /// The RAM fraction is the part of the RAM in use; the GPU memory
    /// fraction relates the dedicated memory to its capacity and, for a GPU
    /// without its own memory, the shared usage to the RAM. A value that
    /// could not be read is <see langword="null"/> (a gap in its bar).
    /// </summary>
    public (double? Cpu, double? Ram, double? Gpu, double? Vram) Fractions() =>
        (Fraction(CpuPercent), Ratio(RamUsedBytes, RamTotalBytes), Fraction(GpuPercent),
         VramTotalBytes is { } total ? Ratio(VramUsedBytes, total) : Ratio(SharedGpuBytes, RamTotalBytes));

    /// <summary>A percentage (0..100) as its fraction (0..1), or <see langword="null"/> when it was not read.</summary>
    private static double? Fraction(double? percent) =>
        percent is { } p ? Math.Clamp(p / 100, 0, 1) : null;

    /// <summary>An amount in use as its part of the total (0..1), or <see langword="null"/> when either is unknown.</summary>
    private static double? Ratio(double? used, long? total) =>
        used is { } u && total is { } t && t > 0 ? Math.Clamp(u / t, 0, 1) : null;

    /// <summary>The CPU utilization, "37 %" or "—" (not read).</summary>
    public string Cpu() => Percent(CpuPercent) + Degrees(CpuTemperature);

    /// <summary>The GPU utilization, "68 %" or "—" (not read).</summary>
    public string Gpu() => Percent(GpuPercent) + Degrees(GpuTemperature);

    /// <summary>A temperature that was read as " (62 °C)", or nothing.</summary>
    private static string Degrees(double? celsius) =>
        celsius is { } value ? $" ({Math.Round(value).ToString("0", CultureInfo.InvariantCulture)} °C)" : "";

    private static string Percent(double? value) =>
        value is { } v ? Math.Round(v).ToString("0", CultureInfo.InvariantCulture) + " %" : "—";

    /// <summary>The RAM in use: "12.5 / 32.0 GB", "12.5 GB" (size unknown) or "—".</summary>
    public string Ram()
    {
        if (RamUsedBytes <= 0 && RamTotalBytes <= 0)
        {
            return "—";
        }

        return RamTotalBytes > 0 ? $"{Size(RamUsedBytes)} / {Size(RamTotalBytes)}" : Size(RamUsedBytes);
    }

    /// <summary>
    /// The GPU memory in use: "VRAM 5.0 / 8.0 GB + 512 MB shared", "VRAM
    /// 3.0 GB (shared)" (a GPU without its own memory) or "VRAM —".
    /// </summary>
    public string Vram()
    {
        if (VramTotalBytes is { } total)
        {
            var shared = SharedGpuBytes is { } s && s > 0 ? $" + {Size(s)} shared" : "";
            return $"VRAM {Size(VramUsedBytes ?? 0)} / {Size(total)}{shared}";
        }

        // no dedicated memory worth speaking of: the shared memory is where
        // the GPU's data lives
        return SharedGpuBytes is { } sharedUsed && sharedUsed > 0
            ? $"VRAM {Size(sharedUsed)} (shared)"
            : $"VRAM {(VramUsedBytes is { } dedicated ? Size(dedicated) : "—")}";
    }

    /// <summary>A byte count as "12.5 GB" or "512 MB" (below 1 GiB), invariant.</summary>
    public static string Size(long bytes) =>
        bytes >= MinDedicatedBytes
            ? (bytes / (double)MinDedicatedBytes).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
            : (bytes / (double)(1024 * 1024)).ToString("0", CultureInfo.InvariantCulture) + " MB";
}

/// <summary>
/// The recent past of one usage value for a usage bar chart of the
/// processing view (the fractions of a <see cref="ResourceUsage"/>, see
/// <see cref="ResourceUsage.Fractions"/>): a ring of the last <see
/// cref="Capacity"/> samples, newest last. A sample is a fraction 0..1 (the
/// height of its bar); <see langword="null"/> is a value that could not be
/// read (a gap).
/// </summary>
public sealed class ResourceHistory
{
    /// <summary>How many samples a history keeps: two minutes at one sample every two seconds.</summary>
    public const int Capacity = 60;

    private readonly double?[] _samples = new double?[Capacity];
    private int _count;
    private int _next;

    /// <summary>How many samples the history holds (at most <see cref="Capacity"/>).</summary>
    public int Count => _count;

    /// <summary>Adds the newest sample: a fraction (clamped to 0..1) or <see langword="null"/> for a gap.</summary>
    public void Add(double? fraction)
    {
        _samples[_next] = fraction is { } f ? Math.Clamp(f, 0, 1) : null;
        _next = (_next + 1) % Capacity;
        _count = Math.Min(_count + 1, Capacity);
    }

    /// <summary>Forgets every sample (the next run starts with an empty chart).</summary>
    public void Clear()
    {
        Array.Clear(_samples);
        _count = 0;
        _next = 0;
    }

    /// <summary>
    /// The samples from the oldest to the newest, each a fraction 0..1 or
    /// <see langword="null"/> (a gap); fewer than <see cref="Capacity"/> while
    /// the history fills up.
    /// </summary>
    public IReadOnlyList<double?> Samples()
    {
        var result = new double?[_count];
        for (var i = 0; i < _count; i++)
        {
            result[i] = _samples[(_next - _count + i + Capacity) % Capacity];
        }

        return result;
    }
}

/// <summary>
/// Reads the machine's usage while a recording is processed (see <see
/// cref="ResourceUsage"/>): RAM and the CPU times from the OS, the GPU usage
/// from the Windows performance counters ("GPU Engine", "GPU Adapter Memory" -
/// available for every GPU on Windows 10 and later) and the GPU's dedicated
/// memory capacity from the display adapters' registry entries. The CPU
/// utilization is a rate, so it needs two samples: the first <see
/// cref="Read"/> leaves it <see langword="null"/>. Every probe has an
/// injectable seam (<see cref="ResourceMonitor.Seams"/>); a probe that fails
/// leaves its values <see langword="null"/>.
/// </summary>
public sealed class ResourceMonitor
{
    /// <summary>
    /// The injectable probes of a <see cref="ResourceMonitor"/>. Every
    /// property is optional: a <see langword="null"/> property falls back to
    /// the real OS probe.
    /// </summary>
    public sealed class Seams
    {
        /// <summary>The physical memory: total and available bytes.</summary>
        public Func<(ulong Total, ulong Available)>? Memory { get; init; }

        /// <summary>The system times in 100 ns units since the start: idle, kernel (which includes idle) and user.</summary>
        public Func<(long Idle, long Kernel, long User)>? SystemTimes { get; init; }

        /// <summary>The raw GPU counter values of a sample, or <see langword="null"/> when there is no GPU (or no counter).</summary>
        public Func<GpuCounterSamples?>? Gpu { get; init; }

        /// <summary>The largest dedicated memory capacity of the display adapters in bytes, <see langword="null"/> when unknown.</summary>
        public Func<long?>? DedicatedGpuMemory { get; init; }

        /// <summary>The CPU temperature in °C (the thermal zone of the processor), <see langword="null"/> when the machine has none.</summary>
        public Func<double?>? CpuTemperature { get; init; }

        /// <summary>The GPU temperature in °C (the vendor driver's sensor), <see langword="null"/> when the machine has none.</summary>
        public Func<double?>? GpuTemperature { get; init; }
    }

    private readonly Func<(ulong Total, ulong Available)> _memory;
    private readonly Func<(long Idle, long Kernel, long User)> _systemTimes;
    private readonly Func<GpuCounterSamples?> _gpu;
    private readonly Func<long?> _dedicatedGpuMemory;
    private readonly Func<double?> _cpuTemperature;
    private readonly Func<double?> _gpuTemperature;
    private (long Idle, long Total)? _previousTimes;

    public ResourceMonitor(Seams? seams = null)
    {
        seams ??= new Seams();
        _memory = seams.Memory ?? WindowsMemory;
        _systemTimes = seams.SystemTimes ?? WindowsSystemTimes;
        _gpu = seams.Gpu ?? GpuPerformanceCounters.Read;
        _dedicatedGpuMemory = seams.DedicatedGpuMemory ?? WindowsDedicatedGpuMemory;
        _cpuTemperature = seams.CpuTemperature ?? TemperatureProbe.ReadCpu;
        _gpuTemperature = seams.GpuTemperature ?? TemperatureProbe.ReadGpu;
    }

    /// <summary>
    /// The usage since the previous call. The CPU utilization is a rate over
    /// the time since the previous sample: the first call leaves it <see
    /// langword="null"/> (the GPU counters rate between their own samples).
    /// </summary>
    public ResourceUsage Read()
    {
        var (used, total) = ReadMemory();
        var cpu = ReadCpu();
        var gpu = ReadGpu();
        var temperatures = ReadTemperatures();
        return new ResourceUsage(
            cpu,
            used,
            total,
            gpu?.BusyPercent,
            gpu?.DedicatedBytes,
            gpu is null ? null : ReadDedicatedTotal(),
            gpu?.SharedBytes,
            temperatures.Cpu,
            temperatures.Gpu);
    }

    /// <summary>
    /// The two temperatures alone, in °C - the thermal throttle's own
    /// sampling between the usage samples reads no utilization rates. A
    /// sensor's value is <see langword="null"/> when it is missing or failed.
    /// </summary>
    public Temperatures ReadTemperatures() =>
        new(ReadTemperature(_cpuTemperature), ReadTemperature(_gpuTemperature));

    /// <summary>
    /// A temperature probe's value in °C, or <see langword="null"/> when it
    /// failed or reported an impossible value (a sensor that is not there).
    /// </summary>
    private static double? ReadTemperature(Func<double?> probe)
    {
        try
        {
            return probe() is { } celsius && celsius is >= 0 and <= 150 ? Math.Round(celsius, 1) : null;
        }
        catch (Exception)
        {
            return null; // unknown
        }
    }

    private (long Used, long Total) ReadMemory()
    {
        try
        {
            var (total, available) = _memory();
            return (Math.Max(0, (long)total - (long)available), (long)total);
        }
        catch (Exception)
        {
            return (0, 0); // unknown
        }
    }

    private double? ReadCpu()
    {
        try
        {
            var (idle, kernel, user) = _systemTimes();
            var total = kernel + user; // the kernel time includes the idle time
            var previous = _previousTimes;
            _previousTimes = (idle, total);
            if (previous is not { } p || total - p.Total <= 0)
            {
                return null; // a rate needs a second sample later than the first
            }

            var busy = 100.0 * (1 - (double)(idle - p.Idle) / (total - p.Total));
            return Math.Clamp(busy, 0, 100);
        }
        catch (Exception)
        {
            return null; // unknown
        }
    }

    private GpuCounters? ReadGpu()
    {
        try
        {
            return _gpu() is { } samples ? Aggregate(samples) : null;
        }
        catch (Exception)
        {
            return null; // unknown
        }
    }

    private long? ReadDedicatedTotal()
    {
        try
        {
            return _dedicatedGpuMemory() is { } bytes && bytes >= ResourceUsage.MinDedicatedBytes ? bytes : null;
        }
        catch (Exception)
        {
            return null; // unknown
        }
    }

    /// <summary>
    /// The GPU usage of a sample: the utilization of the busiest engine type
    /// (the per-process instances of one engine type sum up to that engine's
    /// utilization; the types are capped at 100) and the memory summed over
    /// the adapters. Instances without a value (NaN) are skipped.
    /// </summary>
    public static GpuCounters Aggregate(GpuCounterSamples samples)
    {
        var engines = samples.Engines
            .Where(e => double.IsFinite(e.Percent))
            .GroupBy(e => EngineType(e.Instance) ?? e.Instance)
            .Select(group => Math.Min(100, group.Sum(e => e.Percent)))
            .ToList();
        return new GpuCounters(
            engines.Count > 0 ? engines.Max() : null,
            (long)samples.Dedicated.Where(d => double.IsFinite(d.Bytes)).Sum(d => d.Bytes),
            (long)samples.Shared.Where(s => double.IsFinite(s.Bytes)).Sum(s => s.Bytes));
    }

    /// <summary>
    /// The engine type of a "GPU Engine" counter instance: the end of its
    /// name after "<c>engtype_</c>" ("<c>pid_1764_luid_..._eng_0_engtype_3d</c>"
    /// is "<c>3d</c>"), or <see langword="null"/> when the name has none.
    /// </summary>
    public static string? EngineType(string instance)
    {
        var index = instance.LastIndexOf("engtype_", StringComparison.Ordinal);
        return index >= 0 ? instance[(index + "engtype_".Length)..] : null;
    }

    // -- the OS probes ----------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [ExcludeFromCodeCoverage] // requires a Windows host
    private static (ulong Total, ulong Available) WindowsMemory()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        return (status.ullTotalPhys, status.ullAvailPhys);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;

        public long Ticks => ((long)High << 32) | Low;
    }

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [ExcludeFromCodeCoverage] // requires a Windows host
    private static (long Idle, long Kernel, long User) WindowsSystemTimes()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        return (idle.Ticks, kernel.Ticks, user.Ticks);
    }

    /// <summary>
    /// The registry key of the display adapter class; its subkeys (one per
    /// adapter) carry the adapter's name (<c>DriverDesc</c>) and its dedicated
    /// memory (<c>HardwareInformation.qwMemorySize</c>, bytes).
    /// </summary>
    public const string DisplayAdapterClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    [ExcludeFromCodeCoverage] // registry I/O
    private static long? WindowsDedicatedGpuMemory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null; // the registry is Windows-only: no dedicated memory is known elsewhere
        }

        using var adapters = Registry.LocalMachine.OpenSubKey(DisplayAdapterClassKey);
        if (adapters is null)
        {
            return null;
        }

        var largest = 0L;
        foreach (var name in adapters.GetSubKeyNames())
        {
            using var adapter = adapters.OpenSubKey(name);
            if (adapter?.GetValue("HardwareInformation.qwMemorySize") is long bytes && bytes > largest)
            {
                largest = bytes;
            }
        }

        return largest > 0 ? largest : null;
    }
}

/// <summary>
/// The Windows GPU performance counters ("GPU Engine" utilization, "GPU
/// Adapter Memory" dedicated and shared usage) through PDH, for every GPU
/// on Windows 10 and later. The utilization is a rate between two
/// collections: <see cref="Read"/> is called repeatedly (one shared query
/// per process); the first sample carries no valid utilization.
/// </summary>
public sealed class GpuPerformanceCounters
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const uint ErrorSuccess = 0;

    /// <summary>The utilization of every process on every GPU engine; the instance name ends in the engine type.</summary>
    public const string EngineCounter = @"\GPU Engine(*)\Utilization Percentage";

    /// <summary>The dedicated GPU memory every adapter holds, in bytes.</summary>
    public const string DedicatedCounter = @"\GPU Adapter Memory(*)\Dedicated Usage";

    /// <summary>The shared GPU memory (system RAM) every adapter holds, in bytes.</summary>
    public const string SharedCounter = @"\GPU Adapter Memory(*)\Shared Usage";

    // the process's one query (opened on first use; null when the machine has no GPU counters)
    private static readonly Lazy<GpuPerformanceCounters?> Shared = new(TryCreate);

    private IntPtr _query;
    private readonly IntPtr _engines;
    private readonly IntPtr _dedicated;
    private readonly IntPtr _shared;

    private GpuPerformanceCounters(IntPtr query, IntPtr engines, IntPtr dedicated, IntPtr shared)
    {
        _query = query;
        _engines = engines;
        _dedicated = dedicated;
        _shared = shared;
    }

    /// <summary>
    /// The GPU counters' current values, or <see langword="null"/> when this
    /// machine has no GPU counters (no GPU, or an older Windows) or the
    /// collection failed.
    /// </summary>
    [ExcludeFromCodeCoverage] // OS seam: the PDH library
    public static GpuCounterSamples? Read() => Shared.Value?.Sample();

    [ExcludeFromCodeCoverage] // OS seam: the PDH library
    private static GpuPerformanceCounters? TryCreate()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out var query) != ErrorSuccess)
            {
                return null;
            }

            if (PdhAddEnglishCounterW(query, EngineCounter, IntPtr.Zero, out var engines) != ErrorSuccess
                || PdhAddEnglishCounterW(query, DedicatedCounter, IntPtr.Zero, out var dedicated) != ErrorSuccess
                || PdhAddEnglishCounterW(query, SharedCounter, IntPtr.Zero, out var shared) != ErrorSuccess)
            {
                _ = PdhCloseQuery(query); // the handle is released whatever the close reports
                return null;
            }

            return new GpuPerformanceCounters(query, engines, dedicated, shared);
        }
        catch (Exception)
        {
            return null; // no PDH on this host
        }
    }

    /// <summary>
    /// Collects the counters and returns their values, or <see langword="null"/>
    /// when the collection failed (the counters vanished, e.g. after a
    /// driver change). The utilization instances carry no valid value in the
    /// first sample (it is a rate).
    /// </summary>
    [ExcludeFromCodeCoverage] // OS seam: the PDH library
    private GpuCounterSamples? Sample()
    {
        if (PdhCollectQueryData(_query) != ErrorSuccess)
        {
            return null;
        }

        return new GpuCounterSamples(
            Read(_engines).Select(e => (e.Name, e.Value)).ToList(),
            Read(_dedicated).Select(d => (d.Name, d.Value)).ToList(),
            Read(_shared).Select(s => (s.Name, s.Value)).ToList());
    }

    [ExcludeFromCodeCoverage] // OS seam: the PDH library
    private static List<(string Name, double Value)> Read(IntPtr counter)
    {
        // the instance values come as an array whose size PDH reports first
        var size = 0u;
        var count = 0u;
        var status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref size, ref count, IntPtr.Zero);
        if (status != PdhMoreData)
        {
            return [];
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref size, ref count, buffer) != ErrorSuccess)
            {
                return [];
            }

            var values = new List<(string Name, double Value)>((int)count);
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<CounterValueItem>(buffer + (i * Marshal.SizeOf<CounterValueItem>()));
                // a valid value (a rate before its second sample reports an invalid status)
                if (item.Value.Status is 0 or 1)
                {
                    values.Add((Marshal.PtrToStringUni(item.Name) ?? "", item.Value.Double));
                }
            }

            return values;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // PDH_FMT_COUNTERVALUE_ITEM_W: the instance name and its formatted value
    // (a status word and the value union, read as the double member)
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue
    {
        public uint Status;
        public double Double;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValueItem
    {
        public IntPtr Name;
        public CounterValue Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string counterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
