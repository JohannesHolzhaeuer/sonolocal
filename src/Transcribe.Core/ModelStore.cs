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
    private readonly Func<Uri, string, Action<long>?, Task<string>> _downloadFile;
    private readonly Action<string> _milestone;

    /// <summary>Base directory (e.g. <c>%APPDATA%\transcribe</c>).</summary>
    public string BaseDir { get; }

    public ModelStore(
        string baseDir,
        Func<Uri, string, Action<long>?, Task<string>>? downloadFile = null,
        Action<string>? milestone = null)
    {
        BaseDir = baseDir;
        _downloadFile = downloadFile ?? Provisioner.DefaultDownloadFile;
        _milestone = milestone ?? (_ => { });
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
    public async Task<string> EnsureAsync(ModelInfo model)
    {
        var path = ModelPath(model);
        if (File.Exists(path))
        {
            return path;
        }

        var dir = ModelDir(BaseDir, model);
        Directory.CreateDirectory(dir);
        var part = path + ".part";
        Provisioner.TryDelete(part); // leftover of a failed attempt
        _milestone($"downloading model {model.Name} ({model.File}) ...");
        try
        {
            await _downloadFile(model.DownloadUrl, part, null).ConfigureAwait(false);
        }
        catch (Exception exc)
        {
            Provisioner.TryDelete(part);
            throw new ProvisionException($"could not download model {model.Name} ({model.File}): {exc.Message}");
        }

        File.Move(part, path);
        return path;
    }
}
