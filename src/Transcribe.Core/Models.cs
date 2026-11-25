namespace Transcribe.Core;

/// <summary>
/// One transcribe/summarize model with footprint and speed estimates. The
/// numbers are heuristics, not measurements - they guide the choice, they do
/// not promise a runtime. Every model downloads from an ungated Hugging Face
/// repo, so no account or token is needed.
/// </summary>
/// <param name="Family">"whisper" | "llama".</param>
/// <param name="Name">Display name.</param>
/// <param name="Repo">Hugging Face repo that hosts the file.</param>
/// <param name="File">Filename inside the repo.</param>
/// <param name="ParamsB">Parameters in billions.</param>
/// <param name="RamGb">Working set in GiB (int8/Q4_K_M + context).</param>
/// <param name="CpuFactor">whisper: time per 10-min audio; llama: tok/s on CPU.</param>
/// <param name="GpuFactor">Ditto on a mid-range GPU.</param>
/// <param name="Note">Short catalog note.</param>
public sealed record ModelInfo(
    string Family,
    string Name,
    string Repo,
    string File,
    float ParamsB,
    float RamGb,
    float CpuFactor,
    float GpuFactor,
    string Note = "")
{
    /// <summary>Direct download URL of the model file (Hugging Face resolve endpoint).</summary>
    public Uri DownloadUrl => new($"https://huggingface.co/{Repo}/resolve/main/{File}");

    /// <summary>Human-readable time estimate for the given backend.</summary>
    public string Estimate(string backend)
    {
        if (backend is not ("cpu" or "vulkan" or "cuda"))
        {
            backend = "cpu";
        }

        var useGpu = backend != "cpu";
        var speed = useGpu ? GpuFactor : CpuFactor;
        var label = useGpu ? "GPU" : "CPU";
        if (Family == "whisper")
        {
            var minutes = 10.0 * speed;
            return minutes < 1
                ? $"{label}: 10-min audio ≈ {Math.Round(minutes * 60):0} s"
                : $"{label}: 10-min audio ≈ {Math.Round(minutes):0} min";
        }

        return $"{label}: ≈ {Math.Round(speed):0} tok/s";
    }
}

/// <summary>The setup's default model choice plus a short rationale.</summary>
public sealed record Recommendation(ModelInfo Whisper, ModelInfo Llama, string Reason);

/// <summary>Model catalog and per-system model recommendations.</summary>
public static class Models
{
    public static readonly IReadOnlyList<ModelInfo> WhisperModels =
    [
        new("whisper", "tiny", "ggerganov/whisper.cpp", "ggml-tiny.bin", 0.039f, 0.5f, 0.10f, 0.02f, "fastest, least accurate"),
        new("whisper", "base", "ggerganov/whisper.cpp", "ggml-base.bin", 0.074f, 1.0f, 0.20f, 0.03f),
        new("whisper", "small", "ggerganov/whisper.cpp", "ggml-small.bin", 0.244f, 2.0f, 0.50f, 0.06f, "good accuracy/speed balance"),
        new("whisper", "medium", "ggerganov/whisper.cpp", "ggml-medium.bin", 0.769f, 5.0f, 1.40f, 0.12f, "high accuracy, needs ~5 GiB"),
        new("whisper", "large-v3", "ggerganov/whisper.cpp", "ggml-large-v3.bin", 1.55f, 10.0f, 4.00f, 0.25f, "best accuracy, heavy"),
    ];

    // Llama 3.1 8B/70B and Gemma 2 are gated on Hugging Face (license acceptance +
    // token), so the catalog sticks to ungated sources: the small Llama 3.2 models
    // (community license, ungated) and Qwen3 (Apache-2.0, official GGUFs).
    public static readonly IReadOnlyList<ModelInfo> LlamaModels =
    [
        new("llama", "Llama 3.2 1B", "bartowski/Llama-3.2-1B-Instruct-GGUF", "Llama-3.2-1B-Instruct-Q4_K_M.gguf", 1.0f, 1.5f, 40.0f, 120.0f, "fits in almost anything"),
        new("llama", "Llama 3.2 3B", "bartowski/Llama-3.2-3B-Instruct-GGUF", "Llama-3.2-3B-Instruct-Q4_K_M.gguf", 3.0f, 2.5f, 20.0f, 90.0f, "good for < 16 GiB RAM"),
        new("llama", "Qwen3 8B", "Qwen/Qwen3-8B-GGUF", "Qwen3-8B-Q4_K_M.gguf", 8.0f, 7.0f, 8.0f, 60.0f, "good for < 32 GiB RAM"),
        new("llama", "Qwen3 14B", "Qwen/Qwen3-14B-GGUF", "Qwen3-14B-Q4_K_M.gguf", 14.0f, 11.0f, 4.5f, 40.0f, "strong, needs ~11 GiB"),
        new("llama", "Qwen3 32B", "Qwen/Qwen3-32B-GGUF", "Qwen3-32B-Q4_K_M.gguf", 32.0f, 23.0f, 1.5f, 20.0f, "strongest, needs ~23 GiB"),
    ];

    private static ModelInfo Pick(IReadOnlyList<ModelInfo> models, string name) =>
        models.First(m => m.Name == name);

    /// <summary>
    /// Resolves a saved model file name to its catalog entry. A file that is not
    /// in the catalog (e.g. a <c>.gguf</c> the user dropped into the models
    /// directory) becomes a minimal entry; its download URL is never used because
    /// <see cref="ModelStore.EnsureAsync"/> finds the file already present.
    /// </summary>
    public static ModelInfo Resolve(string family, string file)
    {
        var models = family == "whisper" ? WhisperModels : LlamaModels;
        return models.FirstOrDefault(m => m.File == file)
            ?? new ModelInfo(family, file, "local", file, 0f, 0f, 0f, 0f, "not in the catalog (added manually)");
    }

    /// <summary>
    /// Recommends one whisper + one llama model for this machine. Memory tiers
    /// (per the product spec): &lt; 16 GiB, &lt; 32 GiB, and &gt;= 32 GiB. A CUDA
    /// GPU with enough VRAM moves the llama choice up a tier.
    /// </summary>
    public static Recommendation Recommend(SystemInfo system, string backend = "cpu")
    {
        var ram = system.RamGb;
        var hasCuda = backend == "cuda" && system.HasGpu;
        var vram = system.Gpus.Select(g => g.VramBytes ?? 0).DefaultIfEmpty(0).Max() / 1024d / 1024 / 1024;

        ModelInfo whisper;
        string whisperReason;
        if (ram < 16)
        {
            whisper = Pick(WhisperModels, ram >= 12 ? "small" : "base");
            whisperReason = $"fits in {ram:0} GiB RAM";
        }
        else if (ram < 32)
        {
            whisper = Pick(WhisperModels, "medium");
            whisperReason = $"fits in {ram:0} GiB RAM";
        }
        else
        {
            whisper = Pick(WhisperModels, "large-v3");
            whisperReason = $"{ram:0} GiB RAM handles it";
        }

        ModelInfo llama;
        string llamaReason;
        if (ram < 16)
        {
            llama = Pick(LlamaModels, ram >= 10 ? "Llama 3.2 3B" : "Llama 3.2 1B");
            llamaReason = $"smallest useful model for {ram:0} GiB RAM";
        }
        else if (ram < 32)
        {
            llama = Pick(LlamaModels, "Qwen3 8B");
            llamaReason = $"good fit for {ram:0} GiB RAM";
        }
        else if (hasCuda && vram >= 24)
        {
            llama = Pick(LlamaModels, "Qwen3 32B");
            llamaReason = $"{vram:0} GiB VRAM offloads it";
        }
        else
        {
            llama = Pick(LlamaModels, "Qwen3 14B");
            llamaReason = $"largest comfortable model for {ram:0} GiB RAM";
        }

        return new Recommendation(whisper, llama, $"{whisperReason}; {llamaReason}");
    }

    /// <summary>Renders the full model catalog with estimates.</summary>
    public static IReadOnlyList<string> Catalog()
    {
        var lines = new List<string> { "Model catalog (estimates; Q4/int8, per 10-min audio or tok/s):" };
        foreach (var (family, models) in new[]
        {
            ("whisper (transcription)", WhisperModels),
            ("llama (summarization)", LlamaModels),
        })
        {
            lines.Add($"  {family}:");
            foreach (var model in models)
            {
                lines.Add(
                    $"    - {model.Name,-16} ~{model.RamGb,5:0.0} GiB | {model.Estimate("cpu"),-28} | {model.Estimate("cuda")}");
            }
        }

        return lines;
    }
}
