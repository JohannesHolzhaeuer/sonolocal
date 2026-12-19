using Microsoft.UI.Xaml.Controls;

namespace Sonolocal.App;

/// <summary>
/// Shows the app's content dialogs one at a time. A window takes a single open
/// <see cref="ContentDialog"/>: <see cref="ContentDialog.ShowAsync"/> fails
/// when one is open already, and from an event handler that failure takes the
/// app down (a stowed exception). A dialog requested while one is open - the
/// speaker-naming dialog of a run that reaches its step under an open
/// confirmation, or a tile button invoked behind a dialog by an accessibility
/// tool - waits until the open dialog is closed.
/// </summary>
public static class Dialogs
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>
    /// Shows <paramref name="dialog"/> once no other content dialog is open
    /// and returns its result. <paramref name="cancellationToken"/> ends the
    /// wait of a queued dialog (an open dialog is closed by its owner).
    /// </summary>
    public static async Task<ContentDialogResult> ShowAsync(
        ContentDialog dialog, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await dialog.ShowAsync();
        }
        finally
        {
            Gate.Release();
        }
    }
}
