namespace Transcribe.Core;

/// <summary>The byte-level progress of one model download.</summary>
public sealed record ModelDownloadProgress(ModelInfo Model, long BytesDownloaded, long? TotalBytes);

/// <summary>
/// Downloads and caches the inference models under
/// <c>&lt;models&gt;/&lt;family&gt;/</c> (whisper <c>.bin</c>, llama <c>.gguf</c>).
/// The default model root is <c>&lt;base&gt;/models</c>; a custom root can be
/// supplied for machines where the application-data drive has too little space.
/// Files are downloaded to a <c>.part</c> sibling and moved into place, so a
/// cached model is always complete and a failed download leaves no half file
/// behind. The download seam is injectable (no real network in tests).
/// </summary>
public sealed class ModelStore
{
    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly Action<string> _milestone;
    private readonly Action<double?>? _progress;
    private readonly Action<ModelDownloadProgress>? _downloadProgress;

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
        Action<ModelDownloadProgress>? downloadProgress = null)
    {
        BaseDir = baseDir;
        ModelsDir = modelsDir ?? ModelsRoot(baseDir);
        _downloadFile = downloadFile ?? Provisioner.DefaultDownloadFile;
        _milestone = milestone ?? (_ => { });
        _progress = progress;
        _downloadProgress = downloadProgress;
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
            if (File.Exists(path))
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
            try
            {
                sha256 = await _downloadFile(model.DownloadUrlFor(file), part, OnProgress(model), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exc)
            {
                throw new ProvisionException($"could not download model {model.Name} ({file}): {exc.Message}");
            }

            Provisioner.VerifySha256(part, sha256, file == model.File ? model.Sha256 : null, file);
            File.Move(part, path);
        }

        return ModelPath(model);
    }

    private Action<long, long?>? OnProgress(ModelInfo model)
    {
        if (_progress is null && _downloadProgress is null)
        {
            return null;
        }

        int? lastPercent = null;
        var reportedNull = false;
        return (done, total) =>
        {
            var percent = Provisioner.Percent(done, total);
            if (percent is not { } p)
            {
                if (!reportedNull)
                {
                    reportedNull = true;
                    _progress?.Invoke(null);
                    _downloadProgress?.Invoke(new ModelDownloadProgress(model, done, total));
                }
            }
            else if (p != lastPercent)
            {
                lastPercent = p;
                _progress?.Invoke(p);
                _downloadProgress?.Invoke(new ModelDownloadProgress(model, done, total));
            }
        };
    }
}
