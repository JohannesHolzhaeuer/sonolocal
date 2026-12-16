using System.Diagnostics;
using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class ThermalThrottleTests
{
    private sealed class PauseSeam
    {
        public List<(Process Process, bool Paused)> Calls { get; } = [];

        public void SetPaused(Process process, bool paused) => Calls.Add((process, paused));
    }

    [Fact]
    public void Hottest_IsTheHigherOfTheReadTemperatures()
    {
        Assert.Equal(80, new Temperatures(80, 70).Hottest);
        Assert.Equal(75, new Temperatures(60, 75).Hottest);
        Assert.Equal(60, new Temperatures(60, null).Hottest);
        Assert.Equal(55, new Temperatures(null, 55).Hottest);
        Assert.Null(new Temperatures(null, null).Hottest);
    }

    [Fact]
    public void HottestSensor_NamesTheSensorOfTheHottestValue()
    {
        Assert.Equal("CPU", new Temperatures(80, 70).HottestSensor);
        Assert.Equal("GPU", new Temperatures(60, 75).HottestSensor);
        Assert.Equal("CPU", new Temperatures(75, 75).HottestSensor); // a tie: the CPU's
        Assert.Equal("CPU", new Temperatures(60, null).HottestSensor);
        Assert.Equal("GPU", new Temperatures(null, 55).HottestSensor);
        Assert.Null(new Temperatures(null, null).HottestSensor);
    }

    [Fact]
    public void Describe_NamesTheTemperaturesAndTheLimit()
    {
        Assert.Equal("no temperature sensor available", new ThrottleStatus(new(null, null), 75, ThrottleState.Off).Describe());
        Assert.Equal("CPU 62 °C · GPU 48 °C · no limit",
            new ThrottleStatus(new(62.4, 48.2), null, ThrottleState.Off).Describe());
        Assert.Equal("GPU 48 °C · limit 75 °C", new ThrottleStatus(new(null, 48), 75, ThrottleState.Running).Describe());
        Assert.Equal("CPU 62 °C · GPU 48 °C · limit 75 °C",
            new ThrottleStatus(new(62, 48), 75, ThrottleState.Running).Describe());
        Assert.Equal("cooling down: 78 °C (CPU) above the limit of 75 °C - resumes below 72 °C",
            new ThrottleStatus(new(78.2, 70), 75, ThrottleState.Cooling).Describe()); // without the resume point: the pause at the limit
        Assert.Equal("cooling down: 81 °C (CPU) above the limit of 75 °C - resumes below 77 °C",
            new ThrottleStatus(new(81, 70), 75, ThrottleState.Cooling, 77).Describe()); // the safety net
        Assert.Equal("power reduced: 76 °C (CPU) reached the limit of 75 °C - full power below 72 °C",
            new ThrottleStatus(new(75.6, 70), 75, ThrottleState.Reduced).Describe());
        Assert.Equal("power reduced: 80 °C (GPU) reached the limit of 75 °C - full power below 72 °C",
            new ThrottleStatus(new(70, 80), 75, ThrottleState.Reduced).Describe());
    }

    [Fact]
    public void LimitChoices_Offers50To100InStepsOf5AndKeepsASavedValueVisible()
    {
        Assert.Equal([50, 55, 60, 65, 70, 75, 80, 85, 90, 95, 100], ThermalThrottle.LimitChoices(null));
        Assert.Equal([50, 55, 60, 65, 70, 75, 80, 85, 90, 95, 100], ThermalThrottle.LimitChoices(75)); // in the list
        Assert.Equal([50, 55, 60, 65, 70, 73, 75, 80, 85, 90, 95, 100], ThermalThrottle.LimitChoices(73)); // inserted
        Assert.Equal([45, 50, 55, 60, 65, 70, 75, 80, 85, 90, 95, 100], ThermalThrottle.LimitChoices(45)); // below
        Assert.Equal([50, 55, 60, 65, 70, 75, 80, 85, 90, 95, 100, 120], ThermalThrottle.LimitChoices(120)); // above
    }

    [Fact]
    public void LimitOptions_StartWithNoLimitAndNameEveryChoiceWithItsUnit()
    {
        var options = ThermalThrottle.LimitOptions(null).ToList();
        Assert.Equal(12, options.Count);
        Assert.Equal(new TemperatureLimitChoice(null, "No limit"), options[0]);
        Assert.Equal(new TemperatureLimitChoice(50, "50 °C"), options[1]);
        Assert.Equal(new TemperatureLimitChoice(100, "100 °C"), options[^1]);
        Assert.Equal("No limit", options[0].ToString());
        Assert.Equal("50 °C", options[1].ToString());

        // a saved limit outside the regular steps is among them
        Assert.Contains(ThermalThrottle.LimitOptions(73), o => o.Limit == 73 && o.Text == "73 °C");
        Assert.Equal("No limit", TemperatureLimitChoice.Of(null).Text);
        Assert.Equal(new TemperatureLimitChoice(75, "75 °C"), TemperatureLimitChoice.Of(75)); // value equality: a box selects by it
    }

    [Fact]
    public void Limit_TellsItsChangesAndStaysQuietForTheSameValue()
    {
        var changes = new List<int?>();
        var throttle = new ThermalThrottle();
        throttle.LimitChanged += changes.Add;

        throttle.Limit = 75;
        throttle.Limit = 75; // the same value again: nobody is told
        throttle.Limit = null;

        Assert.Equal([75, null], changes);
        Assert.Null(throttle.Limit);
    }

    [Fact]
    public void Temperatures_DescribeTheReadingsOfBothSensors()
    {
        Assert.Equal("CPU 62 °C · GPU 48 °C", new Temperatures(62.4, 48.2).Describe());
        Assert.Equal("CPU 62 °C", new Temperatures(62, null).Describe());
        Assert.Equal("GPU 48 °C", new Temperatures(null, 47.6).Describe());
        Assert.Equal("no temperature sensor available", new Temperatures(null, null).Describe());
        Assert.Equal("75 °C", Temperatures.Degrees(74.6));
    }

    [Fact]
    public void Tick_WithoutALimitLeavesTheToolRunning()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused);
        throttle.Attach(tool);

        var status = throttle.Tick(new(95, 90));

        Assert.Equal(ThrottleState.Off, status.State);
        Assert.Null(status.Limit);
        Assert.False(throttle.IsPaused);
        Assert.Empty(seam.Calls);
    }

    [Fact]
    public void Tick_WithoutASensorLeavesTheToolRunningAndResumesAPausedOne()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 75 };
        throttle.Attach(tool);
        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(80, null)).State);

        // the sensor went away: nothing is known, so the tool runs again
        var status = throttle.Tick(new(null, null));

        Assert.Equal(ThrottleState.Off, status.State);
        Assert.False(throttle.IsPaused);
        Assert.Equal([(tool, true), (tool, false)], seam.Calls);
    }

    [Fact]
    public void Tick_PausesTheToolAtTheLimitAndResumesItBelowTheResumePoint()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 75 };
        throttle.Attach(tool);

        Assert.Equal(ThrottleState.Running, throttle.Tick(new(74.9, 60)).State);
        Assert.Equal(ThrottleState.Running, throttle.Tick(new(60, 70)).State);

        // the limit is reached (the hotter sensor counts): the tool pauses
        var cooling = throttle.Tick(new(60, 75));
        Assert.Equal(ThrottleState.Cooling, cooling.State);
        Assert.True(throttle.IsPaused);
        Assert.Equal((tool, true), Assert.Single(seam.Calls));

        // above the resume point the tool stays paused (no further call)
        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(74, 60)).State);
        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(72.1, 60)).State);
        Assert.Single(seam.Calls);

        // cooled down to the resume point: the tool runs again
        Assert.Equal(ThrottleState.Running, throttle.Tick(new(72, 60)).State);
        Assert.False(throttle.IsPaused);
        Assert.Equal([(tool, true), (tool, false)], seam.Calls);

        // below the limit a running tool is left alone
        Assert.Equal(ThrottleState.Running, throttle.Tick(new(60, 61)).State);
        Assert.Equal(2, seam.Calls.Count);
    }

    [Fact]
    public void Tick_WithoutAToolProcessHasNothingToPause()
    {
        var seam = new PauseSeam();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 75 };

        var status = throttle.Tick(new(90, 80));

        Assert.Equal(ThrottleState.Running, status.State);
        Assert.False(throttle.IsPaused);
        Assert.Empty(seam.Calls);
    }

    [Fact]
    public void Tick_WithTheDefaultPauseSeamAndNoToolRunsNothing()
    {
        // the real pause seam suspends a process: nothing to do without one
        var throttle = new ThermalThrottle { Limit = 75 };

        Assert.Equal(ThrottleState.Running, throttle.Tick(new(90, 80)).State);
        Assert.Equal(ThrottleState.Off, throttle.Tick(new(null, null)).State);
    }

    [Fact]
    public void Tick_ARemovedLimitResumesThePausedTool()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 75 };
        throttle.Attach(tool);
        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(80, 70)).State);

        throttle.Limit = null;
        var status = throttle.Tick(new(95, 90));

        Assert.Equal(ThrottleState.Off, status.State);
        Assert.False(throttle.IsPaused);
        Assert.Equal([(tool, true), (tool, false)], seam.Calls);
    }

    [Fact]
    public void Tick_PausesTheToolOnceWhileItStaysHotAndResumesItOnce()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 60 };
        throttle.Attach(tool);

        // every further sample at or above the limit leaves the tool paused:
        // the process's threads count their suspensions, so a second pause
        // would outlive the single resume
        foreach (var _ in Enumerable.Range(0, 3))
        {
            Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(65, 76)).State);
        }

        Assert.Equal([(tool, true)], seam.Calls);
        Assert.Equal(ThrottleState.Running, throttle.Tick(new(57, 50)).State);
        Assert.Equal([(tool, true), (tool, false)], seam.Calls);
    }

    [Fact]
    public void Status_IsTheLastSampleAndNothingBeforeTheFirstOne()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 75 };
        throttle.Attach(tool);

        Assert.Null(throttle.Status);
        var cooling = throttle.Tick(new(80, 70));
        Assert.Same(cooling, throttle.Status);
        var running = throttle.Tick(new(60, 70));
        Assert.Same(running, throttle.Status);
    }

    [Fact]
    public async Task SampleAsync_TicksWithEverySampleUntilItIsCancelled()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 60 };
        throttle.Attach(tool);
        var cancellation = new CancellationTokenSource();
        var readings = new Queue<Temperatures>([new(70, 76), new(70, 76), new(50, 45), new(90, 90)]);
        Temperatures Probe()
        {
            var reading = readings.Dequeue();
            if (readings.Count == 0)
            {
                cancellation.Cancel(); // the sampling ends after this sample
            }

            return reading;
        }

        await throttle.SampleAsync(Probe, TimeSpan.Zero, cancellation.Token);

        Assert.Empty(readings); // every sample was taken
        Assert.Equal(new(90, 90), throttle.Status?.Temperatures); // the status of the last sample
        Assert.Equal(ThrottleState.Cooling, throttle.Status?.State);
        // the sampling ended (the run is over): the tool the last sample paused runs again
        Assert.Equal([(tool, true), (tool, false), (tool, true), (tool, false)], seam.Calls);
        Assert.False(throttle.IsPaused);
        throttle.Detach(); // nothing is left to resume
        Assert.Equal(4, seam.Calls.Count);
    }

    [Fact]
    public async Task SampleAsync_SkipsASampleWhoseProbeFailed()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 60 };
        throttle.Attach(tool);
        var cancellation = new CancellationTokenSource();
        var calls = 0;
        Temperatures Probe()
        {
            if (++calls == 1)
            {
                throw new InvalidOperationException("no sensor");
            }

            cancellation.Cancel(); // the sampling ends after this sample
            return new(70, 76);
        }

        await throttle.SampleAsync(Probe, TimeSpan.Zero, cancellation.Token);

        Assert.Equal(2, calls); // the failed sample did not end the sampling
        Assert.Equal([(tool, true), (tool, false)], seam.Calls); // the hot sample paused the tool; the sampling's end resumed it
        Assert.Equal(new(70, 76), throttle.Status?.Temperatures); // the status of the sample that worked
    }

    [Fact]
    public async Task SampleAsync_TakesNoSampleWhenItIsCancelledUpfront()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 60 };
        throttle.Attach(tool);
        var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await throttle.SampleAsync(() => new(90, 90), TimeSpan.Zero, cancellation.Token);

        Assert.Null(throttle.Status);
        Assert.Empty(seam.Calls);
    }

    [Fact]
    public void AttachAndDetach_ResumeAPausedTool()
    {
        var seam = new PauseSeam();
        using var first = new Process();
        using var second = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 75 };
        throttle.Attach(first);
        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(80, 70)).State);
        Assert.Same(first, throttle.Process);

        // the next tool process replaces the paused one (which runs again)
        throttle.Attach(second);
        Assert.Same(second, throttle.Process);
        Assert.False(throttle.IsPaused);
        Assert.Equal([(first, true), (first, false)], seam.Calls);

        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(80, 70)).State);

        throttle.Detach();
        Assert.Null(throttle.Process);
        Assert.Equal([(first, true), (first, false), (second, true), (second, false)], seam.Calls);
    }

    [Fact]
    public void Dispose_ResumesAPausedToolOnce()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var throttle = new ThermalThrottle(seam.SetPaused) { Limit = 75 };
        throttle.Attach(tool);
        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(80, 70)).State);

        throttle.Dispose();
        throttle.Dispose();

        Assert.Null(throttle.Process);
        Assert.False(throttle.IsPaused);
        Assert.Equal([(tool, true), (tool, false)], seam.Calls);
    }

    /// <summary>The machine's power settings as a seam: what is in effect and what was written.</summary>
    private sealed class PowerSeam : IPowerSettings
    {
        public PowerSettings? Current { get; set; }
        public List<PowerSettings> Writes { get; } = [];

        public PowerSettings? Read() => Current;

        public void Write(PowerSettings settings) => Writes.Add(settings);
    }

    private static readonly PowerSettings UserSettings = new(new("11111111-1111-1111-1111-111111111111"), new(2, 2), new(0, 0));

    private static readonly PowerSettings ReducedSettings = new(PowerSettings.BestPowerEfficiency, new(0, 0), new(100, 100));

    private static PowerStepDown StepDown(PowerSeam settings) =>
        new(settings, Path.Combine(Path.GetTempPath(), "transcribe-tests-" + Guid.NewGuid().ToString("N") + ".json"));

    [Fact]
    public void Tick_AtTheLimitReducesThePowerInsteadOfPausingAndRestoresItOnceCooledDown()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var settings = new PowerSeam { Current = UserSettings };
        var throttle = new ThermalThrottle(seam.SetPaused, StepDown(settings)) { Limit = 75 };
        throttle.Attach(tool);

        Assert.Equal(ThrottleState.Running, throttle.Tick(new(74.9, 60)).State);
        Assert.Empty(settings.Writes);

        // the limit is reached (the hotter sensor counts): the power is reduced, the tool runs on
        var reduced = throttle.Tick(new(60, 75));
        Assert.Equal(ThrottleState.Reduced, reduced.State);
        Assert.True(throttle.IsPowerReduced);
        Assert.False(throttle.IsPaused);
        Assert.Equal([ReducedSettings], settings.Writes);
        Assert.Empty(seam.Calls);
        Assert.Null(reduced.ResumeBelow);

        // the reduced power stays until the temperature dropped (no further write)
        Assert.Equal(ThrottleState.Reduced, throttle.Tick(new(74, 60)).State);
        Assert.Equal(ThrottleState.Reduced, throttle.Tick(new(72.1, 60)).State);
        Assert.Single(settings.Writes);

        // cooled down: the user's settings come back
        Assert.Equal(ThrottleState.Running, throttle.Tick(new(72, 60)).State);
        Assert.False(throttle.IsPowerReduced);
        Assert.Equal([ReducedSettings, UserSettings], settings.Writes);
        Assert.Empty(seam.Calls);
    }

    [Fact]
    public void Tick_PausesTheToolAsTheSafetyNetAboveTheLimitAndResumesItWithReducedPower()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var settings = new PowerSeam { Current = UserSettings };
        var throttle = new ThermalThrottle(seam.SetPaused, StepDown(settings)) { Limit = 75 };
        throttle.Attach(tool);
        Assert.Equal(ThrottleState.Reduced, throttle.Tick(new(76, 70)).State);

        // a further sample at the limit leaves the power reduced (no further write)
        Assert.Equal(ThrottleState.Reduced, throttle.Tick(new(77, 70)).State);
        Assert.Single(settings.Writes);

        // still rising although the power is reduced: the safety net pauses the
        // tool (the power stays reduced, so it cools down faster)
        var cooling = throttle.Tick(new(80, 70));
        Assert.Equal(ThrottleState.Cooling, cooling.State);
        Assert.Equal(77, cooling.ResumeBelow);
        Assert.True(throttle.IsPaused);
        Assert.True(throttle.IsPowerReduced);
        Assert.Equal((tool, true), Assert.Single(seam.Calls));
        Assert.Single(settings.Writes);
        Assert.Equal(77, throttle.ResumeBelow);
        Assert.Equal("cooling down: 80 °C (CPU) above the limit of 75 °C - resumes below 77 °C", cooling.Describe());

        // above the resume point the tool stays paused
        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(77.1, 70)).State);
        Assert.Single(seam.Calls);

        // cooled down to the resume point: the tool runs again, with reduced power
        var resumed = throttle.Tick(new(77, 70));
        Assert.Equal(ThrottleState.Reduced, resumed.State);
        Assert.False(throttle.IsPaused);
        Assert.True(throttle.IsPowerReduced);
        Assert.Null(throttle.ResumeBelow);
        Assert.Equal([(tool, true), (tool, false)], seam.Calls);
        Assert.Single(settings.Writes);

        // the power returns to full below the lower resume point
        Assert.Equal(ThrottleState.Running, throttle.Tick(new(72, 70)).State);
        Assert.False(throttle.IsPowerReduced);
        Assert.Equal([ReducedSettings, UserSettings], settings.Writes);
    }

    [Fact]
    public void Tick_WithoutAWorkingStepDownPausesTheToolAtTheLimit()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var settings = new PowerSeam { Current = null }; // the settings cannot be read
        var throttle = new ThermalThrottle(seam.SetPaused, StepDown(settings)) { Limit = 75 };
        throttle.Attach(tool);

        var cooling = throttle.Tick(new(76, 70));
        Assert.Equal(ThrottleState.Cooling, cooling.State);
        Assert.Equal(72, cooling.ResumeBelow);
        Assert.True(throttle.IsPaused);
        Assert.False(throttle.IsPowerReduced);
        Assert.Empty(settings.Writes);

        // the hysteresis of the pause at the limit: it resumes below the limit
        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(74, 70)).State);
        Assert.Equal(ThrottleState.Running, throttle.Tick(new(72, 70)).State);
        Assert.False(throttle.IsPaused);
        Assert.Equal([(tool, true), (tool, false)], seam.Calls);
    }

    [Fact]
    public void Tick_ReducesOnlyWhileAToolRunsAndTheRunsEndRestoresTheSettings()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var settings = new PowerSeam { Current = UserSettings };
        var throttle = new ThermalThrottle(seam.SetPaused, StepDown(settings)) { Limit = 75 };
        throttle.Attach(tool);
        Assert.Equal(ThrottleState.Reduced, throttle.Tick(new(76, 70)).State);

        // the tool ended (the run goes on): the reduced power stays; above the
        // pause point there is nothing to pause, the reduced power is all there is
        throttle.Detach();
        Assert.Equal(ThrottleState.Reduced, throttle.Tick(new(81, 70)).State);
        Assert.False(throttle.IsPaused);
        Assert.Empty(seam.Calls);
        Assert.Single(settings.Writes);

        // the run's end releases the power settings
        throttle.Release();
        Assert.False(throttle.IsPowerReduced);
        Assert.Equal([ReducedSettings, UserSettings], settings.Writes);

        // an idle sample (another app heats the machine) reduces nothing
        Assert.Equal(ThrottleState.Running, throttle.Tick(new(90, 80)).State);
        Assert.Equal(2, settings.Writes.Count);
    }

    [Fact]
    public void Tick_ARemovedLimitOrAMissingSensorRestoresThePowerSettings()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var settings = new PowerSeam { Current = UserSettings };
        var throttle = new ThermalThrottle(seam.SetPaused, StepDown(settings)) { Limit = 75 };
        throttle.Attach(tool);

        Assert.Equal(ThrottleState.Reduced, throttle.Tick(new(76, 70)).State);
        throttle.Limit = null;
        Assert.Equal(ThrottleState.Off, throttle.Tick(new(90, 80)).State);
        Assert.False(throttle.IsPowerReduced);

        // reduced again, then the safety net pauses the tool; without a limit the
        // resume point is not known
        throttle.Limit = 75;
        Assert.Equal(ThrottleState.Reduced, throttle.Tick(new(76, 70)).State);
        Assert.Equal(ThrottleState.Cooling, throttle.Tick(new(80, 70)).State);
        Assert.Equal(77, throttle.ResumeBelow);
        throttle.Limit = null;
        Assert.Null(throttle.ResumeBelow);

        // the sensor went away: the power settings come back, the tool runs again
        Assert.Equal(ThrottleState.Off, throttle.Tick(new(null, null)).State);
        Assert.False(throttle.IsPaused);
        Assert.False(throttle.IsPowerReduced);
        Assert.Equal([ReducedSettings, UserSettings, ReducedSettings, UserSettings], settings.Writes);
        Assert.Equal([(tool, true), (tool, false)], seam.Calls);
    }

    [Fact]
    public async Task SampleAsync_ReleasesThePowerWhenTheRunEnds()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var settings = new PowerSeam { Current = UserSettings };
        var throttle = new ThermalThrottle(seam.SetPaused, StepDown(settings)) { Limit = 60 };
        throttle.Attach(tool);
        var cancellation = new CancellationTokenSource();

        await throttle.SampleAsync(() => { cancellation.Cancel(); return new(70, 65); }, TimeSpan.Zero, cancellation.Token);

        Assert.Equal(ThrottleState.Reduced, throttle.Status?.State); // the last sample reduced the power
        Assert.False(throttle.IsPowerReduced); // the run's end restored the user's settings
        Assert.Equal([ReducedSettings, UserSettings], settings.Writes);
        Assert.Empty(seam.Calls);
    }

    [Fact]
    public void Dispose_ReleasesThePowerSettings()
    {
        var seam = new PauseSeam();
        using var tool = new Process();
        var settings = new PowerSeam { Current = UserSettings };
        var throttle = new ThermalThrottle(seam.SetPaused, StepDown(settings)) { Limit = 75 };
        throttle.Attach(tool);
        Assert.Equal(ThrottleState.Reduced, throttle.Tick(new(76, 70)).State);

        throttle.Dispose();

        Assert.False(throttle.IsPowerReduced);
        Assert.Null(throttle.Process);
        Assert.Equal([ReducedSettings, UserSettings], settings.Writes);
        Assert.Empty(seam.Calls);
    }
}
