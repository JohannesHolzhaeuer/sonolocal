using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Transcribe.Core;

/// <summary>
/// The GPU temperature through AMD's ADLX (<c>amdadlx64.dll</c>, installed
/// with a current AMD driver into System32): the hottest AMD graphics
/// device that reports a temperature - unlike the older <see
/// cref="Adl"/>, ADLX also reports the temperature of integrated
/// graphics devices (AMD APUs). <see langword="null"/> when there is no
/// such driver, no device reports a temperature, or the library could not
/// be loaded.
/// </summary>
/// <remarks>
/// ADLX's interfaces are called through their call tables, whose early
/// slots are the same in every SDK version (1.0 to 2.0: new methods are
/// appended). The connection to the driver is made on the first reading
/// and kept for the life of the process; when a call fails, it is released
/// and made again by the next reading (the driver may have been updated or
/// reset in between). Readings are serialized: ADLX is initialized once
/// per process. Every probe is an OS seam.
/// </remarks>
[ExcludeFromCodeCoverage] // OS seam: the AMD driver library
public static class Adlx
{
    /// <summary>The SDK version the calls follow (1.0): every runtime accepts a caller built against an older SDK.</summary>
    private const ulong SdkVersion = 1UL << 48;

    private const int Ok = 0;

    /// <summary>At most this many graphics devices are asked (a corrupted count must not loop forever).</summary>
    private const uint MaxDevices = 16;

    // the call table slots, counted from the interface's first method
    private const int SystemGetGPUs = 1;
    private const int SystemGetPerformanceMonitoringServices = 9;
    private const int ListSize = 3;
    private const int ListBegin = 5;
    private const int ListAt = 11; // the GPU list's own At, after the generic one
    private const int ServicesGetCurrentGPUMetrics = 18;
    private const int MetricsGPUTemperature = 7;
    private const int InterfaceRelease = 1;

    private static readonly object Gate = new();
    private static IntPtr _library;
    private static IntPtr _system;
    private static IntPtr _services;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxInitialize(ulong version, out IntPtr system);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxTerminate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetGPUs(IntPtr system, out IntPtr list);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetServices(IntPtr system, out IntPtr services);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint Size(IntPtr list);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint Begin(IntPtr list);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int At(IntPtr list, uint location, out IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Metrics(IntPtr services, IntPtr device, out IntPtr metrics);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Temperature(IntPtr metrics, out double celsius);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReleaseFn(IntPtr obj);

    /// <summary>The temperature in °C, or <see langword="null"/>.</summary>
    public static double? Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        lock (Gate)
        {
            try
            {
                if (_system == IntPtr.Zero && !Connect())
                {
                    return null;
                }

                return Hottest();
            }
            catch (Exception)
            {
                Disconnect(); // a broken connection is made again by the next reading
                return null;
            }
        }
    }

    /// <summary>Initializes ADLX and gets its performance monitoring services; <see langword="false"/> when that failed (ADLX is released then).</summary>
    private static bool Connect()
    {
        // loaded by name: it lives in System32 on a machine with a current
        // AMD driver and nowhere else
        if (NativeLibrary.TryLoad("amdadlx64.dll", out _library)
            && NativeLibrary.TryGetExport(_library, "ADLXInitialize", out var initialize)
            && NativeLibrary.TryGetExport(_library, "ADLXTerminate", out var terminate)
            && Marshal.GetDelegateForFunctionPointer<AdlxInitialize>(initialize)(SdkVersion, out _system) == Ok
            && Slot<GetServices>(_system, SystemGetPerformanceMonitoringServices)(_system, out _services) == Ok)
        {
            return true;
        }

        Disconnect();
        return false;
    }

    /// <summary>The hottest temperature the AMD graphics devices report now, or <see langword="null"/> when none does.</summary>
    private static double? Hottest()
    {
        if (Slot<GetGPUs>(_system, SystemGetGPUs)(_system, out var list) != Ok || list == IntPtr.Zero)
        {
            Disconnect(); // the driver no longer answers: connect again on the next reading
            return null;
        }

        double? hottest = null;
        var size = Math.Min(Slot<Size>(list, ListSize)(list), MaxDevices);
        var begin = Slot<Begin>(list, ListBegin)(list);
        for (uint i = 0; i < size; i++)
        {
            if (Slot<At>(list, ListAt)(list, begin + i, out var device) != Ok || device == IntPtr.Zero)
            {
                continue;
            }

            if (Slot<Metrics>(_services, ServicesGetCurrentGPUMetrics)(_services, device, out var metrics) == Ok
                && metrics != IntPtr.Zero)
            {
                if (Slot<Temperature>(metrics, MetricsGPUTemperature)(metrics, out var celsius) == Ok
                    && celsius is > 0 and <= 150
                    && (hottest is not { } current || celsius > current))
                {
                    hottest = celsius;
                }

                Release(metrics);
            }

            Release(device);
        }

        Release(list);
        return hottest;
    }

    /// <summary>Releases everything obtained from ADLX and terminates it (what was not obtained is skipped).</summary>
    private static void Disconnect()
    {
        var library = _library;
        var system = _system;
        var services = _services;
        _library = IntPtr.Zero;
        _system = IntPtr.Zero;
        _services = IntPtr.Zero;

        if (services != IntPtr.Zero)
        {
            Release(services);
        }

        if (system != IntPtr.Zero
            && NativeLibrary.TryGetExport(library, "ADLXTerminate", out var terminate))
        {
            _ = Marshal.GetDelegateForFunctionPointer<AdlxTerminate>(terminate)();
        }
    }

    /// <summary>The method at <paramref name="slot"/> of the call table of the interface <paramref name="obj"/>.</summary>
    private static T Slot<T>(IntPtr obj, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));

    private static void Release(IntPtr obj) => _ = Slot<ReleaseFn>(obj, InterfaceRelease)(obj);
}
