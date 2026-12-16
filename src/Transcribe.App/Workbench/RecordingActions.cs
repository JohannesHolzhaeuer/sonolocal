using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Transcribe.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Transcribe.App.Workbench;

/// <summary>
/// The actions the library and the detail view share: opening a recording's
/// folder or a file, sharing its summary to OneNote, making sure the card
/// image and the PDF exist, and loading the card image for display.
/// </summary>
internal static class RecordingActions
{
    /// <summary>Opens the recording's folder in Explorer (created when missing).</summary>
    public static void OpenFolder(LibraryEntry entry)
    {
        Directory.CreateDirectory(entry.DirectoryPath);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{entry.DirectoryPath}\"") { UseShellExecute = true });
    }

    /// <summary>Opens a file with its default app.</summary>
    public static void OpenFile(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    /// <summary>
    /// Renders the card image and the PDF when they are missing or older
    /// than the card (e.g. the WebView2 runtime was not available at
    /// processing time). Returns a status line for the UI (empty when
    /// everything was in place or was rendered now).
    /// </summary>
    public static async Task<string> EnsureCardOutputsAsync(LibraryEntry entry)
    {
        if (!File.Exists(entry.CardPath))
        {
            return "This recording has no summary card.";
        }

        if (OutputsCurrent(entry))
        {
            return "";
        }

        await CardImageRenderer.RenderAsync(entry.CardPath, entry.ImagePath, entry.PdfPath, static _ => { }, CancellationToken.None);
        return "Rendered the summary card image and the PDF.";
    }

    /// <summary>True when the card image and the PDF exist and are not older than the card.</summary>
    public static bool OutputsCurrent(LibraryEntry entry) =>
        File.Exists(entry.ImagePath)
        && File.Exists(entry.PdfPath)
        && File.GetLastWriteTimeUtc(entry.ImagePath) >= File.GetLastWriteTimeUtc(entry.CardPath)
        && File.GetLastWriteTimeUtc(entry.PdfPath) >= File.GetLastWriteTimeUtc(entry.CardPath);

    /// <summary>
    /// Copies the summary for OneNote: a summary card as its picture
    /// (<c>summary.png</c>; OneNote inserts a picture from the clipboard - it
    /// does not fetch an image out of HTML), a plain summary as text. The user
    /// switches to OneNote and pastes it there (Ctrl+V); the detail view says
    /// so in a hint next to the button, so a successful copy shows nothing.
    /// Returns the error message when the copy failed, <see langword="null"/>
    /// otherwise.
    /// </summary>
    public static async Task<string?> ShareOneNoteAsync(LibraryEntry entry)
    {
        try
        {
            await CopySummaryAsync(entry);
            return null;
        }
        catch (Exception error)
        {
            return $"Could not copy the summary to the clipboard: {error.Message}";
        }
    }

    /// <summary>
    /// Copies the summary to the clipboard: the picture of a summary card
    /// (rendered first when missing), the text of a plain summary.
    /// </summary>
    private static async Task CopySummaryAsync(LibraryEntry entry)
    {
        var data = new DataPackage();
        if (File.Exists(entry.CardPath))
        {
            // the picture as it is (an older one is still the card; the detail
            // view renders it again when it is stale) - rendered only when
            // missing, and the text is copied instead when that fails
            if (!File.Exists(entry.ImagePath))
            {
                try
                {
                    await CardImageRenderer.RenderAsync(entry.CardPath, entry.ImagePath, entry.PdfPath, static _ => { }, CancellationToken.None);
                }
                catch (Exception)
                {
                    // no picture to paste: the text is pasted instead
                }
            }

            if (File.Exists(entry.ImagePath))
            {
                var picture = await StorageFile.GetFileFromPathAsync(entry.ImagePath);
                // a bitmap is what OneNote inserts with Ctrl+V (it does not
                // fetch an image out of HTML)
                data.SetBitmap(RandomAccessStreamReference.CreateFromFile(picture));
                Clipboard.SetContent(data);
                Clipboard.Flush(); // stays on the clipboard after the app closes
                return;
            }
        }

        data.SetText(await File.ReadAllTextAsync(entry.SummaryPath));
        Clipboard.SetContent(data);
        Clipboard.Flush();
    }

    /// <summary>
    /// The card image decoded from memory (so the file stays writable for
    /// the next run) at the display width <paramref name="width"/> logical
    /// pixels; <see langword="null"/> when it does not exist or cannot be
    /// read.
    /// </summary>
    public static async Task<BitmapImage?> LoadImageAsync(string? path, int width)
    {
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var bytes = await Task.Run(() => File.ReadAllBytes(path));
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = width,
                DecodePixelType = DecodePixelType.Logical,
            };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (Exception)
        {
            // the picture is a bonus: a tile without it stays usable
            return null;
        }
    }
}
