using System.Diagnostics.CodeAnalysis;

namespace Transcribe.Core;

/// <summary>Executable lookup on the system PATH.</summary>
public static class Executables
{
    /// <summary>
    /// First PATH entry containing an executable named <paramref name="name"/>, or
    /// <see langword="null"/>. The walk is platform-specific (the <c>.exe</c> suffix
    /// only exists on Windows), so the seam is excluded from coverage; its behavior
    /// is still exercised by the tests through the public callers.
    /// </summary>
    [ExcludeFromCodeCoverage]
    public static string? FindOnPath(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (OperatingSystem.IsWindows() && File.Exists(candidate + ".exe"))
            {
                return candidate + ".exe";
            }
        }

        return null;
    }
}
