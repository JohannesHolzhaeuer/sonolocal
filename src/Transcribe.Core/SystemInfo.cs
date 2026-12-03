using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Transcribe.Core;

/// <summary>A GPU detected via <c>nvidia-smi</c> (the only reliable cross-OS probe).</summary>
/// <param name="Name">GPU model name.</param>
/// <param name="VramBytes">VRAM in bytes, or <see langword="null"/> when unknown.</param>
/// <param name="DriverVersion">NVIDIA driver version, or <see langword="null"/>.</param>
public sealed record Gpu(string Name, long? VramBytes = null, string? DriverVersion = null);

/// <summary>Facts about the host machine, collected by <see cref="SystemDetector.Detect"/>.</summary>
/// <param name="OsName">"windows" | "linux" | "darwin" (or the raw OS name).</param>
/// <param name="Arch">"x86_64" | "aarch64" (normalized) or the raw machine string.</param>
/// <param name="CpuCount">Logical processor count.</param>
/// <param name="TotalRamBytes">Total physical memory in bytes (0 when unknown).</param>
/// <param name="Gpus">Detected NVIDIA GPUs.</param>
/// <param name="VulkanAvailable">Best-effort Vulkan runtime detection.</param>
/// <param name="IntelGpu">
/// Name of a detected Intel GPU (integrated or discrete), or <see langword="null"/> when none
/// (the Intel runtime - llama.cpp SYCL - is only relevant with one).
/// </param>
/// <param name="AmdGpu">Name of a detected AMD/Radeon GPU, or <see langword="null"/> when none.</param>
public sealed record SystemInfo(
    string OsName,
    string Arch,
    int CpuCount,
    long TotalRamBytes,
    IReadOnlyList<Gpu> Gpus,
    bool VulkanAvailable = false,
    string? IntelGpu = null,
    string? AmdGpu = null)
{
    /// <summary>Total RAM in GiB.</summary>
    public double RamGb => TotalRamBytes / 1024d / 1024 / 1024;

    /// <summary>True when at least one NVIDIA GPU was detected.</summary>
    public bool HasGpu => Gpus.Count > 0;

    /// <summary>True when an Intel GPU (integrated or discrete) was detected.</summary>
    public bool HasIntelGpu => IntelGpu is not null;

    /// <summary>True when an AMD/Radeon GPU was detected.</summary>
    public bool HasAmdGpu => AmdGpu is not null;

    /// <summary>Human-readable summary (one fact per line, invariant number formatting).</summary>
    public string Describe()
    {
        var inv = CultureInfo.InvariantCulture;
        var lines = new List<string>
        {
            $"OS:          {OsName} ({Arch}, {CpuCount} CPUs)",
            $"RAM:         {RamGb.ToString("0.0", inv)} GiB",
        };
        foreach (var gpu in Gpus)
        {
            var vram = gpu.VramBytes is null ? "" : $", {(gpu.VramBytes.Value / 1024d / 1024 / 1024).ToString("0.0", inv)} GiB VRAM";
            var driver = string.IsNullOrEmpty(gpu.DriverVersion) ? "?" : gpu.DriverVersion;
            lines.Add($"GPU:         {gpu.Name}{vram} (NVIDIA, driver {driver})");
        }
        if (IntelGpu is not null)
        {
            lines.Add($"GPU:         {IntelGpu} (Intel)");
        }
        if (AmdGpu is not null)
        {
            lines.Add($"GPU:         {AmdGpu} (AMD)");
        }
        lines.Add($"Vulkan:      {(VulkanAvailable ? "available" : "not detected")}");
        return string.Join('\n', lines);
    }
}

/// <summary>
/// Host system detection. Collects the facts needed to (a) pick a runtime backend
/// (CUDA / Vulkan / CPU), (b) select the right prebuilt binaries, and (c) recommend
/// models that fit the machine. Everything external runs through an injectable
/// <see cref="Runner"/> so the detection logic is unit-testable without any GPU.
/// </summary>
public static class SystemDetector
{
    /// <summary>
    /// <c>cmd -&gt; (returncode, stdout+stderr)</c>; failures (missing binary, timeout)
    /// yield (1, ""). <paramref name="environment"/> holds environment variables to set
    /// for the process (e.g. a PATH pointing at a self-provisioned build toolchain);
    /// <see langword="null"/> keeps the inherited environment. <paramref name="timeoutMs"/>
    /// bounds how long the process may run: detection commands use the default 30 s,
    /// while source builds pass a generous limit.
    /// </summary>
    public delegate (int ReturnCode, string Stdout) Runner(
        string[] command, IDictionary<string, string>? environment, int timeoutMs = 30_000);

    public const string NvmlQuery = "--query-gpu=name,memory.total,driver_version";
    public const string NvmlFormat = "--format=csv,noheader,nounits";

    private static readonly Dictionary<string, string> ArchAliases = new()
    {
        ["amd64"] = "x86_64",
        ["x64"] = "x86_64",
        ["i386"] = "x86_64",
        ["i686"] = "x86_64",
        ["arm64"] = "aarch64",
        ["aarch64"] = "aarch64",
    };

    /// <summary>Runs a command, capturing stdout+stderr; failures yield (1, "").</summary>
    [ExcludeFromCodeCoverage] // process I/O seam; the logic is tested via injected runners
    public static (int, string) DefaultRunner(
        string[] command, IDictionary<string, string>? environment, int timeoutMs = 30_000)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = command[0],
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            foreach (var argument in command[1..])
            {
                process.StartInfo.ArgumentList.Add(argument);
            }

            if (environment is not null)
            {
                foreach (var (key, value) in environment)
                {
                    process.StartInfo.Environment[key] = value;
                }
            }

            process.Start();
            // read both streams on side threads: reading them sequentially can
            // deadlock once a pipe buffer fills up
            var stdout = string.Empty;
            var stderr = string.Empty;
            var stdoutReader = new Thread(() => stdout = process.StandardOutput.ReadToEnd())
            {
                IsBackground = true, // ends once the process closes its streams
            };
            var stderrReader = new Thread(() => stderr = process.StandardError.ReadToEnd())
            {
                IsBackground = true, // ends once the process closes its streams
            };
            stdoutReader.Start();
            stderrReader.Start();

            // wait for the process FIRST: joining the readers before this would
            // block until the process closes its pipes (i.e. until it exits), so
            // the timeout would never fire for a hung tool.
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // the process already exited between the wait and the kill
                }

                // grandchildren can keep the pipes open, so the joins are bounded
                stdoutReader.Join(TimeSpan.FromSeconds(5));
                stderrReader.Join(TimeSpan.FromSeconds(5));
                return (1, string.Empty);
            }

            // flush the redirected streams now that the process has exited
            process.WaitForExit();
            stdoutReader.Join(TimeSpan.FromSeconds(5));
            stderrReader.Join(TimeSpan.FromSeconds(5));
            var output = stderr.Length > 0 ? $"{stdout}{Environment.NewLine}{stderr}" : stdout;
            return (process.ExitCode, output);
        }
        catch (Exception)
        {
            return (1, string.Empty);
        }
    }

    /// <summary>Maps runtime architecture strings to the normalized tags used everywhere.</summary>
    public static string NormalizeArch(string machine) =>
        ArchAliases.TryGetValue(machine.ToLowerInvariant(), out var tag) ? tag : machine.ToLowerInvariant();

    /// <summary>Parses <c>nvidia-smi --query-gpu=... --format=csv,noheader,nounits</c> output.</summary>
    public static IReadOnlyList<Gpu> ParseNvidiaSmi(string stdout)
    {
        var gpus = new List<Gpu>();
        foreach (var line in stdout.Split('\n'))
        {
            var parts = line.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length < 2 || parts[0].Length == 0)
            {
                continue;
            }

            long? vram = null;
            if (long.TryParse(parts[1], out var mib))
            {
                vram = mib * 1024L * 1024; // MiB -> bytes
            }

            var driver = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null;
            gpus.Add(new Gpu(parts[0], vram, driver));
        }

        return gpus;
    }

    /// <summary>Detects NVIDIA GPUs via <c>nvidia-smi</c>; empty when not available.</summary>
    public static IReadOnlyList<Gpu> DetectGpus(Runner runner)
    {
        var (rc, output) = runner(new[] { "nvidia-smi", NvmlQuery, NvmlFormat }, null);
        return rc == 0 ? ParseNvidiaSmi(output) : [];
    }

    /// <summary>Best-effort Vulkan detection via <c>vulkaninfo --summary</c> (vulkan-tools).</summary>
    public static bool DetectVulkan(Runner runner)
    {
        var (rc, output) = runner(["vulkaninfo", "--summary"], null);
        return rc == 0 && output.Contains("deviceName", StringComparison.Ordinal);
    }

    /// <summary>
    /// Command that lists the installed video adapters (one name per line);
    /// <c>Win32_VideoController</c> is the stable cross-Windows-versions WMI
    /// class (<c>wmic</c> itself is deprecated and removed in newer builds).
    /// </summary>
    public static readonly string[] VideoControllerCommand =
    [
        "powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
        "Get-CimInstance -ClassName Win32_VideoController | Select-Object -ExpandProperty Name",
    ];

    /// <summary>
    /// The name of an Intel GPU from the video-adapter list (one name per line),
    /// or <see langword="null"/> when the list carries no Intel adapter. NVIDIA
    /// and AMD adapters are not Intel; a machine with both an NVIDIA and an
    /// Intel GPU reports the Intel one (the NVIDIA one is found via
    /// <see cref="DetectGpus"/>).
    /// </summary>
    public static string? ParseVideoControllers(string stdout)
    {
        foreach (var line in stdout.Split('\n'))
        {
            var name = line.Trim();
            if (name.Length > 0 && name.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>Reads the video-adapter list, or <see langword="null"/> when the probe fails.</summary>
    public static string? DetectVideoControllers(Runner runner)
    {
        var (rc, output) = runner(VideoControllerCommand, null);
        return rc == 0 ? output : null;
    }

    /// <summary>Detects an Intel GPU via the video-adapter list; <see langword="null"/> when none.</summary>
    public static string? DetectIntelGpu(Runner runner) =>
        ParseVideoControllers(DetectVideoControllers(runner) ?? "");

    /// <summary>The name of an AMD/Radeon GPU from the video-adapter list, or <see langword="null"/> when none.</summary>
    public static string? ParseAmdGpu(string stdout)
    {
        foreach (var line in stdout.Split('\n'))
        {
            var name = line.Trim();
            if (name.Length > 0
                && (name.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase)))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>Detects an AMD/Radeon GPU via the video-adapter list; <see langword="null"/> when none.</summary>
    public static string? DetectAmdGpu(Runner runner) =>
        ParseAmdGpu(DetectVideoControllers(runner) ?? "");

    /// <summary>Best-effort total system RAM in bytes; 0 when it cannot be determined.
    /// The OS probes are thin seams; the Linux parsing lives in the testable <see cref="ParseMeminfo"/>.</summary>
    [ExcludeFromCodeCoverage] // OS-specific memory probes (one branch per host OS)
    public static long TotalRamBytes()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsTotalRam();
            }

            if (OperatingSystem.IsLinux())
            {
                return ParseMeminfo(File.ReadAllText("/proc/meminfo"));
            }

            if (OperatingSystem.IsMacOS())
            {
                var (rc, output) = DefaultRunner(["sysctl", "-n", "hw.memsize"], null);
                if (rc == 0 && long.TryParse(output.Trim(), out var bytes))
                {
                    return bytes;
                }
            }
        }
        catch (Exception)
        {
            // fall through: RAM unknown
        }

        return 0;
    }

    /// <summary>Total RAM in bytes from a <c>/proc/meminfo</c>-style text (Linux).</summary>
    public static long ParseMeminfo(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length >= 2 && long.TryParse(fields[1], out var kB))
                {
                    return kB * 1024; // kB -> bytes
                }
            }
        }

        return 0;
    }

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
    private static long WindowsTotalRam()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (long)status.ullTotalPhys : 0;
    }

    /// <summary>Collects a <see cref="SystemInfo"/> for the host. Individual facts can be
    /// overridden (mainly for tests); defaults come from OS probes. The video-adapter
    /// probe runs on Windows only (its WMI class is Windows-specific).</summary>
    public static SystemInfo Detect(
        Runner? runner = null,
        long? ramBytes = null,
        string? osName = null,
        string? arch = null,
        int? cpuCount = null,
        string? intelGpu = null,
        string? amdGpu = null)
    {
        runner ??= DefaultRunner;
        var os = osName ?? DefaultOsName();
        var videoControllers = os == "windows" ? DetectVideoControllers(runner) : null;
        return new SystemInfo(
            OsName: os,
            Arch: NormalizeArch(arch ?? RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()),
            CpuCount: cpuCount ?? Environment.ProcessorCount,
            TotalRamBytes: ramBytes ?? TotalRamBytes(),
            Gpus: DetectGpus(runner),
            VulkanAvailable: DetectVulkan(runner),
            IntelGpu: intelGpu ?? ParseVideoControllers(videoControllers ?? ""),
            AmdGpu: amdGpu ?? ParseAmdGpu(videoControllers ?? ""));
    }

    [ExcludeFromCodeCoverage] // host-OS dependent; the non-Windows branches are unreachable on a Windows host
    private static string DefaultOsName() =>
        OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsLinux() ? "linux"
        : OperatingSystem.IsMacOS() ? "darwin"
        : Environment.OSVersion.Platform.ToString().ToLowerInvariant();
}
