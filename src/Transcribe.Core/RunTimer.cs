namespace Transcribe.Core;

/// <summary>
/// The clock of a processing run for the processing view: the time elapsed
/// since the run started and the estimate of what is left - the estimated
/// duration of every step the run still has to do (see <see
/// cref="ProcessingEstimate"/>), where the step that runs gives way to its
/// real duration as it goes (its estimate counts down; once it is over, the
/// elapsed time keeps growing and the total estimate with it). A step that
/// starts without being the next estimated one (a step whose output already
/// existed and that only gets skipped, or one that was not estimated) takes
/// no estimate away. The run ends with <see cref="Finish"/>: what never ran
/// is not estimated anymore.
/// </summary>
public sealed class RunTimer
{
    private readonly Queue<(ProcessingStep Step, double EstimateSeconds)> _pending;
    private (ProcessingStep Step, double EstimateSeconds, DateTimeOffset Started)? _running;
    private DateTimeOffset? _started;

    /// <param name="steps">The estimated steps in the order the run executes them (their estimates in seconds).</param>
    public RunTimer(IEnumerable<(ProcessingStep Step, double EstimateSeconds)> steps) =>
        _pending = new Queue<(ProcessingStep, double)>(steps);

    /// <summary>Starts the clock (<see langword="null"/> keeps a started clock: a retried run continues to count).</summary>
    public void Start(DateTimeOffset now) => _started ??= now;

    /// <summary>Whether the clock was started.</summary>
    public bool IsStarted => _started is not null;

    /// <summary>
    /// The step <paramref name="step"/> starts running: the step that ran so
    /// far is over (its estimate no longer counts); the step becomes the
    /// running one when it is the next estimated one.
    /// </summary>
    public void StepStarted(ProcessingStep step, DateTimeOffset now)
    {
        _running = null;
        if (_pending.Count > 0 && _pending.Peek().Step == step)
        {
            var next = _pending.Dequeue();
            _running = (step, next.EstimateSeconds, now);
        }
    }

    /// <summary>The run ended: the running step is over and nothing is estimated anymore.</summary>
    public void Finish()
    {
        _running = null;
        _pending.Clear();
    }

    /// <summary>The seconds since the run started (0 before).</summary>
    public double ElapsedSeconds(DateTimeOffset now) =>
        _started is { } started ? Math.Max(0, (now - started).TotalSeconds) : 0;

    /// <summary>
    /// The estimated seconds left: the running step's estimate less the time
    /// it runs already (at least 0) plus the estimates of the steps after it.
    /// </summary>
    public double RemainingSeconds(DateTimeOffset now)
    {
        var remaining = _pending.Sum(step => step.EstimateSeconds);
        if (_running is { } running)
        {
            remaining += Math.Max(0, running.EstimateSeconds - (now - running.Started).TotalSeconds);
        }

        return remaining;
    }

    /// <summary>The estimated complete duration of the run: the time elapsed plus the time left.</summary>
    public double TotalSeconds(DateTimeOffset now) => ElapsedSeconds(now) + RemainingSeconds(now);

    /// <summary>Whether an estimate exists (a step is still estimated or running).</summary>
    public bool HasEstimate => _pending.Count > 0 || _running is not null;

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
