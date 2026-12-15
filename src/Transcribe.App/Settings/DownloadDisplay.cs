using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// A section's download display: its progress bar shows the download's exact
/// progress (it spins while the server does not tell the size) and its text
/// line the bytes, the percentage, the speed and the time left (estimated by
/// <see cref="DownloadRate"/> from the snapshots' times). Another download
/// (another file, a retry) begins with a fresh estimate.
/// </summary>
internal sealed class DownloadDisplay(ProgressBar bar, TextBlock text)
{
    private readonly DownloadRate _rate = new();
    private string _what = "";

    /// <summary>
    /// Shows a snapshot of the download of <paramref name="what"/>: the bytes
    /// received so far of <paramref name="total"/> (null = unknown).
    /// </summary>
    public void Show(string what, long done, long? total)
    {
        if (what != _what)
        {
            _what = what;
            _rate.Clear();
        }

        _rate.Update(done, total, DateTimeOffset.Now);
        var percent = Provisioner.Percent(done, total);
        bar.IsIndeterminate = percent is null;
        bar.Value = percent ?? 0;
        text.Text = $"Downloading {what}: {_rate.Describe()}";
    }

    /// <summary>
    /// The download ended and the action continues (extracting, building,
    /// checking): the bar spins again until the action reports.
    /// </summary>
    public void Stop()
    {
        _rate.Clear();
        bar.IsIndeterminate = true;
    }
}
