using System.Globalization;

namespace Transcribe.Core;

/// <summary>
/// The speed and the time left of a byte-level download, estimated from the
/// progress snapshots <see cref="ModelStore"/> reports: the average over the
/// last <see cref="Window"/> (keeping at least the two newest snapshots, so
/// a slow stream whose snapshots lie further apart still yields a speed). A
/// snapshot with fewer bytes than the newest one starts a new download (the
/// next shard of a split model, a restart) and the estimate begins afresh.
/// </summary>
public sealed class DownloadRate
{
    /// <summary>How much of the recent past the speed is averaged over.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private readonly Queue<(long Bytes, DateTimeOffset At)> _samples = new();
    private long _bytes;
    private long? _total;
    private DateTimeOffset _lastAt;

    /// <summary>The bytes of the newest snapshot.</summary>
    public long Bytes => _bytes;

    /// <summary>The total size of the newest snapshot (<see langword="null"/> = unknown).</summary>
    public long? Total => _total;

    /// <summary>
    /// Adds a snapshot (<see cref="ModelDownloadProgress.At"/>, or now when it
    /// carries no time).
    /// </summary>
    public void Update(ModelDownloadProgress progress) =>
        Update(progress.BytesDownloaded, progress.TotalBytes, progress.At ?? DateTimeOffset.Now);

    /// <summary>Adds a snapshot: <paramref name="bytes"/> of <paramref name="total"/> (null = unknown) at <paramref name="at"/>.</summary>
    public void Update(long bytes, long? total, DateTimeOffset at)
    {
        if (_samples.Count > 0 && bytes < _bytes)
        {
            _samples.Clear();
        }

        _samples.Enqueue((bytes, at));
        while (_samples.Count > 2 && at - _samples.Peek().At > Window)
        {
            _samples.Dequeue();
        }

        _bytes = bytes;
        _total = total;
        _lastAt = at;
    }

    /// <summary>Forgets the snapshots: the next one begins a new estimate (nothing is known before its successor).</summary>
    public void Clear()
    {
        _samples.Clear();
        _bytes = 0;
        _total = null;
    }

    /// <summary>
    /// The speed in bytes per second over the window (<see langword="null"/>
    /// before two snapshots with time between them).
    /// </summary>
    public double? BytesPerSecond
    {
        get
        {
            if (_samples.Count < 2)
            {
                return null;
            }

            var seconds = (_lastAt - _samples.Peek().At).TotalSeconds;
            return seconds > 0 ? (_bytes - _samples.Peek().Bytes) / seconds : null;
        }
    }

    /// <summary>
    /// The time until the total is reached at the current speed (<see
    /// langword="null"/> without a total or without a speed, i.e. while the
    /// download is stalled).
    /// </summary>
    public TimeSpan? Remaining =>
        _total is { } total && BytesPerSecond is { } speed && speed > 0
            ? TimeSpan.FromSeconds(Math.Max(0, total - _bytes) / speed)
            : null;

    /// <summary>
    /// The download's line for the display, e.g. "412.3 MB / 9.0 GB (4 %) ·
    /// 4.2 MB/s · 34 min 10 s left": the bytes (with the total and the
    /// percentage once the size is known), then the speed and the time left
    /// once they are estimated.
    /// </summary>
    public string Describe()
    {
        var inv = CultureInfo.InvariantCulture;
        var text = Provisioner.HumanSize(_bytes);
        if (_total is { } total && Provisioner.Percent(_bytes, total) is { } percent)
        {
            text += $" / {Provisioner.HumanSize(total)} ({percent.ToString(inv)} %)";
        }

        if (BytesPerSecond is { } speed)
        {
            text += $" · {Provisioner.HumanSize((long)Math.Round(speed))}/s";
            if (Remaining is { } left)
            {
                text += $" · {RunTimer.Format(left.TotalSeconds)} left";
            }
        }

        return text;
    }
}
