using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class ModelStoreTests
{
    private static ModelInfo Whisper = new(
        "whisper", "base", "ggerganov/whisper.cpp", "ggml-base.bin", 0.074f, 1.0f, 0.2f, 0.03f);

    private static ModelInfo Llama = new(
        "llama", "Qwen3 8B", "Qwen/Qwen3-8B-GGUF", "Qwen3-8B-Q4_K_M.gguf", 8.0f, 7.0f, 8.0f, 60.0f);

    [Fact]
    public void ModelDir_And_ModelPath_UnderTheBaseDir()
    {
        using var dir = new TempDir();
        Assert.Equal(Path.Combine(dir.Path, "models", "whisper"), ModelStore.ModelDir(dir.Path, Whisper));
        var store = new ModelStore(dir.Path);
        Assert.Equal(Path.Combine(dir.Path, "models", "whisper", "ggml-base.bin"), store.ModelPath(Whisper));
        Assert.Equal(Path.Combine(dir.Path, "models", "llama", "Qwen3-8B-Q4_K_M.gguf"), store.ModelPath(Llama));
    }

    [Fact]
    public async Task EnsureAsync_ReturnsExistingWithoutDownloading()
    {
        using var dir = new TempDir();
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, _, _) => throw new HttpRequestException("must not download"));
        var path = store.ModelPath(Whisper);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "model");

        Assert.Equal(path, await store.EnsureAsync(Whisper));
    }

    [Fact]
    public async Task EnsureAsync_DownloadsThroughPartAndRenames()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var store = new ModelStore(
            dir.Path,
            downloadFile: (uri, dest, _) =>
            {
                Assert.Equal(Whisper.DownloadUrl, uri);
                Assert.EndsWith("ggml-base.bin.part", dest);
                File.WriteAllBytes(dest, [1, 2, 3]);
                return Task.FromResult("sha");
            },
            milestone: milestones.Add);
        var path = await store.EnsureAsync(Whisper);

        Assert.Equal(store.ModelPath(Whisper), path);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".part"));
        Assert.Contains("downloading model base (ggml-base.bin) ...", milestones);
    }

    [Fact]
    public async Task EnsureAsync_RemovesLeftoverPartFile()
    {
        using var dir = new TempDir();
        var part = new ModelStore(dir.Path).ModelPath(Whisper) + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        File.WriteAllBytes(part, [9]);

        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, _) =>
            {
                File.WriteAllBytes(dest, [1]);
                return Task.FromResult("sha");
            });
        var path = await store.EnsureAsync(Whisper);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(path));
        Assert.False(File.Exists(part));
    }

    [Fact]
    public async Task EnsureAsync_DownloadFailureDeletesPartAndThrows()
    {
        using var dir = new TempDir();
        var part = new ModelStore(dir.Path).ModelPath(Whisper) + ".part";
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, _) =>
            {
                File.WriteAllBytes(dest, [9]);
                throw new HttpRequestException("offline");
            });
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => store.EnsureAsync(Whisper));
        Assert.Contains("could not download model base (ggml-base.bin): offline", exc.Message);
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(part[..^5]));
    }
}
