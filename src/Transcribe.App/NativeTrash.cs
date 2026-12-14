using Windows.Storage;

namespace Transcribe.App;

/// <summary>
/// Moves an existing directory to the Windows Recycle Bin (the default,
/// non-permanent <see cref="StorageFolder.DeleteAsync"/> option). Returns the
/// failure, or <see langword="null"/> on success.
/// </summary>
internal static class NativeTrash
{
    public static async Task<Exception?> MoveToTrashAsync(string path)
    {
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(path);
            await folder.DeleteAsync();
            return null;
        }
        catch (Exception exc)
        {
            return exc;
        }
    }
}
