using System.Diagnostics.CodeAnalysis;

namespace Transcribe.Core;

/// <summary>
/// Atomic JSON state writes: the content goes to a temporary file in the same
/// directory and is renamed over the target, so a crash never leaves a
/// half-written state file behind.
/// </summary>
internal static class AtomicWrite
{
    public static void Write(string finalPath, string content)
    {
        var tmp = Path.Combine(
            Path.GetDirectoryName(finalPath)!,
            $".{Path.GetFileNameWithoutExtension(finalPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, content);
            File.Move(tmp, finalPath, overwrite: true);
        }
        finally
        {
            DeleteQuiet(tmp);
        }
    }

    [ExcludeFromCodeCoverage] // best-effort: after a successful move the tmp file is already gone
    private static void DeleteQuiet(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // cleanup only; the original exception (if any) wins
        }
    }
}
