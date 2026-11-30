namespace Transcribe.Core;

/// <summary>
/// Runtime backend selection. The preference is NVIDIA CUDA &gt; Intel SYCL
/// (llama only - whisper.cpp has no SYCL build) &gt; Vulkan &gt; CPU. The two
/// tools do not all support every backend, so the selection is per tool
/// (see <see cref="PickForTool"/>); <see cref="Pick"/> keeps the
/// machine-wide choice for display and the shared defaults.
/// </summary>
public static class Backends
{
    /// <summary>All backend names, in preference order.</summary>
    public static readonly IReadOnlyList<string> All = ["cuda", "sycl", "vulkan", "cpu"];

    /// <summary>
    /// Picks the machine-wide backend. <paramref name="backendOverride"/> wins when
    /// given (must be one of <see cref="All"/>); otherwise an NVIDIA GPU means
    /// CUDA, a detected Vulkan runtime means Vulkan, and everything else is
    /// CPU (SYCL is tool-specific and never the machine-wide default).
    /// </summary>
    public static string Pick(SystemInfo system, string? backendOverride = null)
    {
        if (backendOverride is not null)
        {
            if (!All.Contains(backendOverride, StringComparer.Ordinal))
            {
                throw new ArgumentException(
                    $"unknown backend '{backendOverride}'; expected one of {string.Join(", ", All)}",
                    nameof(backendOverride));
            }

            return backendOverride;
        }

        if (system.HasGpu)
        {
            return "cuda";
        }

        return system.VulkanAvailable ? "vulkan" : "cpu";
    }

    /// <summary>
    /// Picks the backend for one tool. <paramref name="backendOverride"/> wins when
    /// given (must be one of <see cref="All"/>). Without one:
    /// <c>whisper</c> (whisper.cpp has no SYCL build) prefers an NVIDIA GPU
    /// (CUDA), then a Vulkan runtime, then the CPU; <c>llama</c> (llama.cpp)
    /// prefers an NVIDIA GPU (CUDA), then an Intel GPU (SYCL, the prebuilt
    /// binaries ship their oneAPI runtime), then Vulkan, then the CPU. An
    /// unknown tool name uses the llama rules.
    /// </summary>
    public static string PickForTool(SystemInfo system, string tool, string? backendOverride = null)
    {
        if (backendOverride is not null)
        {
            if (!All.Contains(backendOverride, StringComparer.Ordinal))
            {
                throw new ArgumentException(
                    $"unknown backend '{backendOverride}'; expected one of {string.Join(", ", All)}",
                    nameof(backendOverride));
            }

            return backendOverride;
        }

        if (system.HasGpu)
        {
            return "cuda";
        }

        if (tool is not "whisper" && system.HasIntelGpu)
        {
            return "sycl";
        }

        return system.VulkanAvailable ? "vulkan" : "cpu";
    }
}
