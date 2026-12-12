using System.Globalization;

namespace Transcribe.Core;

/// <summary>Model-specific llama.cpp runtime requirements and command-line options.</summary>
public static class LlamaRuntime
{
    /// <summary>The first llama.cpp build with the Qwen4 model graph.</summary>
    public const string MinimumQwen4Build = "b12969";

    /// <summary>Whether <paramref name="model"/> needs the Qwen4 invocation.</summary>
    public static bool IsQwen4(ModelInfo? model) => model?.RuntimeProfile == "qwen4";

    /// <summary>
    /// Whether an installed llama.cpp version tag supports Qwen4. Build tags
    /// start at b12969; the first semantic-versioned release with support is v1.1.1.
    /// Unknown tags are rejected deliberately instead of failing later while loading.
    /// </summary>
    public static bool SupportsQwen4(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        var tag = version.Trim();
        if (tag.StartsWith("src-", StringComparison.OrdinalIgnoreCase))
        {
            tag = tag[4..];
        }

        if (tag.Length > 1 && tag[0] is 'b' or 'B'
            && long.TryParse(tag.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var build))
        {
            return build >= 12969;
        }

        if (tag.Length > 1 && tag[0] is 'v' or 'V')
        {
            tag = tag[1..];
        }

        return Version.TryParse(tag, out var semantic) && semantic >= new Version(1, 1, 1);
    }

    /// <summary>
    /// Whether a failed llama process reported that its GPU could not allocate
    /// memory. Such a run can be retried safely with zero GPU layers; unrelated
    /// model or prompt errors must not trigger a second inference attempt.
    /// </summary>
    public static bool IsGpuMemoryFailure(string output)
    {
        if (output.Contains("outofdevicememory", StringComparison.OrdinalIgnoreCase)
            || output.Contains("cuda_error_out_of_memory", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var reportsAllocationFailure = output.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase)
            || output.Contains("unable to allocate", StringComparison.OrdinalIgnoreCase)
            || output.Contains("out of memory", StringComparison.OrdinalIgnoreCase);
        var reportsGpuOutput = output.Contains("vulkan", StringComparison.OrdinalIgnoreCase)
            || output.Contains("cuda", StringComparison.OrdinalIgnoreCase)
            || output.Contains("ggml_backend", StringComparison.OrdinalIgnoreCase);
        return reportsAllocationFailure && reportsGpuOutput;
    }

    /// <summary>
    /// Adds the Qwen4 inference contract: its large n-gram table stays on SSD,
    /// and reasoning is off so short summarization/correction budgets produce
    /// the requested output instead of an internal chain of thought.
    /// </summary>
    public static void AddModelArguments(List<string> command, ModelInfo? model)
    {
        if (!IsQwen4(model))
        {
            return;
        }

        command.AddRange(
        [
            "--load-mode", "mmap",
            "--lazy-mode", "on",
            "-ot", "per_layer_token_embd=CPU",
            "--reasoning", "off",
        ]);
    }
}
