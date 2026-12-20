namespace Sonolocal.Core;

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
/// <param name="RamGb">Estimated working set in GiB (weights + context/runtime reserve; Qwen4 excludes its SSD-resident n-gram table).</param>
/// <param name="CpuFactor">whisper/Transcribe 2: minutes of processing per 10 minutes of audio on the CPU; llama: tok/s on CPU.</param>
/// <param name="GpuFactor">Ditto on a mid-range GPU.</param>
/// <param name="Note">Short catalog note.</param>
/// <param name="Sha256">SHA-256 of the model file (from the Hugging Face API), or <see langword="null"/> when unverified.</param>
public sealed record ModelInfo(
    string Family,
    string Name,
    string Repo,
    string File,
    float ParamsB,
    float RamGb,
    float CpuFactor,
    float GpuFactor,
    string Note = "",
    string? Sha256 = null)
{
    /// <summary>Additional repository files required by a split GGUF model.</summary>
    public IReadOnlyList<string> AdditionalFiles { get; init; } = [];

    /// <summary>The llama.cpp feature profile, or <see langword="null"/> for the ordinary invocation.</summary>
    public string? RuntimeProfile { get; init; }

    /// <summary>
    /// The repository revision the files are downloaded from: the branch
    /// (<c>main</c>) for the catalog, the immutable commit for a model found
    /// through the Hugging Face search (so a download gets exactly the files
    /// the search listed, hashes included).
    /// </summary>
    public string Revision { get; init; } = "main";

    /// <summary>
    /// The SHA-256 of individual repository files by path (a searched model
    /// lists one per GGUF shard); a file not listed here falls back to <see cref="Sha256"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Hashes { get; init; } = new Dictionary<string, string>();

    /// <summary>Every repository file the model needs, main GGUF shard first.</summary>
    public IReadOnlyList<string> Files => [File, .. AdditionalFiles];

    /// <summary>The SHA-256 a downloaded file is checked against (<see langword="null"/> = not verified).</summary>
    public string? HashOf(string file) =>
        Hashes.TryGetValue(file, out var hash) ? hash : file == File ? Sha256 : null;

    /// <summary>Direct download URL of one model file (Hugging Face resolve endpoint).</summary>
    public Uri DownloadUrlFor(string file) => new($"https://huggingface.co/{Repo}/resolve/{Revision}/{file}");

    /// <summary>Direct download URL of the main model file (Hugging Face resolve endpoint).</summary>
    public Uri DownloadUrl => DownloadUrlFor(File);

    /// <summary>
    /// Human-readable time estimate for the given backend (SYCL - the Intel
    /// GPU runtime - is estimated like the other GPU backends): the time 10
    /// minutes of audio take with a whisper/Transcribe 2 model - the same
    /// figure the run clock's estimate is built from (see <see
    /// cref="Models.EstimateMinutes"/>) - or the tokens per second of a llama
    /// model.
    /// </summary>
    public string Estimate(string backend)
    {
        if (backend is not ("cpu" or "vulkan" or "cuda" or "sycl"))
        {
            backend = "cpu";
        }

        var useGpu = backend != "cpu";
        var speed = Models.Speed(this, backend);
        var label = useGpu ? "GPU" : "CPU";
        if (Family is "whisper" or Transcribe2.Family)
        {
            return $"{label}: 10-min audio ≈ {Models.FormatMinutes(speed)}";
        }

        return $"{label}: ≈ {Math.Round(speed):0} tok/s";
    }
}

/// <summary>The setup's default model choice plus a short rationale.</summary>
public sealed record Recommendation(ModelInfo Whisper, ModelInfo Llama, string Reason);

/// <summary>
/// One selectable recording language: <see cref="Code"/> is whisper's
/// <c>-l</c> value, <see cref="Name"/> the display name. <c>auto</c> means
/// whisper detects the language itself.
/// </summary>
public sealed record Language(string Code, string Name);

/// <summary>Model catalog and per-system model recommendations.</summary>
public static class Models
{
    public static readonly IReadOnlyList<ModelInfo> WhisperModels =
    [
        new("whisper", "tiny", "ggerganov/whisper.cpp", "ggml-tiny.bin", 0.039f, 0.5f, 0.10f, 0.02f, "fastest, least accurate", "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21"),
        new("whisper", "base", "ggerganov/whisper.cpp", "ggml-base.bin", 0.074f, 1.0f, 0.20f, 0.03f, "", "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"),
        new("whisper", "small", "ggerganov/whisper.cpp", "ggml-small.bin", 0.244f, 2.0f, 0.50f, 0.06f, "good accuracy/speed balance", "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b"),
        new("whisper", "medium", "ggerganov/whisper.cpp", "ggml-medium.bin", 0.769f, 5.0f, 1.40f, 0.12f, "high accuracy, needs ~5 GiB", "6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208"),
        new("whisper", "large-v3", "ggerganov/whisper.cpp", "ggml-large-v3.bin", 1.55f, 10.0f, 4.00f, 0.25f, "best accuracy, heavy", "64d182b440b98d5203c4f9bd541544d84c605196c4f7b845dfa11fb23594d1e2"),
    ];

    // Llama 3.1 8B/70B and Gemma 2 are gated on Hugging Face (license acceptance +
    // token), so the catalog sticks to ungated sources: the small Llama 3.2 models
    // (community license, ungated) and Qwen3/Qwen4 (Apache-2.0, official/dynamic GGUFs).
    public static readonly IReadOnlyList<ModelInfo> LlamaModels =
    [
        new("llama", "Llama 3.2 1B", "bartowski/Llama-3.2-1B-Instruct-GGUF", "Llama-3.2-1B-Instruct-Q4_K_M.gguf", 1.0f, 1.5f, 40.0f, 120.0f, "fits in almost anything", "6f85a640a97cf2bf5b8e764087b1e83da0fdb51d7c9fab7d0fece9385611df83"),
        new("llama", "Llama 3.2 3B", "bartowski/Llama-3.2-3B-Instruct-GGUF", "Llama-3.2-3B-Instruct-Q4_K_M.gguf", 3.0f, 2.5f, 20.0f, 90.0f, "good for < 16 GiB RAM", "6c1a2b41161032677be168d354123594c0e6e67d2b9227c84f296ad037c728ff"),
        new("llama", "Qwen3 8B", "Qwen/Qwen3-8B-GGUF", "Qwen3-8B-Q4_K_M.gguf", 8.0f, 7.0f, 8.0f, 60.0f, "good for < 32 GiB RAM", "d98cdcbd03e17ce47681435b5150e34c1417f50b5c0019dd560e4882c5745785"),
        new("llama", "Qwen3 14B", "Qwen/Qwen3-14B-GGUF", "Qwen3-14B-Q4_K_M.gguf", 14.0f, 11.0f, 4.5f, 40.0f, "strong, needs ~11 GiB", "500a8806e85ee9c83f3ae08420295592451379b4f8cf2d0f41c15dffeb6b81f0"),
        new("llama", "Qwen3 32B", "Qwen/Qwen3-32B-GGUF", "Qwen3-32B-Q4_K_M.gguf", 32.0f, 23.0f, 1.5f, 20.0f, "strongest, needs ~23 GiB", "efd971561896866f0e910cce52761ca77b1b138090c7f15fe284676d57d1f689"),
        Qwen4("IQ2_XXS", 13.1f, 12.0f, 18.0f, "smallest 2-bit footprint; quality loss is noticeable"),
        Qwen4("IQ2_XS", 14.1f, 11.5f, 20.0f, "compact; suitable for memory-constrained hybrid/GPU runs"),
        Qwen4("IQ3_XXS", 18.0f, 10.0f, 18.0f, "3-bit balance of quality and memory"),
        Qwen4("IQ4_XS", 21.1f, 8.0f, 13.0f, "recommended 4-bit balance; keep the n-gram table on SSD"),
        Qwen4("Q4_K_XL", 25.0f, 7.0f, 13.0f, "highest-quality 4-bit quant; needs ample free RAM"),
    ];

    /// <summary>One of Unsloth's dynamic Qwen4 splits: working set + 2 GiB context/runtime reserve.</summary>
    private static ModelInfo Qwen4(string quant, float ramGb, float cpuFactor, float gpuFactor, string note)
    {
        var folder = "UD-" + quant;
        var stem = $"Qwen4-35B-A3B-UD-{quant}";
        return new ModelInfo(
            "llama", $"Qwen4 35B-A3B {quant}", "unsloth/Qwen4-35B-A3B-GGUF",
            $"{folder}/{stem}-00001-of-00002.gguf", 56.0f, ramGb, cpuFactor, gpuFactor,
            note + "; llama.cpp b12969+ required")
        {
            AdditionalFiles = [$"{folder}/{stem}-00002-of-00002.gguf"],
            RuntimeProfile = "qwen4",
        };
    }

    /// <summary>
    /// Cohere Transcribe 2 for llama.cpp's server (the optional speech
    /// recognition engine a profile can select instead of whisper, see
    /// <see cref="Transcribe2"/>; family <c>transcribe</c>). The decoder GGUF
    /// is the model's main file and the audio encoder (the mmproj file) its
    /// additional file; both come from the official <c>ggml-org</c> repos
    /// (Apache-2.0). The factor is the processing time per 10 minutes of
    /// audio like whisper's: the 2B model needs ~2.4 min on 8 CPU threads
    /// and ~0.8 min on an integrated GPU (Vulkan).
    /// </summary>
    public static readonly IReadOnlyList<ModelInfo> TranscribeModels =
    [
        new("transcribe", "Transcribe 2", "ggml-org/cohere-transcribe-2.0-GGUF",
            "cohere-transcribe-2.0-Q8_0.gguf", 2.15f, 3.5f, 2.4f, 0.8f,
            "Cohere Transcribe 2 (2B) through llama-server, the most accurate open model; ~2.1 GB download",
            "5f116bff673ecc27741874ee67d1a21e81afac19ea6bdf0444a49d91dbf1077b")
        {
            AdditionalFiles = ["mmproj-cohere-transcribe-2.0-Q8_0.gguf"],
            Hashes = new Dictionary<string, string>
            {
                ["mmproj-cohere-transcribe-2.0-Q8_0.gguf"] = "0e454afa0be67a1bd0b9bd9ee04ddd3edaec613a0ba709d0ef9b067000b94a7a",
            },
        },
        new("transcribe", "Transcribe 2 Nano", "ggml-org/cohere-transcribe-2.0-nano-GGUF",
            "cohere-transcribe-2.0-nano-Q8_0.gguf", 0.45f, 1.0f, 1.1f, 0.57f,
            "Cohere Transcribe 2 Nano (450M): the fastest, less accurate; ~450 MB download",
            "f74c2d3aad7fd4d21a35d4f073c52f773174f23f08e45714310defbc5ca711b7")
        {
            AdditionalFiles = ["mmproj-cohere-transcribe-2.0-nano-Q8_0.gguf"],
            Hashes = new Dictionary<string, string>
            {
                ["mmproj-cohere-transcribe-2.0-nano-Q8_0.gguf"] = "8d63b09ac86cea21f190e35a3e7dabd0a1357499590fa9c7984c6e72c51ef90c",
            },
        },
    ];

    /// <summary>
    /// The Silero voice activity detection model whisper.cpp runs with
    /// <c>--vad</c> (family <c>vad</c>, cached under <c>models/vad/</c>; ~864 KB).
    /// </summary>
    public static readonly ModelInfo VadModel =
        new("vad", "Silero VAD 6.2.0", "ggml-org/whisper-vad", "ggml-silero-v6.2.0.bin", 0f, 0f, 0f, 0f,
            "voice activity detection for whisper", "2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987");

    /// <summary>
    /// The languages the user can pick for the recording (whisper supports far
    /// more; this is the curated common list). The first entry, <c>auto</c>,
    /// lets whisper detect the language.
    /// </summary>
    public static readonly IReadOnlyList<Language> Languages =
    [
        new("auto", "Auto (detect)"),
        new("de", "German (Deutsch)"),
        new("en", "English"),
        new("fr", "French (Français)"),
        new("es", "Spanish (Español)"),
        new("it", "Italian (Italiano)"),
        new("pt", "Portuguese (Português)"),
        new("nl", "Dutch (Nederlands)"),
        new("pl", "Polish (Polski)"),
        new("cs", "Czech (Čeština)"),
        new("da", "Danish (Dansk)"),
        new("sv", "Swedish (Svenska)"),
        new("no", "Norwegian (Norsk)"),
        new("fi", "Finnish (Suomi)"),
        new("hu", "Hungarian (Magyar)"),
        new("ro", "Romanian (Română)"),
        new("el", "Greek (Ελληνικά)"),
        new("tr", "Turkish (Türkçe)"),
        new("ru", "Russian (Русский)"),
        new("uk", "Ukrainian (Українська)"),
        new("ar", "Arabic (العربية)"),
        new("hi", "Hindi (हिन्दी)"),
        new("ja", "Japanese (日本語)"),
        new("ko", "Korean (한국어)"),
        new("zh", "Chinese (中文)"),
        new("vi", "Vietnamese (Tiếng Việt)"),
        new("th", "Thai (ไทย)"),
        new("id", "Indonesian (Bahasa Indonesia)"),
    ];

    /// <summary>The catalog of a family: whisper's, Transcribe 2's, or llama's (the default for any other family).</summary>
    private static IReadOnlyList<ModelInfo> Catalog(string family) => family switch
    {
        "whisper" => WhisperModels,
        Transcribe2.Family => TranscribeModels,
        _ => LlamaModels,
    };

    /// <summary>
    /// Resolves a saved model file name to its catalog entry - or to the entry
    /// of a model the user added through the Hugging Face search (<paramref
    /// name="hub"/>, see <see cref="All"/>). A file that is in neither (e.g. a
    /// <c>.gguf</c> the user dropped into the models directory) becomes a
    /// minimal entry; its download URL is never used because <see
    /// cref="ModelStore.EnsureAsync"/> finds the file already present.
    /// </summary>
    public static ModelInfo Resolve(string family, string file, IReadOnlyList<ModelInfo>? hub = null)
    {
        var models = Catalog(family);
        return models.FirstOrDefault(m => m.File == file)
            ?? hub?.FirstOrDefault(m => m.Family == family && m.File == file)
            ?? new ModelInfo(family, file, "local", file, 0f, 0f, 0f, 0f, "not in the catalog (added manually)");
    }

    /// <summary>
    /// Every selectable model of a family: the catalog, then the models the
    /// user added through the Hugging Face search (their downloads are
    /// checked against the Hub's hashes).
    /// </summary>
    public static IReadOnlyList<ModelInfo> All(string family, IReadOnlyList<ModelInfo>? hub = null) =>
        [.. Catalog(family), .. (hub ?? []).Where(m => m.Family == family)];

    /// <summary>
    /// The RAM (GiB) kept free of models for the OS, the app and the audio
    /// buffers when a model is picked or judged (see <see cref="Recommend"/>).
    /// </summary>
    public const double HeadroomGb = 8;

    /// <summary>
    /// Recommends one whisper + one llama model for this machine. The two models
    /// run SEQUENTIALLY - transcribe first, then summarize, never at the same
    /// time - so each model only has to fit in the RAM on its own: the budget is
    /// the full machine RAM minus a fixed headroom for the OS, the app, and the
    /// audio buffers. The largest model that fits wins; when nothing fits (very
    /// small or unknown RAM), the smallest model of the family is the floor.
    /// Qwen3 32B is impractical on CPU (~1.5 tok/s), so it is only recommended
    /// with a CUDA GPU that has at least 24 GiB of VRAM. For a recording in a
    /// concrete non-English language the English-centric Llama 3.2 models are
    /// skipped and the multilingual Qwen3/Qwen4 models are recommended instead (all
    /// whisper models in the catalog are multilingual, so the whisper choice
    /// does not depend on the language). The user can always pick any other
    /// model (wizard Models step or workbench).
    /// </summary>
    public static Recommendation Recommend(SystemInfo system, string backend = "cpu", string? language = "auto")
    {
        var headroomGb = HeadroomGb; // OS + app + audio buffers
        var ram = system.RamGb;

        var (whisper, whisperFits) = LargestFitting(WhisperModels, ram, headroomGb);
        var (llama, llamaFits) = PickLlama(system, backend, language);
        var nonEnglish = IsNonEnglish(language);

        var whisperReason = whisperFits
            ? $"~{whisper.RamGb:0.0} GiB fits in {ram:0} GiB RAM"
            : "RAM too tight: smallest whisper model";
        var llamaReason = llamaFits
            ? $"~{llama.RamGb:0.0} GiB fits in {ram:0} GiB RAM"
            : "RAM too tight: smallest llama model";
        if (nonEnglish)
        {
            llamaReason = $"non-English recording: English-centric models skipped; {llamaReason}";
        }

        return new Recommendation(
            whisper, llama,
            $"{whisperReason}; {llamaReason}; the models run one after the other, never in parallel");
    }

    /// <summary>
    /// The llama model to summarize a recording in <paramref name="language"/>:
    /// for a concrete non-English language the English-centric Llama 3.2 models
    /// are skipped and the multilingual Qwen3/Qwen4 model that fits is recommended.
    /// <see langword="null"/> for <c>auto</c>/<c>en</c> (no preference - the
    /// caller's own choice or the plain recommendation then applies).
    /// </summary>
    public static ModelInfo? LlamaForLanguage(SystemInfo system, string backend, string? language) =>
        IsNonEnglish(language) ? PickLlama(system, backend, language).Model : null;

    /// <summary>
    /// The model to process a recording when <paramref name="selected"/> is the
    /// current environment-wide choice. An English-centric Llama 3.2 fallback
    /// gets a multilingual recommendation for concrete non-English recordings;
    /// an already multilingual Qwen choice is preserved exactly (including the
    /// quantization). The wizard and processing service share this contract.
    /// </summary>
    public static ModelInfo LlamaForRecordingLanguage(
        ModelInfo selected, SystemInfo? system, string backend, string? language) =>
        system is null || selected.Name.StartsWith("Qwen", StringComparison.Ordinal)
            ? selected
            : LlamaForLanguage(system, backend, language) ?? selected;

    private static (ModelInfo Model, bool Fits) PickLlama(SystemInfo system, string backend, string? language)
    {
        var headroomGb = HeadroomGb; // OS + app + audio buffers
        var ram = system.RamGb;
        var hasCuda = backend == "cuda" && system.HasGpu;
        var nonEnglish = IsNonEnglish(language);

        // Qwen3 32B only makes sense on a CUDA GPU with enough VRAM (too slow
        // on CPU, and it does not fit into smaller VRAM either); for a
        // non-English recording only multilingual Qwen models are
        // recommended (Llama 3.2 is English-centric).
        var llamaModels = LlamaModels
            .Where(m => m.Name != "Qwen3 32B" || (hasCuda && system.Gpus.Any(g => (g.VramBytes ?? 0) / 1024d / 1024 / 1024 >= 24)))
            .Where(m => nonEnglish is false || m.Name.StartsWith("Qwen", StringComparison.Ordinal))
            .ToList();
        return LargestFitting(llamaModels, ram, headroomGb);
    }

    /// <summary>True for a concrete language that is not English.</summary>
    public static bool IsNonEnglish(string? language) =>
        !string.IsNullOrWhiteSpace(language)
        && !string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(language, "en", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The largest model (by working set) that fits in <paramref name="ramGb"/>
    /// including <paramref name="headroomGb"/>; the smallest model when nothing fits.
    /// </summary>
    private static (ModelInfo Model, bool Fits) LargestFitting(
        IReadOnlyList<ModelInfo> models, double ramGb, double headroomGb)
    {
        var best = models
            .Where(m => m.RamGb + headroomGb <= ramGb)
            .OrderByDescending(m => m.RamGb)
            .FirstOrDefault();
        return best is null
            ? (models.OrderBy(m => m.RamGb).First(), false)
            : (best, true);
    }

    /// <summary>
    /// Rough total estimate for one model on the selected content (see
    /// <see cref="EstimateMinutes"/>), formatted ("<c>≈ 8 min</c>"), or <see
    /// langword="null"/> when the length is unknown (the caller shows the
    /// per-10-minute / tok/s figure instead).
    /// </summary>
    public static string? EstimateRun(ModelInfo model, double? audioMinutes, string backend) =>
        EstimateMinutes(model, audioMinutes, backend) is { } minutes ? "≈ " + FormatMinutes(minutes) : null;

    /// <summary>
    /// Rough total estimate in minutes for one model on the selected content:
    /// whisper scales with the audio length (the factor is minutes per 10
    /// audio minutes), llama assumes ~160 transcript tokens per audio
    /// minute plus a fixed summary of 500 tokens at the model's speed (see
    /// <see cref="Speed"/>). <see langword="null"/> when the length is unknown.
    /// </summary>
    public static double? EstimateMinutes(ModelInfo model, double? audioMinutes, string backend) =>
        audioMinutes is null or <= 0
            ? null
            : model.Family is "whisper" or Transcribe2.Family
                ? audioMinutes.Value / 10.0 * Speed(model, backend)
                : (audioMinutes.Value * 160.0 + 500.0) / Math.Max(Speed(model, backend), 0.1) / 60.0;

    /// <summary>
    /// How fast a model runs on a backend: whisper's factor is minutes of
    /// processing per 10 minutes of audio, llama's is tokens per second; a
    /// GPU backend (CUDA, Vulkan, SYCL) uses the GPU factor, anything else the
    /// CPU factor.
    /// </summary>
    public static double Speed(ModelInfo model, string backend) =>
        backend is "cuda" or "vulkan" or "sycl" ? model.GpuFactor : model.CpuFactor;

    /// <summary>Human-friendly length: "90 s", "8 min", "1 h 2 min".</summary>
    public static string FormatMinutes(double minutes)
    {
        if (minutes < 1)
        {
            return $"{Math.Max(1, Math.Round(minutes * 60)):0} s";
        }

        var total = (int)Math.Round(minutes);
        return total < 60 ? $"{total} min" : $"{total / 60} h {total % 60} min";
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
