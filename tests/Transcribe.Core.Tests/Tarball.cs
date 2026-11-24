namespace Transcribe.Core.Tests;

/// <summary>Creates real .tar.gz archives (via the system tar CLI) for download-seam fakes.</summary>
internal static class Tarball
{
    /// <summary>
    /// Creates <paramref name="dest"/> as a .tar.gz with a single top-level directory
    /// <c>&lt;topDir&gt;/</c> containing the given files.
    /// </summary>
    public static void Create(string dest, string topDir, params (string Rel, string Content)[] entries)
    {
        var stage = Path.Combine(Path.GetTempPath(), "transcribe-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var top = Path.Combine(stage, topDir);
            foreach (var (rel, content) in entries)
            {
                var file = Path.Combine(top, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, content);
            }

            Run(dest, stage, topDir);
        }
        finally
        {
            Provisioner.DeleteDirectoryTree(stage);
        }
    }

    /// <summary>Creates a .tar.gz whose root holds a single file (no top-level directory).</summary>
    public static void CreateFlat(string dest, string fileName, string content)
    {
        var stage = Path.Combine(Path.GetTempPath(), "transcribe-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stage);
            File.WriteAllText(Path.Combine(stage, fileName), content);
            Run(dest, stage, fileName);
        }
        finally
        {
            Provisioner.DeleteDirectoryTree(stage);
        }
    }

    private static void Run(string dest, string stage, string member)
    {
        var (rc, output) = SystemDetector.DefaultRunner(["tar", "-czf", dest, "-C", stage, member], null);
        if (rc != 0)
        {
            throw new InvalidOperationException($"tar failed: {output}");
        }
    }
}
