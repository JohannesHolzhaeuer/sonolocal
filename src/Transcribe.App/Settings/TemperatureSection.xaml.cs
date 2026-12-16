using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// The temperature section: the machine's CPU and GPU temperatures as they
/// are read now (refreshed every two seconds while the section is shown) and
/// the limit the run's throttle holds the machine below (<see
/// cref="ThermalThrottle"/>; saved in <c>transcribe.json</c>). The limit is
/// the processing view's too: whichever place changes it, the other shows it.
/// </summary>
public sealed partial class TemperatureSection : SettingsSection
{
    private readonly SettingsPage _hub;
    private readonly ResourceMonitor _resources = new();
    private readonly DispatcherTimer _timer;
    private WorkbenchContext? _context;
    private int _reading;

    public TemperatureSection(SettingsPage hub)
    {
        InitializeComponent();
        _hub = hub;
        _hub.Throttle.LimitChanged += limit => DispatcherQueue.TryEnqueue(() => SelectLimit(limit));
        // the readings are taken off the UI thread; a tick while a read is
        // still running is skipped
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => _ = RefreshTemperaturesAsync();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public override string Title => "Temperature";

    public override string Glyph => "\uE9CA";

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        // the list keeps a limit outside the regular steps visible (the
        // throttle's value is the saved one); the box shows the limit in
        // effect, which is not a change
        LimitBox.ItemsSource = ThermalThrottle.LimitOptions(_hub.Throttle.Limit);
        SelectLimit(_hub.Throttle.Limit);
        return Task.CompletedTask;
    }

    /// <summary>Reads the sensors and shows the line (the throttle's: temperatures, limit, cooling).</summary>
    private async Task RefreshTemperaturesAsync()
    {
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var throttle = _hub.Throttle;
            var temperatures = await Task.Run(_resources.ReadTemperatures);
            // the throttle pauses the tool above the limit (the safety net) and
            // reduces the power before that; otherwise it runs (or no limit is set)
            var state = throttle.IsPaused ? ThrottleState.Cooling
                : throttle.IsPowerReduced ? ThrottleState.Reduced
                : ThrottleState.Running;
            TemperatureText.Text = new ThrottleStatus(temperatures, throttle.Limit, state, throttle.ResumeBelow).Describe();
        }
        finally
        {
            Interlocked.Exchange(ref _reading, 0);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _ = RefreshTemperaturesAsync();
        _timer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => _timer.Stop();

    /// <summary>Applies the picked limit to the throttle (it tells the processing view) and saves it.</summary>
    private void OnLimitChanged(object sender, SelectionChangedEventArgs e)
    {
        // the box shows the limit in effect when the section loads: that
        // selection is not a change (the event may arrive after the load)
        if (LimitBox.SelectedItem is not TemperatureLimitChoice item || item.Limit == _hub.Throttle.Limit)
        {
            return;
        }

        var limit = item.Limit;
        _hub.Throttle.Limit = limit;
        if (_context is not { } context)
        {
            return;
        }

        AppState.SaveMaxTemperature(limit, context.BaseDir);
        _ = RefreshTemperaturesAsync();
    }

    /// <summary>Shows the throttle's limit in the box (it changed elsewhere), without saving it again.</summary>
    private void SelectLimit(int? limit) => LimitBox.SelectedItem = TemperatureLimitChoice.Of(limit);
}
