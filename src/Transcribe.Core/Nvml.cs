using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Transcribe.Core;

/// <summary>
/// The GPU temperature through NVIDIA's NVML (<c>nvml.dll</c>, installed
/// with the NVIDIA driver into System32): the hottest GPU of the machine.
/// <see langword="null"/> when there is no NVIDIA driver, no GPU reports a
/// temperature, or the library could not be loaded.
/// </summary>
public static class Nvml
{
    private const int GpuSensor = 0; // NVML_TEMPERATURE_GPU

    /// <summary>The temperature in °C, or <see langword="null"/>.</summary>
    [ExcludeFromCodeCoverage] // OS seam: the NVIDIA driver library
    public static double? Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            // loaded by name: it lives in System32 on a machine with an
            // NVIDIA driver and nowhere else
            if (NativeLibrary.Load("nvml.dll") == IntPtr.Zero)
            {
                return null;
            }

            if (nvmlInit() != 0)
            {
                return null;
            }

            try
            {
                double? hottest = null;
                for (uint index = 0; index < 16 && nvmlDeviceGetHandleByIndex(index, out var device) == 0; index++)
                {
                    if (nvmlDeviceGetTemperature(device, GpuSensor, out var celsius) == 0
                        && (hottest is not { } current || celsius > current))
                    {
                        hottest = celsius;
                    }
                }

                return hottest;
            }
            finally
            {
                _ = nvmlShutdown();
            }
        }
        catch (Exception)
        {
            return null; // no NVML on this host
        }
    }

    [DllImport("nvml.dll")]
    private static extern int nvmlInit();

    [DllImport("nvml.dll")]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetHandleByIndex(uint index, out IntPtr device);

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temperature);
}
