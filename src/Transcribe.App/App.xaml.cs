using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Transcribe.App;

/// <summary>Application entry point; creates the main window on activation.</summary>
public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        AppInstance.GetCurrent().Activated += OnActivated;
    }

    // Packaged runs create the window from AppInstance.Activated (single-
    // instance); unpackaged dev runs never fire that event, so the window
    // comes from OnLaunched instead. The null guard ensures both paths (and
    // a relaunch, which re-activates the existing window) never open a second
    // window.
    protected override void OnLaunched(LaunchActivatedEventArgs args) => CreateWindow();

    private void OnActivated(object sender, AppActivationArguments args) => CreateWindow();

    private void CreateWindow()
    {
        _window ??= new MainWindow();
        _window.Activate();
    }
}
