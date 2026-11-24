using System.Text.Json;

namespace Transcribe.Core;

/// <summary>Well-known locations used by the app.</summary>
public static class AppPaths
{
    /// <summary>Base directory for tools, models and state: <c>%APPDATA%\transcribe</c>.</summary>
    public static string BaseDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "transcribe");

    /// <summary>Scratch area for downloads and builds: <c>%TEMP%\transcribe</c>.</summary>
    public static string BuildArea => Provisioner.DefaultBuildArea();

    /// <summary>Default recordings directory: a <c>transcribe</c> subfolder of the Documents folder.</summary>
    public static string DefaultRecordingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "transcribe");
}

/// <summary>
/// Persistent Plaud state (<c>plaud.json</c>) in the base directory. Remembers
/// where Plaud Note recordings are saved, so only the first start asks.
/// </summary>
public static class PlaudState
{
    public const string FileName = "plaud.json";
    public const int SchemaVersion = 1;

    public static string StateFile(string? baseDir = null) =>
        Path.Combine(baseDir ?? AppPaths.BaseDir, FileName);

    /// <summary>The saved recordings directory, or <see langword="null"/> when not set.</summary>
    public static string? LoadRecordingsDir(string? baseDir = null)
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
                || schema.GetInt32() != SchemaVersion
                || root.TryGetProperty("recordings_dir", out var dir) is false
                || dir.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return dir.GetString();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Remembers the recordings directory (atomic write).</summary>
    public static void SaveRecordingsDir(string recordingsDir, string? baseDir = null)
    {
        var basePath = Path.GetFullPath(baseDir ?? AppPaths.BaseDir);
        Directory.CreateDirectory(basePath);
        var document = new Dictionary<string, object>
        {
            ["schema"] = SchemaVersion,
            ["updated_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            ["recordings_dir"] = Path.GetFullPath(recordingsDir),
        };

        AtomicWrite.Write(
            StateFile(basePath),
            JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }
}
