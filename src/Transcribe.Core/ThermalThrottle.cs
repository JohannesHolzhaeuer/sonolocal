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
    /// <summary>No limit is set, or no temperature could be read: nothing is paused.</summary>
    Off,

    /// <summary>The temperature is below the limit: the tool runs.</summary>
    Running,

    /// <summary>The temperature reached the limit: the tool is paused until it cooled down.</summary>
    Cooling,
}

/// <summary>The result of one <see cref="ThermalThrottle.Tick"/>.</summary>
public sealed record ThrottleStatus(Temperatures Temperatures, int? Limit, ThrottleState State)
{
    /// <summary>
    /// One line for the processing view: the temperatures and the limit, and
    /// whether the tool runs or cools down, e.g. "CPU 62 °C · GPU 48 °C · limit 75 °C"
    /// or "cooling down: 78 °C (CPU) above the limit of 75 °C - resumes below 72 °C".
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
                ThrottleState.Cooling => $"cooling down: {Temperatures.Degrees(hottest)} ({Temperatures.HottestSensor}) above the limit of {Temperatures.Degrees(limit)} - resumes below {Temperatures.Degrees(limit - ThermalThrottle.ResumeBelowLimit)}",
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
/// processed: the tool process running the current step (whisper, llama,
/// pyannote - announced by the process runner through <see
/// cref="ProcessControl"/>) is paused when the hottest temperature reaches
/// the limit (<see cref="Limit"/>), and resumed once it cooled down to
/// <see cref="ResumeBelowLimit"/> °C below it; the pause and resume go
/// through an injectable seam. A <see langword="null"/> limit, or a machine
/// without a readable temperature sensor, leaves the tool running (<see
/// cref="ThrottleState.Off"/>). <see cref="Tick"/> is called for every
/// temperature sample: <see cref="SampleAsync"/> takes the samples itself
/// every two seconds for as long as a run lasts (so the limit holds while
/// another page is shown too) and keeps the last result in <see
/// cref="Status"/>; a paused process is resumed when it is detached or the
/// throttle is disposed, so no tool stays paused.
/// </summary>
public sealed class ThermalThrottle : IDisposable
{
    /// <summary>
    /// How far below the limit the temperature must drop before a paused
    /// tool resumes (hysteresis: without it the tool would toggle with
    /// every sample around the limit).
    /// </summary>
    public const int ResumeBelowLimit = 3;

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

    /// <param name="setPaused">
    /// Pauses or resumes a process (<see langword="true"/> = pause); the
    /// real one suspends and resumes the process's threads. A failure to
    /// pause or resume is the seam's to ignore (the process may have exited).
    /// </param>
    public ThermalThrottle(Action<Process, bool>? setPaused = null)
    {
        _setPaused = setPaused ?? ProcessControl.SetPaused;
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

    /// <summary>Forgets the process (it ended): a paused process is resumed.</summary>
    public void Detach()
    {
        lock (_gate)
        {
            Resume();
            _process = null;
        }
    }

    /// <summary>
    /// One control step for the temperatures read: at or above the limit
    /// the tool is paused (it stays paused while the temperature stays
    /// above the resume point); below the resume point it runs again.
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
        var state = ThrottleState.Off;
        if (Limit is not { } limit || hottest is not { } value)
        {
            Resume(); // no limit (any more) or no sensor: a paused tool runs again
        }
        else if (value >= limit)
        {
            state = Pause() ? ThrottleState.Cooling : ThrottleState.Running;
        }
        else if (_paused)
        {
            // the hysteresis: the tool stays paused until the temperature
            // dropped below the resume point
            if (value <= limit - ResumeBelowLimit)
            {
                Resume();
                state = ThrottleState.Running;
            }
            else
            {
                state = ThrottleState.Cooling;
            }
        }
        else
        {
            state = ThrottleState.Running;
        }

        return new ThrottleStatus(temperatures, Limit, state);
    }

    /// <summary>
    /// Takes temperature samples every <paramref name="interval"/> and ticks
    /// the throttle with each, until <paramref name="cancellationToken"/> is
    /// cancelled: the sampling of a run. A sample whose probe failed is
    /// skipped (the next one follows). Cancelling the loop leaves a paused
    /// tool paused: detach or dispose the throttle when the run ends.
    /// </summary>
    public async Task SampleAsync(Func<Temperatures> probe, TimeSpan interval, CancellationToken cancellationToken)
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

    /// <summary>Resumes a paused tool (the process may have ended meanwhile).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            Resume();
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
