using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Transcribe.Core;

/// <summary>
/// The tool process that runs now, for the <see cref="ThermalThrottle"/>:
/// the process runner (<see cref="ProcessRunner.Run"/>) announces every
/// process it starts and when it ends. Static: the runners are stateless
/// delegates shared by every caller.
/// </summary>
public static class ProcessControl
{
    /// <summary>Called with the process right after it started (before its output is read); <see langword="null"/> = nobody listens.</summary>
    public static Action<Process>? Started { get; set; }

    /// <summary>Called when the announced process ended (or was killed); <see langword="null"/> = nobody listens.</summary>
    public static Action? Exited { get; set; }

    /// <summary>
    /// Pauses (<paramref name="paused"/> = <see langword="true"/>) or resumes
    /// the process by suspending or resuming its threads (the tool keeps
    /// its state and continues where it stopped). A failure is ignored: the
    /// process may have ended between the announcement and the call.
    /// </summary>
    [ExcludeFromCodeCoverage] // OS seam: the NT process functions
    public static void SetPaused(Process process, bool paused)
    {
        try
        {
            _ = paused
                ? NtSuspendProcess(process.Handle)
                : NtResumeProcess(process.Handle);
        }
        catch (Exception)
        {
            // the process ended (or its handle is gone): nothing to pause or resume
        }
    }

    [DllImport("ntdll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll")]
    private static extern int NtResumeProcess(IntPtr processHandle);
}

/// <summary>
/// The temperature sensors of the machine, in °C (<see cref="Temperatures"/>):
/// the CPU's from the ACPI thermal zones (the "Thermal Zone Information"
/// performance counters of Windows, readable without administrator rights
/// where the firmware exposes them), the GPU's from the vendor driver's
/// library (NVIDIA's NVML or AMD's ADLX and ADL, all shipped with the
/// driver and read without administrator rights) or, without one, from the
/// thermal zone of the graphics device. A sensor that is missing or
/// unreadable yields <see langword="null"/>. Every probe is an OS seam.
/// </summary>
public static class TemperatureProbe
{
    /// <summary>
    /// The temperature of the thermal zone of the processor, or <see
    /// langword="null"/> when the machine exposes none (or does not let the
    /// app read it): the hottest zone whose name says it is the CPU's.
    /// </summary>
    [ExcludeFromCodeCoverage] // OS seam: the PDH library
    public static double? ReadCpu() => Read(ThermalZoneCounters.Cpu);

    /// <summary>
    /// The temperature of the graphics device from its driver's library
    /// (NVIDIA, then AMD's ADLX and its older ADL), or from its thermal
    /// zone when the driver exposes none: <see langword="null"/> when
    /// nothing is readable.
    /// </summary>
    [ExcludeFromCodeCoverage] // OS seams: the vendor libraries and the PDH library
    public static double? ReadGpu() => Nvml.Read() ?? Adlx.Read() ?? Adl.Read() ?? Read(ThermalZoneCounters.Gpu);

    private static double? Read(Func<IReadOnlyList<(string Zone, double Celsius)>?, double?> pick) =>
        pick(ThermalZoneCounters.Read());
}

/// <summary>
/// The ACPI thermal zones through PDH ("Thermal Zone Information" - the
/// "High Precision Temperature" counter of every zone, in tenths of
/// Kelvin): one query per process, opened on first use (<see
/// cref="Read"/> returns <see langword="null"/> when the machine has no
/// such counters). A zone's name is its ACPI path, e.g. "<c>\_TZ.CPUZ</c>";
/// which zone belongs to which device is up to the firmware, so the names
/// are matched by what they say (<see cref="Cpu"/>, <see cref="Gpu"/>).
/// </summary>
public static class ThermalZoneCounters
{
    /// <summary>The English counter path of the zones' temperatures (in tenths of Kelvin).</summary>
    public const string Counter = @"\Thermal Zone Information(*)\High Precision Temperature";

    /// <summary>
    /// The CPU's temperature from the zones: the hottest zone whose name
    /// marks it as the processor's ("CPU" in the ACPI path); <see
    /// langword="null"/> when there is none.
    /// </summary>
    public static double? Cpu(IReadOnlyList<(string Zone, double Celsius)>? zones) => Pick(zones, "CPU");

    /// <summary>
    /// The graphics device's temperature from the zones: the hottest zone
    /// whose name marks it as the graphics device's ("GFX" or "GPU" in the
    /// ACPI path); <see langword="null"/> when there is none.
    /// </summary>
    public static double? Gpu(IReadOnlyList<(string Zone, double Celsius)>? zones) =>
        Pick(zones, "GFX") ?? Pick(zones, "GPU");

    private static double? Pick(IReadOnlyList<(string Zone, double Celsius)>? zones, string marker)
    {
        if (zones is null)
        {
            return null;
        }

        double? hottest = null;
        foreach (var (zone, celsius) in zones)
        {
            if (zone.Contains(marker, StringComparison.OrdinalIgnoreCase)
                && (hottest is not { } current || celsius > current))
            {
                hottest = celsius;
            }
        }

        return hottest;
    }

    /// <summary>
    /// The zones and their temperatures (°C), or <see langword="null"/> when
    /// the machine has no thermal zone counters (or the collection failed).
    /// </summary>
    [ExcludeFromCodeCoverage] // OS seam: the PDH library
    public static IReadOnlyList<(string Zone, double Celsius)>? Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        IntPtr query = IntPtr.Zero;
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0
                || PdhAddEnglishCounterW(query, Counter, IntPtr.Zero, out var counter) != 0)
            {
                return null;
            }

            // the first collection primes the counters, the second reads them
            if (PdhCollectQueryData(query) != 0 || PdhCollectQueryData(query) != 0)
            {
                return null;
            }

            var size = 0u;
            var count = 0u;
            if (PdhGetFormattedCounterArrayW(counter, 0x200, ref size, ref count, IntPtr.Zero) != PdhMoreData)
            {
                return null;
            }

            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(counter, 0x200, ref size, ref count, buffer) != 0)
                {
                    return null;
                }

                var zones = new List<(string, double)>();
                for (var i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<CounterValueItem>(buffer + (i * Marshal.SizeOf<CounterValueItem>()));
                    // a valid value (status 0), tenths of Kelvin to °C
                    if (item.Value.Status == 0)
                    {
                        zones.Add((Marshal.PtrToStringUni(item.Name) ?? "", item.Value.Double / 10.0 - 273.15));
                    }
                }

                return zones;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (query != IntPtr.Zero)
            {
                _ = PdhCloseQuery(query);
            }
        }
    }

    // the layout of PDH_FMT_COUNTERVALUE_ITEM_W (the GPU counters read it too)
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

    private const uint PdhMoreData = 0x800007D2;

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
