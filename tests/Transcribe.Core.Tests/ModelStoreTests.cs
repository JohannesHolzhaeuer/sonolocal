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
    public async Task EnsureAsync_AnEmptyCachedModelIsDownloadedAgain()
    {
        using var dir = new TempDir();
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, _, _) =>
            {
                File.WriteAllBytes(dest, [1, 2, 3]);
                return Task.FromResult("sha");
            });
        var path = store.ModelPath(Whisper);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);

        Assert.Equal(path, await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".part"));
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
                File.WriteAllText(dest + ".etag", "\"v1\"");
                return Task.FromResult("sha");
            },
            milestone: milestones.Add);
        var path = await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(store.ModelPath(Whisper), path);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".part"));
        Assert.False(File.Exists(path + ".part.etag"));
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
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var milestones = new List<string>();
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, _, _) =>
            {
                attempts++;
                if (attempts > 1) // the first failure happens before any bytes arrive
                {
                    File.WriteAllBytes(dest, [9]);
                }

                throw new HttpRequestException("offline");
            },
            milestone: milestones.Add,
            retryDelay: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var exc = await Assert.ThrowsAsync<ProvisionException>(() => store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("could not download model base (ggml-base.bin): offline", exc.Message);
        Assert.Contains("download attempt 3/3", exc.Message);
        Assert.Contains("retry to resume", exc.Message);
        Assert.Equal(ModelStore.MaxDownloadAttempts, attempts);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], delays);
        Assert.Contains(milestones, line => line.Contains("restarting at 0 B (attempt 2/3)", StringComparison.Ordinal));
        Assert.Contains(milestones, line => line.Contains("restarting at 1 B (attempt 3/3)", StringComparison.Ordinal));
        Assert.True(File.Exists(part));
        Assert.False(File.Exists(part[..^5]));
    }

    [Fact]
    public async Task EnsureAsync_TransientFailuresRestartAndEventuallySucceed()
    {
        using var dir = new TempDir();
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var milestones = new List<string>();
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, _, _) =>
            {
                attempts++;
                File.WriteAllBytes(dest, [9]);
                if (attempts == 1)
                {
                    throw new HttpRequestException("connection lost");
                }

                if (attempts == 2)
                {
                    throw new OperationCanceledException("stalled response");
                }

                File.WriteAllBytes(dest, [1, 2]);
                return Task.FromResult("sha");
            },
            milestone: milestones.Add,
            retryDelay: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var path = await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3, attempts);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], delays);
        Assert.Equal([1, 2], File.ReadAllBytes(path));
        Assert.Contains("connection lost", milestones[1]);
        Assert.Contains("stalled response", milestones[2]);
        Assert.All(milestones.Skip(1), line => Assert.Contains("restarting at 1 B", line));
    }

    [Fact]
    public async Task EnsureAsync_NonTransientFailureDoesNotRetry()
    {
        using var dir = new TempDir();
        var attempts = 0;
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, _, _, _) =>
            {
                attempts++;
                throw new InvalidOperationException("bad destination");
            });

        var exc = await Assert.ThrowsAsync<ProvisionException>(() => store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(1, attempts);
        Assert.Contains("bad destination", exc.Message);
        Assert.Contains("download attempt 1/3", exc.Message);
        Assert.False(File.Exists(store.ModelPath(Whisper) + ".part"));
    }

    [Fact]
    public async Task EnsureAsync_UserCancellationStopsWithoutRetryAndKeepsThePartialFile()
    {
        using var dir = new TempDir();
        using var cts = new CancellationTokenSource();
        var attempts = 0;
        var store = new ModelStore(
            dir.Path,
            downloadFile: (_, dest, _, _) =>
            {
                attempts++;
                File.WriteAllBytes(dest, [9]);
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            },
            retryDelay: (_, _) => throw new InvalidOperationException("a cancelled download must not wait to retry"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.EnsureAsync(Whisper, cancellationToken: cts.Token));

        Assert.Equal(1, attempts);
        Assert.Equal([9], File.ReadAllBytes(store.ModelPath(Whisper) + ".part"));
        Assert.False(File.Exists(store.ModelPath(Whisper)));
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
            public async Task EnsureAsync_ReportsAByteSnapshotEverySecondBetweenPercentChanges()
            {
                using var dir = new TempDir();
                var reported = new List<ModelDownloadProgress>();
                var clock = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
                var start = clock;
                var store = new ModelStore(
                    dir.Path,
                    downloadFile: (_, dest, progress, _) =>
                    {
                        File.WriteAllBytes(dest, [1]);
                        progress?.Invoke(0, 1000); // the first snapshot
                        progress?.Invoke(5, 1000); // the same percent right away: too soon
                        clock += TimeSpan.FromMilliseconds(600);
                        progress?.Invoke(10, 1000); // 1 %: a new percent reports at once
                        clock += TimeSpan.FromMilliseconds(200);
                        progress?.Invoke(11, 1000); // too soon
                        clock += TimeSpan.FromMilliseconds(900);
                        progress?.Invoke(12, 1000); // 1.1 s after the last report: reports
                        clock += TimeSpan.FromMilliseconds(300);
                        progress?.Invoke(13, 1000); // too soon
                        clock += TimeSpan.FromMilliseconds(900);
                        progress?.Invoke(14, 1000); // 1.2 s: reports
                        clock += TimeSpan.FromMilliseconds(100);
                        progress?.Invoke(150, 1000); // 15 %: reports although just reported
                        return Task.FromResult("sha");
                    },
                    downloadProgress: reported.Add,
                    now: () => clock);

                await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);

                Assert.Equal([0, 10, 12, 14, 150], reported.Select(r => r.BytesDownloaded));
                Assert.Equal(
                    [start, start + TimeSpan.FromMilliseconds(600), start + TimeSpan.FromMilliseconds(1700),
                     start + TimeSpan.FromMilliseconds(2900), start + TimeSpan.FromMilliseconds(3000)],
                    reported.Select(r => r.At));
                Assert.All(reported, r => Assert.Equal(1000, r.TotalBytes));
            }

            [Fact]
            public async Task EnsureAsync_ReportsADownloadOfUnknownSizeOnceASecond()
            {
                using var dir = new TempDir();
                var reported = new List<ModelDownloadProgress>();
                var percents = new List<double?>();
                var clock = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
                var store = new ModelStore(
                    dir.Path,
                    downloadFile: (_, dest, progress, _) =>
                    {
                        File.WriteAllBytes(dest, [1]);
                        progress?.Invoke(0, null);
                        clock += TimeSpan.FromMilliseconds(500);
                        progress?.Invoke(10, null); // too soon
                        clock += TimeSpan.FromMilliseconds(700);
                        progress?.Invoke(20, null); // 1.2 s: reports
                        return Task.FromResult("sha");
                    },
                    progress: percents.Add,
                    downloadProgress: reported.Add,
                    now: () => clock);

                await store.EnsureAsync(Whisper, cancellationToken: TestContext.Current.CancellationToken);

                Assert.Equal([0, 20], reported.Select(r => r.BytesDownloaded));
                Assert.All(reported, r => Assert.Null(r.TotalBytes));
                Assert.Equal([null], percents); // the percent is unknown: told once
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

            [Fact]
            public async Task EnsureAsync_ChecksASearchedModelsShardsAgainstTheHubsHashes()
            {
                using var dir = new TempDir();
                var model = new ModelInfo(
                    "llama", "M", "o/r", "M-00001-of-00002.gguf", 8f, 7f, 8f, 60f, "Hugging Face: o/r")
                {
                    Revision = "abc",
                    AdditionalFiles = ["M-00002-of-00002.gguf"],
                    Hashes = new Dictionary<string, string> { ["M-00001-of-00002.gguf"] = "one", ["M-00002-of-00002.gguf"] = "two" },
                };
                var urls = new List<Uri?>();
                var store = new ModelStore(
                    dir.Path,
                    downloadFile: (url, dest, _, _) =>
                    {
                        urls.Add(url);
                        File.WriteAllBytes(dest, [1]);
                        return Task.FromResult(dest.EndsWith("00001-of-00002.gguf.part", StringComparison.Ordinal) ? "one" : "nope");
                    });

                var exc = await Assert.ThrowsAsync<ProvisionException>(
                    () => store.EnsureAsync(model, cancellationToken: TestContext.Current.CancellationToken));

                Assert.Contains("checksum mismatch for M-00002-of-00002.gguf: expected two, got nope", exc.Message);
                Assert.Equal(
                [
                    new Uri("https://huggingface.co/o/r/resolve/abc/M-00001-of-00002.gguf"),
                    new Uri("https://huggingface.co/o/r/resolve/abc/M-00002-of-00002.gguf"),
                ], urls);
                Assert.True(File.Exists(store.ModelPath(model))); // the first shard passed
            }

            [Fact]
            public async Task EnsureAsync_ASearchedModelWithoutListedHashesIsNotChecked()
            {
                using var dir = new TempDir();
                var model = new ModelInfo("llama", "M", "o/r", "M.gguf", 1f, 1f, 1f, 1f) { Revision = "abc" };
                var store = new ModelStore(
                    dir.Path,
                    downloadFile: (_, dest, _, _) =>
                    {
                        File.WriteAllBytes(dest, [1]);
                        return Task.FromResult("whatever");
                    });

                var path = await store.EnsureAsync(model, cancellationToken: TestContext.Current.CancellationToken);

                Assert.True(File.Exists(path));
            }
        }
