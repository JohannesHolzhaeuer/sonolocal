using Windows.Storage;

namespace Transcribe.App;

/// <summary>
/// Moves an existing file or directory to the Windows Recycle Bin (the
/// default, non-permanent <see cref="IStorageItem.DeleteAsync"/> option).
/// Returns the failure, or <see langword="null"/> on success.
/// </summary>
internal static class NativeTrash
{
    public static async Task<Exception?> MoveToTrashAsync(string path)
    {
        try
        {
            // the whole recording directory on delete, the generated files one by one on reset
            if (File.Exists(path))
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                await file.DeleteAsync();
            }
            else
            {
                var folder = await StorageFolder.GetFolderFromPathAsync(path);
                await folder.DeleteAsync();
            }

            return null;
        }
        catch (Exception exc)
        {
            return exc;
        }
    }
}
