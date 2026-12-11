using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Transcribe.Core;

namespace Transcribe.App;

/// <summary>Application entry point; creates the main window on activation.</summary>
public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        AppInstance.GetCurrent().Activated += OnActivated;
        // Unhandled exceptions otherwise terminate the process without a trace
        // (WinUI fail-fast on unhandled UI errors). Log them to the app's data
        // directory so a crash leaves behind what went wrong.
        UnhandledException += (_, e) => LogCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash(e.Exception);
            e.SetObserved();
        };
    }

    // Packaged runs create the window from AppInstance.Activated (single-
    // instance); unpackaged dev runs never fire that event, so the window
    // comes from OnLaunched instead. The null guard ensures both paths (and
    // a relaunch, which re-activates the existing window) never open a second
    // window.
    protected override void OnLaunched(LaunchActivatedEventArgs args) => CreateWindow();

    private void OnActivated(object? sender, AppActivationArguments args) => CreateWindow();

    /// <summary>The XamlRoot of the visible main window, used by content dialogs.</summary>
    internal static XamlRoot? CurrentXamlRoot => (Current as App)?._window?.Content.XamlRoot;

    private void CreateWindow()
    {
        _window ??= new MainWindow();
        _window.Activate();
    }

    private static void LogCrash(Exception? exc)
    {
        if (exc is null)
        {
            return;
        }

        try
        {
            var log = Path.Combine(AppPaths.BaseDir, "crash.log");
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            File.AppendAllText(log, $"=== {DateTime.Now:O} ===\n{exc}\n\n");
        }
        catch
        {
            // logging must never take the app down
        }
    }
}
