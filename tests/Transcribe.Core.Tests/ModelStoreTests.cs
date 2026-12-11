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
        Assert.Equal(Path.Combine(dir.Path, "models"), ModelStore.ModelsRoot(dir.Path));
        Assert.Equal(Path.Combine(dir.Path, "models", "whisper"), ModelStore.ModelDir(dir.Path, Whisper));
        var store = new ModelStore(dir.Path);
        Assert.Equal(dir.Path, store.BaseDir);
        Assert.Equal(Path.Combine(dir.Path, "models"), store.ModelsDir);
        Assert.Equal(Path.Combine(dir.Path, "models", "whisper", "ggml-base.bin"), store.ModelPath(Whisper));
        Assert.Equal(Path.Combine(dir.Path, "models", "llama", "Qwen3-8B-Q4_K_M.gguf"), store.ModelPath(Llama));
    }

    [Fact]
    public async Task EnsureAsync_UsesACustomModelsDirectory()
    {
        using var dir = new TempDir();
        var modelsDir = Path.Combine(dir.Path, "large-drive-models");
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, _, _) =>
            {
                File.WriteAllBytes(dest, [1, 2, 3]);
                return Task.FromResult("sha");
            },
            modelsDir: modelsDir);

        var path = await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(modelsDir, store.ModelsDir);
        Assert.Equal(Path.Combine(modelsDir, "whisper", "ggml-base.bin"), path);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task EnsureAsync_ReturnsExistingWithoutDownloading()
    {
        using var dir = new TempDir();
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, _, _, _) => throw new HttpRequestException("must not download"));
        var path = store.ModelPath(Whisper);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "model");

        Assert.Equal(path, await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EnsureAsync_DownloadsThroughPartAndRenames()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var store = new ModelStore(
            dir.Path,
            downloadFile: (uri, dest, _, _) =>
            {
                Assert.Equal(Whisper.DownloadUrl, uri);
                Assert.EndsWith("ggml-base.bin.part", dest);
                File.WriteAllBytes(dest, [1, 2, 3]);
                return Task.FromResult("sha");
            },
            milestone: milestones.Add);
        var path = await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(store.ModelPath(Whisper), path);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".part"));
        Assert.Contains("downloading model base (ggml-base.bin) ...", milestones);
    }

    [Fact]
    public async Task EnsureAsync_ResumesLeftoverPartFile()
    {
        using var dir = new TempDir();
        var milestones = new List<string>();
        var part = new ModelStore(dir.Path).ModelPath(Whisper) + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        File.WriteAllBytes(part, [9]);

        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, _, _) =>
            {
                File.WriteAllBytes(dest, [1]);
                return Task.FromResult("sha");
            },
            milestone: milestones.Add);
        var path = await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(path));
        Assert.False(File.Exists(part));
        Assert.Contains("resuming model download base at 1 B", milestones);
    }

    [Fact]
    public async Task EnsureAsync_DownloadFailureKeepsPartAndThrows()
    {
        using var dir = new TempDir();
        var part = new ModelStore(dir.Path).ModelPath(Whisper) + ".part";
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, _, _) =>
            {
                File.WriteAllBytes(dest, [9]);
                throw new HttpRequestException("offline");
            });
        var exc = await Assert.ThrowsAsync<ProvisionException>(() => store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("could not download model base (ggml-base.bin): offline", exc.Message);
        Assert.True(File.Exists(part));
        Assert.False(File.Exists(part[..^5]));
    }

    [Fact]
    public async Task EnsureAsync_ReportsProgressOnlyWhenIntegerPercentChanges()
    {
        using var dir = new TempDir();
        var reported = new List<double?>();
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, progress, _) =>
            {
                File.WriteAllBytes(dest, [1]);
                progress?.Invoke(0, 100);
                progress?.Invoke(1, 100);
                progress?.Invoke(1, 100);
                progress?.Invoke(50, 100);
                progress?.Invoke(100, 100);
                return Task.FromResult("sha");
            },
            progress: reported.Add);
        await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([0d, 1d, 50d, 100d], reported);
    }

    [Fact]
    public async Task EnsureAsync_ReportsNullOnceWhenTotalUnknown()
    {
        using var dir = new TempDir();
        var reported = new List<double?>();
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, progress, _) =>
            {
                File.WriteAllBytes(dest, [1]);
                progress?.Invoke(0, null);
                progress?.Invoke(10, null);
                return Task.FromResult("sha");
            },
            progress: reported.Add);
        await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);

                Assert.Equal([(double?)null], reported);
            }

            [Theory]
            [InlineData(100L)]
            [InlineData(null)]
            public async Task EnsureAsync_ReportsDetailedDownloadProgress(long? total)
            {
                using var dir = new TempDir();
                var reported = new List<ModelDownloadProgress>();
                var store = new ModelStore(
                    dir.Path,
                    downloadFile: (_, dest, progress, _) =>
                    {
                        File.WriteAllBytes(dest, [1]);
                        progress?.Invoke(50, total);
                        progress?.Invoke(50, total);
                        return Task.FromResult("sha");
                    },
                    downloadProgress: reported.Add);

                await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);

                var update = Assert.Single(reported);
                Assert.Same(Whisper, update.Model);
                Assert.Equal(50, update.BytesDownloaded);
                Assert.Equal(total, update.TotalBytes);
            }

            [Fact]
            public async Task EnsureAsync_DownloadsOnlyMissingSplitShards()
            {
                using var dir = new TempDir();
                var model = new ModelInfo(
                    "llama", "Qwen4", "org/repo", "Q4/model-00001-of-00002.gguf",
                    56f, 21f, 8f, 13f)
                {
                    AdditionalFiles = ["Q4/model-00002-of-00002.gguf"],
                };
                var store = new ModelStore(dir.Path);
                var main = store.ModelPath(model);
                Directory.CreateDirectory(Path.GetDirectoryName(main)!);
                File.WriteAllText(main, "first shard");
                var urls = new List<Uri>();
                store = new ModelStore(dir.Path, downloadFile: (uri, dest, _, _) =>
                {
                    urls.Add(uri);
                    File.WriteAllText(dest, "second shard");
                    return Task.FromResult("sha");
                });

                var path = await store.EnsureAsync(model, cancellationToken: TestContext.Current.CancellationToken);

                Assert.Equal(main, path);
                Assert.Equal(model.DownloadUrlFor(model.AdditionalFiles[0]), Assert.Single(urls));
                Assert.Equal("first shard", File.ReadAllText(main));
                Assert.Equal("second shard", File.ReadAllText(Path.Combine(dir.Path, "models", "llama", model.AdditionalFiles[0])));
                Assert.Equal(2, model.Files.Count);
            }

            [Fact]
            public async Task EnsureAsync_ChecksumMismatchDeletesPartAndThrows()
            {
                using var dir = new TempDir();
                var model = new ModelInfo(
                    "whisper", "base", "ggerganov/whisper.cpp", "ggml-base.bin", 0.074f, 1.0f, 0.2f, 0.03f, "", "abc123");
                var store = new ModelStore(
                    dir.Path,
                    downloadFile: (_, dest, _, _) =>
                    {
                        File.WriteAllBytes(dest, [1, 2, 3]);
                        return Task.FromResult("deadbeef");
                    });
                var part = store.ModelPath(model) + ".part";
                var exc = await Assert.ThrowsAsync<ProvisionException>(() => store.EnsureAsync(model, cancellationToken: TestContext.Current.CancellationToken));
                Assert.Contains("checksum mismatch for ggml-base.bin: expected abc123, got deadbeef", exc.Message);
                Assert.False(File.Exists(part));
                Assert.False(File.Exists(store.ModelPath(model)));
            }

            [Fact]
            public async Task EnsureAsync_ChecksumMatchMovesTheFile()
            {
                using var dir = new TempDir();
                var model = new ModelInfo(
                    "whisper", "base", "ggerganov/whisper.cpp", "ggml-base.bin", 0.074f, 1.0f, 0.2f, 0.03f, "", "abc123");
                var store = new ModelStore(
                    dir.Path,
                    downloadFile: (_, dest, _, _) =>
                    {
                        File.WriteAllBytes(dest, [1, 2, 3]);
                        return Task.FromResult("abc123");
                    });
                var path = await store.EnsureAsync(model, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal(store.ModelPath(model), path);
                Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
                Assert.False(File.Exists(path + ".part"));
            }
        }
