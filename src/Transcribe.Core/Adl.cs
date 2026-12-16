using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Transcribe.Core;

/// <summary>
/// The GPU temperature through AMD's ADL (<c>atiadlxx.dll</c>, installed
/// with the AMD driver into System32): the hottest present AMD adapter
/// that reports a temperature (integrated AMD graphics devices often have
/// no thermal sensor here - ADLX, tried first, reports them). <see
/// langword="null"/> when there is no AMD driver, no adapter reports a
/// temperature, or the library could not be loaded.
/// </summary>
public static class Adl
{
    private const int Ok = 0;

    // ADL AdapterInfo (ADL SDK): int Size, int AdapterIndex, char UDID[256],
    // int Bus, int Device, int Function, int VendorId, char AdapterName[256],
    // char DisplayName[256], int Present, int Exist, char DriverPath[256],
    // char DriverPathExt[256], char PNPString[256], int OSDisplayIndex.
    // Only the adapter index (offset 4) is read; the size is the structure's.
    private const int MaxPath = 256;
    private const int AdapterInfoSize = 10 * sizeof(int) + 6 * MaxPath;
    private const int AdapterIndexOffset = sizeof(int);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AdlMalloc(int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlTemperature
    {
        public int Size;
        public int Temperature;
    }

    /// <summary>The temperature in °C, or <see langword="null"/>.</summary>
    [ExcludeFromCodeCoverage] // OS seam: the AMD driver library
    public static double? Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        IntPtr context = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            // loaded by name: it lives in System32 on a machine with an AMD
            // driver and nowhere else
            if (NativeLibrary.Load("atiadlxx.dll") == IntPtr.Zero
                || ADL2_Main_Control_Create(Malloc, 1, out context) != Ok)
            {
                return null;
            }

            if (ADL2_Adapter_NumberOfAdapters_Get(context, out var count) != Ok || count <= 0 || count > 64)
            {
                return null;
            }

            var size = count * AdapterInfoSize;
            buffer = Marshal.AllocHGlobal(size);
            Marshal.Copy(new byte[size], 0, buffer, size);
            if (ADL2_Adapter_AdapterInfo_Get(context, buffer, size) != Ok)
            {
                return null;
            }

            double? hottest = null;
            for (var i = 0; i < count; i++)
            {
                var adapterIndex = Marshal.ReadInt32(buffer, (i * AdapterInfoSize) + AdapterIndexOffset);
                var temperature = new AdlTemperature { Size = Marshal.SizeOf<AdlTemperature>() };
                // the thermal controller's temperature is in millidegrees
                if (ADL2_Overdrive5_Temperature_Get(context, adapterIndex, 0, ref temperature) == Ok && temperature.Temperature > 0)
                {
                    var celsius = temperature.Temperature / 1000.0;
                    if (hottest is not { } current || celsius > current)
                    {
                        hottest = celsius;
                    }
                }
            }

            return hottest;
        }
        catch (Exception)
        {
            return null; // no ADL on this host
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }

            if (context != IntPtr.Zero)
            {
                _ = ADL2_Main_Control_Destroy(context);
            }
        }
    }

    [ExcludeFromCodeCoverage] // called by the ADL library only
    private static IntPtr Malloc(int size) => Marshal.AllocHGlobal(size);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Main_Control_Create(AdlMalloc callback, int enumConnectedAdapters, out IntPtr context);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Main_Control_Destroy(IntPtr context);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int count);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr context, IntPtr info, int size);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Overdrive5_Temperature_Get(IntPtr context, int adapterIndex, int thermalControllerIndex, ref AdlTemperature temperature);
}
