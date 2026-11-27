using Microsoft.UI.Xaml;
using Windows.Graphics;
using Transcribe.App.Wizard;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App;

/// <summary>
/// The main window. Two modes share the page host and the navigation bar:
/// the setup wizard (first start / environment problems) and the workbench
/// (a wizard-like processing run: source, source page, output, processing).
/// The "Check environment" button in the header is always available.
/// </summary>
public sealed partial class MainWindow : Window
{
    private enum Mode { Wizard, Workbench }

    private readonly SetupService _service;
    private readonly SetupContext _wizardContext;
    private readonly WorkbenchContext _workbenchContext;
    private readonly RecordingService _recordings;

    private readonly WizardPage[] _wizardPages;
    private readonly WorkbenchPage[] _workbenchPages;
    private Mode _mode;
    private int _wizardIndex;
    private WizardPage? _wizardCurrent;
    private int _workbenchIndex;
    private WorkbenchPage? _workbenchCurrent;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new SizeInt32(940, 680));
        _service = new SetupService();
        _wizardContext = new SetupContext();
        _workbenchContext = new WorkbenchContext { BaseDir = _service.BaseDir };
        _recordings = new RecordingService(
            _service.BaseDir,
            AppPaths.DefaultRecordingsDir,
            milestone: line => DispatcherQueue.TryEnqueue(() => _workbenchCurrent?.ShowMilestone(line)),
            progress: percent => DispatcherQueue.TryEnqueue(() => _workbenchCurrent?.ShowProgress(percent)),
            logLine: line => DispatcherQueue.TryEnqueue(() => _workbenchCurrent?.ShowLogLine(line)));

        _wizardPages =
        [
            new WelcomePage(),
            new SystemPage(),
            new ToolsPage(),
            new ModelsPage(),
            new RecordingsPage(),
            new SpeakersPage(),
            new DonePage(),
        ];
        _workbenchPages =
        [
            new SourcePage(),
            new DevicePage(_recordings),
            new CloudPage(_recordings),
            new LocalPage(this),
            new OutputPage(),
            new ProcessingPage(_recordings),
        ];
        ((ProcessingPage)_workbenchPages[5]).RestartRequested += OnRestartRequested;

        // The wizard only shows while the environment (whisper, llama, plaude
        // CLI) is not set up; otherwise the workbench starts at the source page.
        if (_service.WorkbenchReady())
        {
            _ = InitializeWorkbenchAsync();
        }
        else
        {
            _ = ShowWizardPage(0);
        }
    }

    // -- setup wizard ---------------------------------------------------------

    private async Task ShowWizardPage(int index)
    {
        _mode = Mode.Wizard;
        NavBar.Visibility = Visibility.Visible;
        _wizardIndex = index;
        if (_wizardCurrent is not null)
        {
            _wizardCurrent.StateChanged -= WizardPage_StateChanged;
        }

        var page = _wizardPages[index];
        _wizardCurrent = page;
        PageHost.Content = page;
        page.StateChanged += WizardPage_StateChanged;
        try
        {
            await page.LoadAsync(_wizardContext);
        }
        finally
        {
            UpdateWizardNav();
        }
    }

    private void WizardPage_StateChanged(object? sender, EventArgs e) => UpdateWizardNav();

    private void UpdateWizardNav()
    {
        var page = _wizardPages[_wizardIndex];
        StepText.Text = $"{page.Title}  ({_wizardIndex + 1} of {_wizardPages.Length})";
        BackButton.IsEnabled = _wizardIndex > 0;
        NextButton.Content = _wizardIndex == _wizardPages.Length - 1 ? "Finish" : "Next";
        NextButton.IsEnabled = page.CanGoForward(_wizardContext);
    }

    // -- workbench --------------------------------------------------------------

    /// <summary>
    /// Fills the workbench context from the saved state (recordings directory,
    /// backend, models, hints) and enters the workbench at the given page.
    /// </summary>
    private async Task InitializeWorkbenchAsync()
    {
        var system = await Task.Run(() => _service.DetectSystem());
        _workbenchContext.System = system;
        var envState = EnvironmentState.Load(_service.BaseDir);
        _workbenchContext.Backend = envState?.TryGetValue("backend", out var recorded) == true && recorded is string s
            ? s
            : _service.PickBackend(system);

        var settings = PlaudState.Load(_service.BaseDir);
        var recommendation = _service.RecommendModels(system, _workbenchContext.Backend, settings?.Language ?? "auto");
        _workbenchContext.WhisperModel = settings?.WhisperModel ?? recommendation.Whisper.File;
        _workbenchContext.LlamaModel = settings?.LlamaModel ?? recommendation.Llama.File;
        _workbenchContext.RecordingType = settings?.WhisperRecordingType ?? "general";
        _workbenchContext.Dictionary = settings?.WhisperDictionary;
        _workbenchContext.Language = settings?.Language ?? "auto";
        _workbenchContext.SpeakerAttribution = settings?.SpeakerAttribution ?? false;
        _workbenchContext.HfToken = settings?.HfToken;
        _workbenchContext.DeviceBackend = settings?.Backend ?? "ble";
        _workbenchContext.Mount = settings?.Mount;
        _workbenchContext.RecordingsDir = settings?.RecordingsDir ?? AppPaths.DefaultRecordingsDir;
        _recordings.RecordingsDir = _workbenchContext.RecordingsDir;

        await EnterWorkbench(0);
    }

    private async Task EnterWorkbench(int index)
    {
        _mode = Mode.Workbench;
        _workbenchIndex = index;
        if (_workbenchCurrent is not null)
        {
            _workbenchCurrent.StateChanged -= WorkbenchPage_StateChanged;
        }

        var page = _workbenchPages[index];
        _workbenchCurrent = page;
        PageHost.Content = page;
        page.StateChanged += WorkbenchPage_StateChanged;
        try
        {
            await page.LoadAsync(_workbenchContext);
        }
        finally
        {
            UpdateWorkbenchNav();
        }
    }

    private void WorkbenchPage_StateChanged(object? sender, EventArgs e) => UpdateWorkbenchNav();

    /// <summary>The step names shown in the nav bar (the source page is one step).</summary>
    private string[] WorkbenchSteps() =>
    [
        "Source",
        _workbenchContext.Source switch
        {
            "cloud" => "Plaud cloud",
            "local" => "Audio files",
            _ => "Plaud Note device",
        },
        "Output",
        "Processing",
    ];

    private int WorkbenchStepIndex() => _workbenchIndex switch
    {
        0 => 0,
        1 or 2 or 3 => 1,
        4 => 2,
        _ => 3,
    };

    private void UpdateWorkbenchNav()
    {
        if (_workbenchIndex == 5)
        {
            // the processing page carries its own buttons
            NavBar.Visibility = Visibility.Collapsed;
            return;
        }

        NavBar.Visibility = Visibility.Visible;
        var steps = WorkbenchSteps();
        var step = WorkbenchStepIndex();
        StepText.Text = $"{steps[step]}  ({step + 1} of {steps.Length})";
        BackButton.IsEnabled = _workbenchIndex != 0;
        NextButton.Content = _workbenchIndex == 4 ? "Transcribe" : "Next";
        NextButton.IsEnabled = _workbenchCurrent?.CanGoForward(_workbenchContext) ?? false;
    }

    private int WorkbenchBackTarget() => _workbenchIndex switch
    {
        1 or 2 or 3 => 0,
        4 => _workbenchContext.Source switch
        {
            "cloud" => 2,
            "local" => 3,
            _ => 1,
        },
        _ => 0,
    };

    private void OnRestartRequested(object? sender, EventArgs e)
    {
        _workbenchContext.Items.Clear();
        ((ProcessingPage)_workbenchPages[5]).Reset();
        _ = EnterWorkbench(0);
    }

    // -- navigation bar -----------------------------------------------------------

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (_mode == Mode.Wizard)
        {
            if (_wizardIndex > 0)
            {
                _ = ShowWizardPage(_wizardIndex - 1);
            }
        }
        else if (_workbenchIndex != 0 && _workbenchIndex != 5)
        {
            _ = EnterWorkbench(WorkbenchBackTarget());
        }
    }

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (_mode == Mode.Wizard)
        {
            if (_wizardIndex == _wizardPages.Length - 1)
            {
                // Finish: the DonePage persisted the setup; into the workbench.
                _ = InitializeWorkbenchAsync();
                return;
            }

            _ = ShowWizardPage(_wizardIndex + 1);
            return;
        }

        switch (_workbenchIndex)
        {
            case 0:
                _ = EnterWorkbench(_workbenchContext.Source switch
                {
                    "cloud" => 2,
                    "local" => 3,
                    _ => 1,
                });
                break;
            case 1 or 2 or 3:
                _workbenchCurrent?.CommitSelection(_workbenchContext);
                _ = EnterWorkbench(4);
                break;
            case 4:
                _ = EnterWorkbench(5);
                break;
        }
    }

    // -- check environment ------------------------------------------------------------

    private async void OnCheckEnvironment(object sender, RoutedEventArgs e)
    {
        // WinUI 3: a ContentDialog must get the host's XamlRoot before ShowAsync
        var dialog = new CheckEnvironmentDialog(_service)
        {
            XamlRoot = Content.XamlRoot,
        };
        dialog.WizardRequested += (_, _) => _ = ShowWizardPage(0);
        await dialog.ShowAsync();
    }
}
