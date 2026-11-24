using System.Text.Json;

namespace Transcribe.Core;

/// <summary>
/// Persistent setup state (<c>environment.json</c>) in the base directory.
/// Records which backend was selected and where each tool's binary lives, so
/// later starts can skip the (slow) re-check when nothing moved.
/// </summary>
public static class EnvironmentState
{
    public const string FileName = "environment.json";
    public const int SchemaVersion = 1;

    /// <summary>State file path for a base directory.</summary>
    public static string StateFile(string baseDir) => Path.Combine(baseDir, FileName);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Reads the state file; <see langword="null"/> when missing or unreadable/corrupt.</summary>
    public static Dictionary<string, object?>? Load(string baseDir)
    {
        var path = StateFile(baseDir);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || root.TryGetProperty("schema", out var schema) is false
                || schema.ValueKind != JsonValueKind.Number
                || schema.GetInt32() != SchemaVersion)
            {
                return null;
            }

            var result = new Dictionary<string, object?>();
            foreach (var property in root.EnumerateObject())
            {
                result[property.Name] = Unwrap(property.Value);
            }

            return result;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static object? Unwrap(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            // (object) keeps whole numbers boxed as long (the conditional would unify to double)
            JsonValueKind.Number => element.TryGetInt64(out var l) ? (object)l : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Array => element.EnumerateArray().Select(Unwrap).ToList(),
            JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(p => p.Name, p => Unwrap(p.Value)),
            // Undefined: only reachable for a detached JsonElement (defensive)
            _ => null,
        };
    }

    /// <summary>Writes the state file atomically and returns the stored document.</summary>
    public static Dictionary<string, object> Save(string baseDir, string backend, IReadOnlyDictionary<string, (string Binary, string Version)> tools)
    {
        Directory.CreateDirectory(baseDir);
        var now = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var toolDict = new Dictionary<string, object>();
        foreach (var (name, (binary, version)) in tools)
        {
            toolDict[name] = new Dictionary<string, object> { ["binary"] = binary, ["version"] = version };
        }

        var document = new Dictionary<string, object>
        {
            ["schema"] = SchemaVersion,
            ["created_at"] = now,
            ["updated_at"] = now,
            ["backend"] = backend,
            ["tools"] = toolDict,
        };

        AtomicWrite.Write(StateFile(baseDir), JsonSerializer.Serialize(document, JsonOptions) + "\n");
        return document;
    }

    /// <summary>True when every recorded tool binary still exists on disk.</summary>
    public static bool IsCurrent(Dictionary<string, object?> state, string baseDir)
    {
        if (state.TryGetValue("tools", out var raw) is false || raw is not Dictionary<string, object> tools || tools.Count == 0)
        {
            return false;
        }

        foreach (var entry in tools.Values)
        {
            if (entry is not Dictionary<string, object> tool)
            {
                return false;
            }

            var binary = tool.TryGetValue("binary", out var b) ? b as string : null;
            if (string.IsNullOrEmpty(binary) || !File.Exists(Path.Combine(baseDir, binary)))
            {
                return false;
            }
        }

        return true;
    }
}
