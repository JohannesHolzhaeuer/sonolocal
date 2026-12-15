namespace Transcribe.Core;

/// <summary>
/// The byte-level progress of one model download at a moment (<see cref="At"/>):
/// the bytes received so far and the file's total size (<see langword="null"/>
/// when the server does not tell). Reported on every percent change and at
/// least once a second in between, so the speed and the time left can be
/// estimated (<see cref="DownloadRate"/>).
/// </summary>
public sealed record ModelDownloadProgress(ModelInfo Model, long BytesDownloaded, long? TotalBytes, DateTimeOffset? At = null);

/// <summary>
/// Downloads and caches the inference models under
/// <c>&lt;models&gt;/&lt;family&gt;/</c> (whisper <c>.bin</c>, llama <c>.gguf</c>).
/// The default model root is <c>&lt;base&gt;/models</c>; a custom root can be
/// supplied for machines where the application-data drive has too little space.
/// Files are downloaded to a <c>.part</c> sibling and moved into place only
/// after the complete response arrives, so a cached model is always complete.
/// Transient failures retry automatically and preserve the partial file; a
/// later run resumes it with an HTTP range request. A checksum mismatch deletes
/// the bad partial and starts afresh. The download seam is injectable (no real
/// network in tests).
/// </summary>
public sealed class ModelStore
{
    /// <summary>Initial attempt plus two automatic resumes after a transient failure.</summary>
    public const int MaxDownloadAttempts = 3;

    /// <summary>
    /// How often the byte-level progress (<see cref="ModelDownloadProgress"/>)
    /// is reported between two percent changes at the least: a large model
    /// takes minutes per percent, and the speed and the time left are
    /// estimated from the snapshots' times.
    /// </summary>
    public static readonly TimeSpan SnapshotInterval = TimeSpan.FromSeconds(1);

    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly Action<string> _milestone;
    private readonly Action<double?>? _progress;
    private readonly Action<ModelDownloadProgress>? _downloadProgress;
    private readonly Func<TimeSpan, CancellationToken, Task> _retryDelay;
    private readonly Func<DateTimeOffset> _now;

    /// <summary>Base directory (e.g. <c>%APPDATA%\transcribe</c>).</summary>
    public string BaseDir { get; }

    /// <summary>Root directory containing the per-family model directories.</summary>
    public string ModelsDir { get; }

    public ModelStore(
        string baseDir,
        Provisioner.DownloadFile? downloadFile = null,
        Action<string>? milestone = null,
        Action<double?>? progress = null,
        string? modelsDir = null,
        Action<ModelDownloadProgress>? downloadProgress = null,
        Func<TimeSpan, CancellationToken, Task>? retryDelay = null,
        Func<DateTimeOffset>? now = null)
    {
        BaseDir = baseDir;
        ModelsDir = modelsDir ?? ModelsRoot(baseDir);
        _downloadFile = downloadFile ?? Provisioner.DefaultDownloadFile;
        _milestone = milestone ?? (_ => { });
        _progress = progress;
        _downloadProgress = downloadProgress;
        _retryDelay = retryDelay ?? Task.Delay;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    /// <summary>The default model root below an application base directory.</summary>
    public static string ModelsRoot(string baseDir) => Path.Combine(baseDir, "models");

    /// <summary>Directory the models of one family are cached in by default.</summary>
    public static string ModelDir(string baseDir, ModelInfo model) =>
        Path.Combine(ModelsRoot(baseDir), model.Family);

    /// <summary>Path the model file is cached at (and created by <see cref="EnsureAsync"/>).</summary>
    public string ModelPath(ModelInfo model) => Path.Combine(ModelsDir, model.Family, model.File);

    /// <summary>
    /// Returns the cached path of the model, downloading it first when missing.
    /// The download may take a while for large models; milestones report it.
    /// </summary>
    public async Task<string> EnsureAsync(ModelInfo model, CancellationToken cancellationToken = default)
    {
        foreach (var file in model.Files)
        {
            var path = Path.Combine(ModelsDir, model.Family, file);
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var part = path + ".part";
            if (File.Exists(part))
            {
                var existing = new FileInfo(part).Length;
                if (existing > 0)
                {
                    _milestone($"resuming model download {model.Name} at {Provisioner.HumanSize(existing)}");
                }
            }
            else
            {
                _milestone($"downloading model {model.Name} ({file}) ...");
            }

            string sha256;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    sha256 = await _downloadFile(
                        model.DownloadUrlFor(file), part, OnProgress(model), cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                catch (Exception exc) when (
                    IsTransientDownloadError(exc) && attempt < MaxDownloadAttempts)
                {
                    var existing = File.Exists(part) ? new FileInfo(part).Length : 0;
                    _milestone(
                        $"model download {model.Name} interrupted ({exc.Message}); " +
                        $"restarting at {Provisioner.HumanSize(existing)} " +
                        $"(attempt {attempt + 1}/{MaxDownloadAttempts}) ...");
                    await _retryDelay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exc)
                {
                    throw new ProvisionException(
                        $"could not download model {model.Name} ({file}): {exc.Message} " +
                        $"(download attempt {attempt}/{MaxDownloadAttempts}); " +
                        "retry to resume the partial file");
                }
            }

            Provisioner.VerifySha256(part, sha256, file == model.File ? model.Sha256 : null, file);
            File.Move(part, path, overwrite: true);
            Provisioner.TryDelete(part + ".etag");
        }

        return ModelPath(model);
    }

    private static bool IsTransientDownloadError(Exception exc) =>
        exc is HttpRequestException or IOException or TimeoutException or OperationCanceledException;

    private Action<long, long?>? OnProgress(ModelInfo model)
    {
        if (_progress is null && _downloadProgress is null)
        {
            return null;
        }

        int? lastPercent = null;
        var reportedNull = false;
        DateTimeOffset lastSnapshot = default; // set by the first report, which always happens
        return (done, total) =>
        {
            var at = _now();
            var percent = Provisioner.Percent(done, total);
            var changed = percent is { } p ? p != lastPercent : !reportedNull;
            if (changed)
            {
                if (percent is { } value)
                {
                    lastPercent = value;
                }
                else
                {
                    reportedNull = true;
                }

                _progress?.Invoke(percent);
            }

            // the byte-level snapshot: on every percent change and at least
            // once per <see cref="SnapshotInterval"/> in between
            if (changed || at - lastSnapshot >= SnapshotInterval)
            {
                lastSnapshot = at;
                _downloadProgress?.Invoke(new ModelDownloadProgress(model, done, total, at));
            }
        };
    }
}
