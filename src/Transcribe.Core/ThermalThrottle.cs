using System.Diagnostics;
namespace Transcribe.Core;

/// <summary>
/// The temperatures of one sample while a recording is processed, in °C:
/// the CPU's (<see cref="Cpu"/>, the ACPI thermal zone of the processor) and
/// the GPU's (<see cref="Gpu"/>: the NVIDIA or AMD driver's sensor, or the
/// ACPI thermal zone of the graphics device). A value is <see langword="null"/>
/// when the machine has no such sensor (or does not let the app read it);
/// <see cref="Hottest"/> is the higher of the two read.
/// </summary>
public sealed record Temperatures(double? Cpu, double? Gpu)
{
    /// <summary>
    /// The higher of the temperatures that were read (the throttle compares
    /// it with the limit), <see langword="null"/> when none was read.
    /// </summary>
    public double? Hottest =>
        Cpu is { } cpu && Gpu is { } gpu ? Math.Max(cpu, gpu) : Cpu ?? Gpu;

    /// <summary>
    /// Which sensor is the hottest: "CPU", "GPU" or <see langword="null"/>
    /// when none was read (or both are equally hot: the CPU's).
    /// </summary>
    public string? HottestSensor =>
        Hottest is null ? null : Cpu is { } cpu && (Gpu is not { } gpu || cpu >= gpu) ? "CPU" : "GPU";

    /// <summary>
    /// The readings as one line, e.g. "CPU 62 °C · GPU 48 °C" (a missing
    /// sensor is left out), or "no temperature sensor available" when none
    /// was read.
    /// </summary>
    public string Describe() =>
        Hottest is null
            ? "no temperature sensor available"
            : string.Join(" · ", new[] { Describe("CPU", Cpu), Describe("GPU", Gpu) }.Where(part => part.Length > 0));

    private static string Describe(string sensor, double? temperature) =>
        temperature is { } value ? $"{sensor} {Degrees(value)}" : "";

    /// <summary>A temperature for the display: "62 °C" (rounded, invariant culture).</summary>
    public static string Degrees(double value) =>
        Math.Round(value).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " °C";
}

/// <summary>The state of the <see cref="ThermalThrottle"/> after a sample.</summary>
public enum ThrottleState
{
    /// <summary>No limit is set, or no temperature could be read: nothing is reduced or paused.</summary>
    Off,

    /// <summary>The temperature is below the limit: the tool runs.</summary>
    Running,

    /// <summary>
    /// The temperature reached the limit: the APU's power is reduced
    /// (<see cref="PowerStepDown"/>), the tool runs on - slower and cooler.
    /// </summary>
    Reduced,

    /// <summary>
    /// The temperature is far above the limit (the safety net, <see
    /// cref="ThermalThrottle.PauseAboveLimit"/>): the tool is paused until it
    /// cooled down.
    /// </summary>
    Cooling,
}

/// <summary>The result of one <see cref="ThermalThrottle.Tick"/>.</summary>
/// <param name="Temperatures">The readings of the sample.</param>
/// <param name="Limit">The limit in effect, or <see langword="null"/> for none.</param>
/// <param name="State">What the throttle does about them.</param>
/// <param name="ResumeBelow">
/// While the tool is paused (<see cref="ThrottleState.Cooling"/>): the
/// temperature it runs again below; otherwise <see langword="null"/>.
/// </param>
public sealed record ThrottleStatus(Temperatures Temperatures, int? Limit, ThrottleState State, int? ResumeBelow = null)
{
    /// <summary>
    /// One line for the processing view: the temperatures and the limit, and
    /// what the throttle does, e.g. "CPU 62 °C · GPU 48 °C · limit 75 °C",
    /// "power reduced: 76 °C (CPU) reached the limit of 75 °C - full power below 72 °C"
    /// or "cooling down: 81 °C (CPU) above the limit of 75 °C - resumes below 78 °C".
    /// Without a limit: "CPU 62 °C · GPU 48 °C · no limit"; without any sensor:
    /// "no temperature sensor available".
    /// </summary>
    public string Describe()
    {
        if (Temperatures.Hottest is not { } hottest)
        {
            return "no temperature sensor available";
        }

        var temps = Temperatures.Describe();
        return Limit is not { } limit
            ? $"{temps} · no limit"
            : State switch
            {
                ThrottleState.Reduced => $"power reduced: {Temperatures.Degrees(hottest)} ({Temperatures.HottestSensor}) reached the limit of {Temperatures.Degrees(limit)} - full power below {Temperatures.Degrees(limit - ThermalThrottle.ResumeBelowLimit)}",
                ThrottleState.Cooling => $"cooling down: {Temperatures.Degrees(hottest)} ({Temperatures.HottestSensor}) above the limit of {Temperatures.Degrees(limit)} - resumes below {Temperatures.Degrees(ResumeBelow ?? limit - ThermalThrottle.ResumeBelowLimit)}",
                _ => $"{temps} · limit {Temperatures.Degrees(limit)}",
            };
    }
}

/// <summary>One entry of the lists the temperature limit is picked from.</summary>
/// <param name="Limit">The limit in °C, or <see langword="null"/> for no limit.</param>
/// <param name="Text">The entry's text: "50 °C" or "No limit".</param>
public sealed record TemperatureLimitChoice(int? Limit, string Text)
{
    /// <summary>The entry for a limit: "<see cref="Limit"/> °C", or "No limit" without one.</summary>
    public static TemperatureLimitChoice Of(int? limit) =>
        new(limit, limit is { } value ? $"{value} °C" : "No limit");

    /// <summary>The list item's text.</summary>
    public override string ToString() => Text;
}

/// <summary>
/// Keeps the machine below a temperature limit while a recording is
/// processed, in two stages. At the limit (<see cref="Limit"/>) the APU's
/// power is reduced (<see cref="PowerStepDown"/>: the Windows power mode,
/// boost and energy preference - no driver, no administrator rights), so
/// the tool runs on slower and cooler; the reduced power stays until the
/// temperature dropped to <see cref="ResumeBelowLimit"/> °C below the limit.
/// Only when the temperature still rises to <see cref="PauseAboveLimit"/> °C
/// above the limit is the tool process running the current step (whisper,
/// llama, pyannote - announced by the process runner through <see
/// cref="ProcessControl"/>) paused as the safety net, and resumed once it
/// cooled down (with the power still reduced, so it cools down faster).
/// Without a working power step-down the pause takes its place at the limit
/// itself. The pause and resume go through an injectable seam. A <see
/// langword="null"/> limit, or a machine without a readable temperature
/// sensor, leaves everything as it was (<see cref="ThrottleState.Off"/>).
/// <see cref="Tick"/> is called for every temperature sample: <see
/// cref="SampleAsync"/> takes the samples itself every two seconds for as
/// long as a run lasts (so the limit holds while another page is shown too)
/// and keeps the last result in <see cref="Status"/>; the power is reduced
/// only while a tool runs and stays reduced across the tools of a run. When
/// the sampling ends (the run is over), the throttle <see
/// cref="Release"/>s everything: a paused tool is resumed and the user's
/// power settings are restored, so nothing stays paused or changed after a
/// run (a crash in between is caught at the next start by <see
/// cref="PowerStepDown.Recover"/>).
/// </summary>
public sealed class ThermalThrottle : IDisposable
{
    /// <summary>
    /// How far below its resume point the temperature must drop before a
    /// paused tool resumes or the reduced power returns to full power
    /// (hysteresis: without it the tool would toggle with every sample
    /// around the limit).
    /// </summary>
    public const int ResumeBelowLimit = 3;

    /// <summary>
    /// How far above the limit the temperature may rise although the power
    /// is reduced before the tool is paused as the safety net.
    /// </summary>
    public const int PauseAboveLimit = 5;

    /// <summary>
    /// The temperatures the user picks the limit from: 50 °C to 100 °C in
    /// steps of 5 °C. A saved limit outside that list (an older file, or a
    /// value typed in an earlier version) is inserted at its place, so the
    /// limit in effect stays visible and changeable.
    /// </summary>
    public static IReadOnlyList<int> LimitChoices(int? saved)
    {
        var choices = Enumerable.Range(0, 11).Select(i => 50 + (i * 5)).ToList();
        if (saved is { } value && !choices.Contains(value))
        {
            choices.Add(value);
            choices.Sort();
        }

        return choices;
    }

    /// <summary>
    /// The entries the user picks the limit from, for the lists of the
    /// processing view and the settings: "No limit" first, then every
    /// <see cref="LimitChoices"/> entry as "50 °C" ...
    /// </summary>
    public static IReadOnlyList<TemperatureLimitChoice> LimitOptions(int? saved) =>
        [TemperatureLimitChoice.Of(null), .. LimitChoices(saved).Select(c => TemperatureLimitChoice.Of(c))];

    private readonly Action<Process, bool> _setPaused;
    private readonly PowerStepDown? _power;
    private readonly object _gate = new(); // the tool's thread attaches, a sampling thread ticks
    private Process? _process;
    private bool _paused;
    private int _disposed;

    /// <summary>
    /// The result of the last sample (<see cref="Tick"/>), for the processing
    /// view to show; <see langword="null"/> before the first sample.
    /// </summary>
    public ThrottleStatus? Status { get; private set; }

    /// <summary>
    /// The highest allowed temperature in °C; <see langword="null"/> (the
    /// default) = no limit. May change between samples; <see cref="LimitChanged"/>
    /// tells when it does.
    /// </summary>
    public int? Limit
    {
        get => _limit;
        set
        {
            if (value == _limit)
            {
                return;
            }

            _limit = value;
            LimitChanged?.Invoke(value);
        }
    }

    private int? _limit;

    /// <summary>
    /// Raised on the thread that changed <see cref="Limit"/> with the new
    /// value, so every place that shows or picks the limit shows the same one.
    /// </summary>
    public event Action<int?>? LimitChanged;

    /// <summary>
    /// The tool process the throttle pauses; <see langword="null"/> while
    /// none runs.
    /// </summary>
    public Process? Process => _process;

    /// <summary>True while the tool is paused by the throttle.</summary>
    public bool IsPaused => _paused;

    /// <summary>True while the APU's power is reduced by the step-down (<see cref="PowerStepDown"/>).</summary>
    public bool IsPowerReduced => _power?.IsReduced == true;

    /// <summary>
    /// The temperature a paused tool runs again below (<see
    /// langword="null"/> while none is paused): the hysteresis below the
    /// pause point, which the settings show with a fresh reading.
    /// </summary>
    public int? ResumeBelow =>
        _paused && Limit is { } limit ? ResumePoint(limit, IsPowerReduced) : null;

    /// <param name="setPaused">
    /// Pauses or resumes a process (<see langword="true"/> = pause); the
    /// real one suspends and resumes the process's threads. A failure to
    /// pause or resume is the seam's to ignore (the process may have exited).
    /// </param>
    /// <param name="power">
    /// The APU power step-down of the first stage (<see cref="PowerStepDown"/>);
    /// <see langword="null"/> (the default) leaves the power alone, so the
    /// tool is paused at the limit instead.
    /// </param>
    public ThermalThrottle(Action<Process, bool>? setPaused = null, PowerStepDown? power = null)
    {
        _setPaused = setPaused ?? ProcessControl.SetPaused;
        _power = power;
    }

    /// <summary>
    /// Makes <paramref name="process"/> the tool the throttle pauses (the
    /// process announced as started). A process the throttle paused is
    /// resumed when it is replaced or detached.
    /// </summary>
    public void Attach(Process process)
    {
        lock (_gate)
        {
            Resume();
            _process = process;
        }
    }

    /// <summary>
    /// Forgets the process (the tool ended): a paused process is resumed. The
    /// run may go on with its next tool, so reduced power stays reduced.
    /// </summary>
    public void Detach()
    {
        lock (_gate)
        {
            Resume();
            _process = null;
        }
    }

    /// <summary>
    /// One control step for the temperatures read, in two stages: at or
    /// above the limit the APU's power is reduced (the tool runs on slower
    /// and cooler) and stays reduced until the temperature dropped below
    /// the resume point; when the temperature still rises <see
    /// cref="PauseAboveLimit"/> °C above the limit, the tool is paused (it
    /// stays paused while the temperature stays above the resume point) and
    /// runs again with reduced power once it cooled down.
    /// </summary>
    public ThrottleStatus Tick(Temperatures temperatures)
    {
        lock (_gate)
        {
            return TickLocked(temperatures);
        }
    }

    private ThrottleStatus TickLocked(Temperatures temperatures)
    {
        var status = Decide(temperatures);
        Status = status;
        return status;
    }

    private ThrottleStatus Decide(Temperatures temperatures)
    {
        var hottest = temperatures.Hottest;
        var reduced = IsPowerReduced;
        var state = ThrottleState.Off;
        if (Limit is not { } limit || hottest is not { } value)
        {
            Release(); // no limit (any more) or no sensor: the power settings come back, a paused tool runs again
        }
        else if (reduced && value >= limit + PauseAboveLimit)
        {
            // the safety net: the reduced power does not cool the chip enough.
            // The power stays reduced while the tool is paused, so it cools down
            // (without a tool to pause, the reduced power is all there is)
            state = Pause() ? ThrottleState.Cooling : ThrottleState.Reduced;
        }
        else if (_paused)
        {
            if (value <= ResumePoint(limit, reduced))
            {
                // cooled down to the resume point: the tool runs again (with
                // reduced power, if it still is)
                Resume();
                state = reduced ? ThrottleState.Reduced : ThrottleState.Running;
            }
            else
            {
                state = ThrottleState.Cooling;
            }
        }
        else if (value >= limit)
        {
            // the first stage: less power instead of a pause. Without a
            // working step-down the tool pauses at the limit (the pause is all there is then)
            if (Reduce())
            {
                state = ThrottleState.Reduced;
            }
            else
            {
                state = Pause() ? ThrottleState.Cooling : ThrottleState.Running;
            }
        }
        else if (reduced)
        {
            // below the limit: the reduced power stays until the temperature
            // dropped (the hysteresis)
            if (value <= limit - ResumeBelowLimit)
            {
                RestorePower();
                state = ThrottleState.Running;
            }
            else
            {
                state = ThrottleState.Reduced;
            }
        }
        else
        {
            state = ThrottleState.Running;
        }

        return new ThrottleStatus(temperatures, Limit, state, state == ThrottleState.Cooling ? ResumeBelow : null);
    }

    /// <summary>
    /// The temperature a paused tool runs again below: <see
    /// cref="ResumeBelowLimit"/> °C below the point it was paused at - the
    /// safety net (<see cref="PauseAboveLimit"/> above the limit) with the
    /// power reduced, the limit itself otherwise.
    /// </summary>
    private static int ResumePoint(int limit, bool reduced) =>
        (reduced ? limit + PauseAboveLimit : limit) - ResumeBelowLimit;

    /// <summary>
    /// Reduces the APU's power (once: a further sample at or above the limit
    /// leaves it reduced), while a tool runs. False when there is no step-down
    /// (or no tool) or it could not reduce the power.
    /// </summary>
    private bool Reduce()
    {
        if (IsPowerReduced)
        {
            return true;
        }

        return _process is not null && _power?.Reduce() == true;
    }

    private void RestorePower() => _power?.Restore();

    /// <summary>
    /// Releases what the throttle changed: the user's power settings come
    /// back and a paused tool runs again - the run ended, or nothing limits
    /// the temperature any more.
    /// </summary>
    public void Release()
    {
        RestorePower();
        Resume();
    }

    /// <summary>
    /// Takes temperature samples every <paramref name="interval"/> and ticks
    /// the throttle with each, until <paramref name="cancellationToken"/> is
    /// cancelled: the sampling of a run. A sample whose probe failed is
    /// skipped (the next one follows). When the sampling ends (the run is
    /// over), the throttle <see cref="Release"/>s the tool and the power
    /// settings, so nothing stays paused or reduced after a run.
    /// </summary>
    public async Task SampleAsync(Func<Temperatures> probe, TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    _ = Tick(probe());
                }
                catch (Exception)
                {
                    // the probe failed: this sample is skipped
                }

                try
                {
                    await Task.Delay(interval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return; // the delay was cancelled: so was the sampling
                }
            }
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Resumes a paused tool and restores the user's power settings (the process may have ended meanwhile).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            Release();
            _process = null;
        }
    }

    /// <summary>
    /// Pauses the tool once: a further sample at or above the limit leaves it
    /// paused without a second pause call (the process's threads count their
    /// suspensions - one more would outlive the single resume).
    /// </summary>
    private bool Pause()
    {
        if (_process is not { } process)
        {
            return false; // no tool runs: nothing to pause
        }

        if (!_paused)
        {
            _setPaused(process, true);
            _paused = true;
        }

        return true;
    }

    private void Resume()
    {
        if (!_paused)
        {
            return;
        }

        _setPaused(_process!, false);
        _paused = false;
    }
}
