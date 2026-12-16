namespace Transcribe.Core;

/// <summary>
/// The clock of a processing run for the processing view: the time elapsed
/// since the run started and the estimate of what is left - the estimated
/// duration of every step the run still has to do (see <see
/// cref="ProcessingEstimate"/>), where the step that runs gives way to its
/// real pace as it goes: its estimate counts down, and once the step reports
/// its progress (<see cref="StepProgress"/>) the time it took for the
/// progress it made projects its end - a step that runs slower than
/// estimated does not look finished the moment its estimate is over. The
/// steps after it keep their estimates, scaled by the run's pace factor (see
/// <see cref="MaxPaceFactor"/>): a machine that runs a step slower than the
/// estimates assume runs the others slower too. A step that starts without
/// being the next estimated one (a step whose output already existed and that
/// only gets skipped, or one that was not estimated) takes no estimate away.
/// The run ends with <see cref="Finish"/>: what never ran is not estimated
/// anymore.
/// </summary>
public sealed class RunTimer
{
    /// <summary>
    /// How much slower than their estimates the steps after a slow step are
    /// assumed to be at most: a step's slowdown is only partly the run's (a
    /// long transcript slows the generation of the correction, which the
    /// summary does not have), and a clock that is far too high is as wrong
    /// as one that is far too low.
    /// </summary>
    public const double MaxPaceFactor = 5.0;

    private readonly Queue<(ProcessingStep Step, double EstimateSeconds)> _pending;
    private (ProcessingStep Step, double EstimateSeconds, DateTimeOffset Started)? _running;
    private DateTimeOffset? _started;

    // the running step's progress reports: its first and its newest one -
    // the step's pace between them projects its end
    private (double FirstFraction, DateTimeOffset FirstAt, double LastFraction, DateTimeOffset LastAt)? _progress;

    // the estimated steps that are over: the sum of their estimates and of
    // their real durations (the run's pace factor)
    private double _estimatedDone;
    private double _actualDone;

    /// <param name="steps">The estimated steps in the order the run executes them (their estimates in seconds).</param>
    public RunTimer(IEnumerable<(ProcessingStep Step, double EstimateSeconds)> steps) =>
        _pending = new Queue<(ProcessingStep, double)>(steps);

    /// <summary>Starts the clock (<see langword="null"/> keeps a started clock: a retried run continues to count).</summary>
    public void Start(DateTimeOffset now) => _started ??= now;

    /// <summary>Whether the clock was started.</summary>
    public bool IsStarted => _started is not null;

    /// <summary>
    /// The step <paramref name="step"/> starts running: the step that ran so
    /// far is over (its real duration counts for the run's pace; its estimate
    /// no longer counts); the step becomes the running one when it is the
    /// next estimated one.
    /// </summary>
    public void StepStarted(ProcessingStep step, DateTimeOffset now)
    {
        if (_running is { } running)
        {
            _estimatedDone += running.EstimateSeconds;
            _actualDone += (now - running.Started).TotalSeconds;
        }

        _running = null;
        _progress = null;
        if (_pending.Count > 0 && _pending.Peek().Step == step)
        {
            var next = _pending.Dequeue();
            _running = (step, next.EstimateSeconds, now);
        }
    }

    /// <summary>
    /// The running step reports its progress: <paramref name="percent"/> of
    /// it is done (0..100; more counts as all of it). The reports pace the
    /// step (see <see cref="ProjectedEnd"/>); without a value (the step does
    /// not tell, e.g. while the model loads) or at 0 the step has no pace.
    /// </summary>
    public void StepProgress(double? percent, DateTimeOffset now)
    {
        if (percent is null || percent <= 0)
        {
            _progress = null;
            return;
        }

        var fraction = Math.Clamp(percent.Value, 0, 100) / 100.0;
        _progress = _progress is { } progress
            ? (progress.FirstFraction, progress.FirstAt, fraction, now)
            : (fraction, now, fraction, now);
    }

    /// <summary>The run ended: the running step is over and nothing is estimated anymore.</summary>
    public void Finish()
    {
        _running = null;
        _progress = null;
        _pending.Clear();
    }

    /// <summary>The seconds since the run started (0 before).</summary>
    public double ElapsedSeconds(DateTimeOffset now) =>
        _started is { } started ? Math.Max(0, (now - started).TotalSeconds) : 0;

    /// <summary>
    /// The estimated seconds left: what is left of the running step - its
    /// estimate (scaled by the run's pace factor) less the time it runs
    /// already, or the time to its projected end when that is more - plus
    /// the scaled estimates of the steps after it.
    /// </summary>
    public double RemainingSeconds(DateTimeOffset now)
    {
        var factor = PaceFactor();
        var remaining = _pending.Sum(step => step.EstimateSeconds * factor);
        if (_running is { } running)
        {
            var left = Math.Max(0, running.EstimateSeconds * factor - (now - running.Started).TotalSeconds);
            if (ProjectedEnd() is { } end)
            {
                left = Math.Max(left, (end - now).TotalSeconds);
            }

            remaining += left;
        }

        return remaining;
    }

    /// <summary>The estimated complete duration of the run: the time elapsed plus the time left.</summary>
    public double TotalSeconds(DateTimeOffset now) => ElapsedSeconds(now) + RemainingSeconds(now);

    /// <summary>Whether an estimate exists (a step is still estimated or running).</summary>
    public bool HasEstimate => _pending.Count > 0 || _running is not null;

    /// <summary>
    /// The projected end of the running step from its pace (called for a
    /// running step only): it made the progress between its first and its
    /// newest report in the time between them, so the rest takes the
    /// according time. <see langword="null"/> without reports, with one
    /// report alone (it says nothing about the pace: the model loads first)
    /// or when the newest report does not lie after the first one.
    /// </summary>
    private DateTimeOffset? ProjectedEnd()
    {
        if (_progress is not { } progress)
        {
            return null;
        }

        var seconds = (progress.LastAt - progress.FirstAt).TotalSeconds;
        var fraction = progress.LastFraction - progress.FirstFraction;
        return seconds <= 0 || fraction <= 0
            ? null
            : progress.LastAt + TimeSpan.FromSeconds((1 - progress.LastFraction) * seconds / fraction);
    }

    /// <summary>
    /// How much slower than estimated the run is: the real durations of the
    /// estimated steps that are over plus the projected duration of the
    /// running one, over their estimates - from 1 (a fast step does not
    /// shorten the estimates of the steps after it) to <see
    /// cref="MaxPaceFactor"/>. 1 when nothing estimates the pace yet.
    /// </summary>
    private double PaceFactor()
    {
        var estimated = _estimatedDone;
        var actual = _actualDone;
        if (_running is { } running && ProjectedEnd() is { } end)
        {
            estimated += running.EstimateSeconds;
            actual += (end - running.Started).TotalSeconds;
        }

        return estimated <= 0 ? 1 : Math.Clamp(actual / estimated, 1, MaxPaceFactor);
    }

    /// <summary>
    /// A duration for the display: "3 min 20 s" (under an hour, "45 s" under
    /// a minute) or "1 h 02 min" from an hour on. Negative and unbounded
    /// values read as zero.
    /// </summary>
    public static string Format(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var whole = (int)Math.Round(seconds);
        if (whole < 60)
        {
            return $"{whole} s";
        }

        if (whole < 3600)
        {
            return $"{whole / 60} min {whole % 60:00} s";
        }

        return $"{whole / 3600} h {(whole % 3600) / 60:00} min";
    }
}
