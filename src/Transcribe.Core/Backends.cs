namespace Transcribe.Core;

/// <summary>Runtime backend selection (NVIDIA CUDA &gt; Vulkan &gt; CPU).</summary>
public static class Backends
{
    /// <summary>All backend names, in preference order.</summary>
    public static readonly IReadOnlyList<string> All = ["cuda", "vulkan", "cpu"];

    /// <summary>
    /// Picks the backend to build/download. <paramref name="override_"/> wins when given
    /// (must be one of <see cref="All"/>); otherwise an NVIDIA GPU means CUDA, a detected
    /// Vulkan runtime means Vulkan, and everything else is CPU.
    /// </summary>
    public static string Pick(SystemInfo system, string? override_ = null)
    {
        if (override_ is not null)
        {
            if (!All.Contains(override_, StringComparer.Ordinal))
            {
                throw new ArgumentException(
                    $"unknown backend '{override_}'; expected one of {string.Join(", ", All)}",
                    nameof(override_));
            }

            return override_;
        }

        if (system.HasGpu)
        {
            return "cuda";
        }

        return system.VulkanAvailable ? "vulkan" : "cpu";
    }
}
