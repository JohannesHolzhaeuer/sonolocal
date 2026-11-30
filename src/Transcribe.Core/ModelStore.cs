namespace Transcribe.Core;

/// <summary>
/// Downloads and caches the inference models under
/// <c>&lt;base&gt;/models/&lt;family&gt;/</c> (whisper <c>.bin</c>, llama
/// <c>.gguf</c>). Files are downloaded to a <c>.part</c> sibling and moved into
/// place, so a cached model is always complete and a failed download leaves no
/// half file behind. The download seam is injectable (no real network in tests).
/// </summary>
public sealed class ModelStore
{
    private readonly Provisioner.DownloadFile _downloadFile;
    private readonly Action<string> _milestone;
    private readonly Action<double?>? _progress;

    /// <summary>Base directory (e.g. <c>%APPDATA%\transcribe</c>).</summary>
    public string BaseDir { get; }

    public ModelStore(
        string baseDir,
        Provisioner.DownloadFile? downloadFile = null,
        Action<string>? milestone = null,
        Action<double?>? progress = null)
    {
        BaseDir = baseDir;
        _downloadFile = downloadFile ?? Provisioner.DefaultDownloadFile;
        _milestone = milestone ?? (_ => { });
        _progress = progress;
    }

    /// <summary>Directory the models of one family are cached in.</summary>
    public static string ModelDir(string baseDir, ModelInfo model) =>
        Path.Combine(baseDir, "models", model.Family);

    /// <summary>Path the model file is cached at (and created by <see cref="EnsureAsync"/>).</summary>
    public string ModelPath(ModelInfo model) => Path.Combine(ModelDir(BaseDir, model), model.File);

    /// <summary>
    /// Returns the cached path of the model, downloading it first when missing.
    /// The download may take a while for large models; milestones report it.
    /// </summary>
    public async Task<string> EnsureAsync(ModelInfo model, CancellationToken cancellationToken = default)
    {
        var path = ModelPath(model);
        if (File.Exists(path))
        {
            return path;
        }

        var dir = ModelDir(BaseDir, model);
        Directory.CreateDirectory(dir);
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
            _milestone($"downloading model {model.Name} ({model.File}) ...");
        }

        string sha256;
        try
        {
            sha256 = await _downloadFile(model.DownloadUrl, part, OnProgress(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            throw new ProvisionException($"could not download model {model.Name} ({model.File}): {exc.Message}");
        }

        Provisioner.VerifySha256(part, sha256, model.Sha256, model.File);
        File.Move(part, path);
        return path;
    }

    private Action<long, long?>? OnProgress()
    {
        if (_progress is not { } progress)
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
                    progress(null);
                }
            }
            else if (p != lastPercent)
            {
                lastPercent = p;
                progress(p);
            }
        };
    }
}
