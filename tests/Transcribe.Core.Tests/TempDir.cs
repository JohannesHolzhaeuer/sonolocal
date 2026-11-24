namespace Transcribe.Core.Tests;

/// <summary>A unique, self-cleaning directory under the system temp area.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir(string? sub = null)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "transcribe-tests", Guid.NewGuid().ToString("N"));
        if (sub is not null)
        {
            Path = System.IO.Path.Combine(Path, sub);
        }

        Directory.CreateDirectory(Path);
    }

    public string CreateFile(string relative, string content = "")
    {
        var full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
            // best-effort cleanup on CI
        }
    }
}
