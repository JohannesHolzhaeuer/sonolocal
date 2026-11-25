using System.IO.Compression;

namespace Transcribe.Core.Tests;

/// <summary>Creates real .zip archives for download-seam fakes.</summary>
internal static class Zip
{
    /// <summary>
    /// Creates <paramref name="dest"/> as a .zip with a single top-level
    /// directory <c>&lt;topDir&gt;/</c> containing the given files.
    /// </summary>
    public static void Create(string dest, string topDir, params (string Rel, string Content)[] entries)
    {
        var rooted = entries.Select(e => (Path.Combine(topDir, e.Rel), e.Content)).ToArray();
        CreateFlat(dest, rooted);
    }

    /// <summary>Creates a .zip whose root directly holds the given files (no top-level directory).</summary>
    public static void CreateFlat(string dest, params (string Rel, string Content)[] entries)
    {
        using var stream = File.Create(dest);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (rel, content) in entries)
        {
            var entry = archive.CreateEntry(rel.Replace('\\', '/'));
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
    }
}
