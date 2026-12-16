using System.Text.Json;

namespace Transcribe.Core;

/// <summary>
/// The models added through the Hugging Face search (<see
/// cref="AppSettings.HubModels"/>) as they are written to and read from
/// <c>transcribe.json</c> (<c>hub_models</c>): the repository and the commit
/// the files come from, every file with the SHA-256 the Hub lists for it, and
/// the estimates. Entries that lack a name, a repository or a file are
/// skipped, so a damaged entry cannot make the settings unreadable.
/// </summary>
internal static class HubModelsFile
{
    /// <summary>One model entry of <c>transcribe.json</c>.</summary>
    public static object Write(ModelInfo model) => new Dictionary<string, object?>
    {
        ["name"] = model.Name,
        ["repo"] = model.Repo,
        ["revision"] = model.Revision,
        ["file"] = model.File,
        ["files"] = model.Files
            .Select(file => new Dictionary<string, object?> { ["path"] = file, ["sha256"] = model.HashOf(file) })
            .ToList(),
        ["params_b"] = model.ParamsB,
        ["ram_gb"] = model.RamGb,
        ["cpu_factor"] = model.CpuFactor,
        ["gpu_factor"] = model.GpuFactor,
        ["note"] = model.Note,
    };

    /// <summary>The saved models (the first entry of a file name wins).</summary>
    public static List<ModelInfo> Parse(JsonElement root)
    {
        var models = new List<ModelInfo>();
        if (root.TryGetProperty("hub_models", out var element) is false || element.ValueKind != JsonValueKind.Array)
        {
            return models;
        }

        foreach (var entry in element.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || Text(entry, "name") is not { Length: > 0 } name
                || Text(entry, "repo") is not { Length: > 0 } repo
                || Text(entry, "file") is not { Length: > 0 } file
                || models.Any(model => model.File == file))
            {
                continue;
            }

            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            var additional = new List<string>();
            if (entry.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var listed in files.EnumerateArray())
                {
                    if (listed.ValueKind == JsonValueKind.Object && Text(listed, "path") is { Length: > 0 } path)
                    {
                        if (path != file)
                        {
                            additional.Add(path);
                        }

                        if (Text(listed, "sha256") is { Length: > 0 } sha256)
                        {
                            hashes[path] = sha256;
                        }
                    }
                }
            }

            models.Add(new ModelInfo(
                "llama", name, repo, file,
                Number(entry, "params_b"), Number(entry, "ram_gb"), Number(entry, "cpu_factor"), Number(entry, "gpu_factor"),
                Text(entry, "note") ?? "")
            {
                Revision = Text(entry, "revision") is { Length: > 0 } revision ? revision : "main",
                AdditionalFiles = additional,
                Hashes = hashes,
            });
        }

        return models;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static float Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out var number)
            ? number
            : 0f;
}
