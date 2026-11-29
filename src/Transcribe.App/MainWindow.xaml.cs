using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Transcribe.App.Settings;
using Transcribe.App.Wizard;
using Transcribe.App.Workbench;
using Transcribe.Core;
using WinRT.Interop;
using Windows.Graphics;

namespace Transcribe.App;

/// <summary>
/// The main window. Two modes share the page host and the navigation bar:
/// the setup wizard (first start / environment problems) and the workbench
/// (a wizard-like processing run: source, source page, output, processing).
/// The settings pages (the profiles, the environment check) are non-modal:
/// they are shown over the current page, which stays alive underneath.
/// "Check environment" in the header is always available.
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
    private readonly EnvironmentPage _environmentPage;
    private readonly ProfilesPage _profilesPage;
    private Mode _mode;
    private int _wizardIndex;
    private WizardPage? _wizardCurrent;
    private int _workbenchIndex;
    private WorkbenchPage? _workbenchCurrent;

    // the settings page currently shown (over the mode's page), and the
    // mode/page it returns to (recorded once, so switching between the two
    // settings pages keeps the original return target)
    private SettingsPage? _settingsCurrent;
    private (Mode Mode, int Index)? _settingsReturn;

    public MainWindow()
    {
        InitializeComponent();
        ResizeToDesired();
        StartMinSizeHook();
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
            new ProcessingPage(_recordings),
        ];
        ((ProcessingPage)_workbenchPages[4]).RestartRequested += OnRestartRequested;
        _environmentPage = new EnvironmentPage(_service);
        _profilesPage = new ProfilesPage();
        _environmentPage.WizardRequested += OnEnvironmentWizardRequested;
        _profilesPage.ProfilesSaved += OnProfilesSaved;
        foreach (var page in _workbenchPages)
        {
            page.NewProfileRequested += OnNewProfileRequested;
        }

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
        // a settings page is over the wizard: its nav (Back only) is up
        if (_settingsCurrent is not null)
        {
            return;
        }

        NextButton.Visibility = Visibility.Visible;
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
        // each tool may be installed for its own backend (llama on an Intel
        // GPU runs SYCL while whisper runs Vulkan/CPU)
        _workbenchContext.WhisperBackend = envState is null
            ? _service.PickToolBackend(system, "whisper")
            : Provisioner.ToolBackendFor(envState, "whisper") ?? _workbenchContext.Backend;
        _workbenchContext.LlamaBackend = envState is null
            ? _service.PickToolBackend(system, "llama")
            : Provisioner.ToolBackendFor(envState, "llama") ?? _workbenchContext.Backend;

        var settings = PlaudState.Load(_service.BaseDir);
        var recommendation = _service.RecommendModels(system, _workbenchContext.Backend, settings?.Language ?? "auto");
        _workbenchContext.WhisperModel = settings?.WhisperModel ?? recommendation.Whisper.File;
        _workbenchContext.LlamaModel = settings?.LlamaModel ?? recommendation.Llama.File;
        _workbenchContext.RecordingType = settings?.WhisperRecordingType ?? "general";
        _workbenchContext.Dictionary = settings?.WhisperDictionary;
        _workbenchContext.Language = settings?.Language ?? "auto";
        _workbenchContext.AudioEnhance = settings?.AudioEnhance ?? false;
        _workbenchContext.SpeakerAttribution = settings?.SpeakerAttribution ?? false;
        _workbenchContext.HfToken = settings?.HfToken;
        _workbenchContext.Profiles = settings?.Profiles ?? [];
        _workbenchContext.DeviceBackend = settings?.Backend ?? "ble";
        _workbenchContext.Mount = settings?.Mount;
        _workbenchContext.RecordingsDir = settings?.RecordingsDir ?? AppPaths.DefaultRecordingsDir;
        // the remembered input source: the start skips the source page and
        // opens the file list of the remembered source directly
        _workbenchContext.Source = settings?.Source ?? "device";
        _workbenchContext.RememberSource = settings?.Source is not null;
        _recordings.RecordingsDir = _workbenchContext.RecordingsDir;

        await EnterWorkbench(WorkbenchEntryPage());
    }

    /// <summary>
    /// The page a new run starts on: the remembered source's file list when a
    /// source is remembered (the source page is skipped), the source page
    /// otherwise.
    /// </summary>
    private int WorkbenchEntryPage() => _workbenchContext.RememberSource
        ? _workbenchContext.Source switch
        {
            "cloud" => 2,
            "local" => 3,
            _ => 1,
        }
        : 0;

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

    /// <summary>The step names shown in the nav bar (the source page and the file list are one step each).</summary>
    private string[] WorkbenchSteps() =>
    [
        "Source",
        _workbenchContext.Source switch
        {
            "cloud" => "Plaud cloud",
            "local" => "Audio files",
            _ => "Plaud Note device",
        },
        "Processing",
    ];

    private int WorkbenchStepIndex() => _workbenchIndex switch
    {
        0 => 0,
        1 or 2 or 3 => 1,
        _ => 2,
    };

    private void UpdateWorkbenchNav()
    {
        // a settings page is over the workbench: its nav (Back only) is up
        if (_settingsCurrent is not null)
        {
            return;
        }

        if (_workbenchIndex == 4)
        {
            // the processing page carries its own buttons
            NavBar.Visibility = Visibility.Collapsed;
            return;
        }

        NextButton.Visibility = Visibility.Visible;
        NavBar.Visibility = Visibility.Visible;
        var steps = WorkbenchSteps();
        var step = WorkbenchStepIndex();
        StepText.Text = $"{steps[step]}  ({step + 1} of {steps.Length})";
        BackButton.IsEnabled = _workbenchIndex != 0;
        // the file list is the last step before the run starts
        NextButton.Content = _workbenchIndex is 1 or 2 or 3 ? "Transcribe" : "Next";
        NextButton.IsEnabled = _workbenchCurrent?.CanGoForward(_workbenchContext) ?? false;
    }

    // the only page you can go back from is the file list, to the source page
    private int WorkbenchBackTarget() => 0;

    private void OnRestartRequested(object? sender, EventArgs e)
    {
        _workbenchContext.Items.Clear();
        ((ProcessingPage)_workbenchPages[4]).Reset();
        // like the start: a remembered source skips the source page
        _ = EnterWorkbench(WorkbenchEntryPage());
    }

    // -- navigation bar -----------------------------------------------------------

    private void OnBack(object sender, RoutedEventArgs e)
    {
        // a settings page: Back returns to the page it came from (discarding
        // any changes the user made on it)
        if (_settingsCurrent is not null)
        {
            _ = CloseSettingsAsync();
            return;
        }

        if (_mode == Mode.Wizard)
        {
            if (_wizardIndex > 0)
            {
                _ = ShowWizardPage(_wizardIndex - 1);
            }
        }
        else if (_workbenchIndex != 0 && _workbenchIndex != 4)
        {
            _ = EnterWorkbench(WorkbenchBackTarget());
        }
    }

    private async void OnNext(object sender, RoutedEventArgs e)
    {
        // the settings page's action button (the profiles' "Save"); the page's
        // event handler updates the context and returns to the page below
        if (_settingsCurrent is { } settingsPage)
        {
            await settingsPage.InvokeActionAsync();
            return;
        }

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
                // the source page's commit: remembers (or forgets) the choice
                // for the next start
                _workbenchCurrent?.CommitSelection(_workbenchContext);
                _ = EnterWorkbench(_workbenchContext.Source switch
                {
                    "cloud" => 2,
                    "local" => 3,
                    _ => 1,
                });
                break;
            case 1 or 2 or 3:
                // the file list's "Transcribe" starts the run with the marked files
                _workbenchCurrent?.CommitSelection(_workbenchContext);
                _ = EnterWorkbench(4);
                break;
        }
    }

    // -- open recordings folder ---------------------------------------------------------

    /// <summary>
    /// Opens the recordings folder in Explorer, always available from the
    /// header. The folder is created if it does not exist yet (it holds the
    /// transcripts and summaries once a run has produced them).
    /// </summary>
    private void OnOpenRecordingsFolder(object sender, RoutedEventArgs e)
    {
        var dir = _workbenchContext.RecordingsDir
            ?? PlaudState.Load(_service.BaseDir)?.RecordingsDir
            ?? AppPaths.DefaultRecordingsDir;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    // -- settings pages (profiles, environment) --------------------------------------

    private async void OnCheckEnvironment(object sender, RoutedEventArgs e)
    {
        // the environment check is a page over the current one (not a modal
        // dialog), so the page below stays alive: a workbench's file rows and
        // a run in progress survive the detour and keep reporting
        await OpenSettingsAsync(_environmentPage);
    }

    /// <summary>
    /// Shows <paramref name="page"/> in the settings card over the current
    /// page. The current page is not left (no LoadAsync re-run, no state
    /// loss); "Back" in the nav bar returns to it.
    /// </summary>
    private async Task OpenSettingsAsync(SettingsPage page)
    {
        _settingsReturn ??= _mode == Mode.Wizard
            ? (Mode.Wizard, _wizardIndex)
            : (Mode.Workbench, _workbenchIndex);
        _settingsCurrent = page;
        SettingsHost.Content = page;
        SettingsCard.Visibility = Visibility.Visible;
        NavBar.Visibility = Visibility.Visible;
        StepText.Text = page.Title;
        BackButton.IsEnabled = true;
        // the page's action (the profiles' "Save") replaces "Next": pinned at
        // the window's bottom while the page content scrolls
        if (page.ActionLabel is { } label)
        {
            NextButton.Visibility = Visibility.Visible;
            NextButton.Content = label;
            NextButton.IsEnabled = true;
        }
        else
        {
            NextButton.Visibility = Visibility.Collapsed;
        }

        await page.LoadAsync(_workbenchContext);
    }

    private Task CloseSettingsAsync()
    {
        var target = _settingsReturn;
        _settingsReturn = null;
        _settingsCurrent = null;
        SettingsHost.Content = null;
        SettingsCard.Visibility = Visibility.Collapsed;
        return target is { } t
            ? t.Mode == Mode.Wizard ? ShowWizardPage(t.Index) : EnterWorkbench(t.Index)
            : Task.CompletedTask;
    }

    private void OnNewProfileRequested(object? sender, EventArgs e) => _ = OpenSettingsAsync(_profilesPage);

    private async void OnProfilesSaved(object? sender, IReadOnlyList<Profile> profiles)
    {
        _workbenchContext.Profiles = profiles;
        await CloseSettingsAsync();
        // the page below kept its rows (the settings page is an overlay);
        // update their profile boxes to the saved list
        _workbenchCurrent?.RefreshProfiles(profiles);
    }

    private async void OnEnvironmentWizardRequested(object? sender, EventArgs e)
    {
        // into the wizard: the settings page (and its return target) is
        // dropped, wizard Back goes to the wizard's previous page
        _settingsReturn = null;
        _settingsCurrent = null;
        SettingsHost.Content = null;
        SettingsCard.Visibility = Visibility.Collapsed;
        await ShowWizardPage(0);
    }

    // -- minimum window size -------------------------------------------------------------

    // The window has no XAML MinWidth/MinHeight (a WinUI 3 gap), and below a
    // certain size the layout falls apart: the page column is 720 DIU wide
    // (the widest rows - the two 300-DIU model pickers, the five 100-DIU VAD
    // boxes - only fit at that width, plus the paddings), and header + content
    // + nav bar need a minimum height. The minimum is therefore enforced on
    // the native window procedure: every WM_GETMINMAXINFO is answered with it,
    // which covers manual resizing, the maximize toggle and the DWM. The
    // values are device-independent; WM_GETMINMAXINFO expects physical pixels,
    // so they are converted with the window's DPI when the hook is installed.
    private const int MinWidthDiu = 834;   // 720 DIU page column + margins
    private const int MinHeightDiu = 540;  // header + a full page + the nav bar
    private const int DesiredWidthDiu = 1200;
    private const int DesiredHeightDiu = 780;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point PtReserved;
        public Point PtMaxSize;
        public Point PtMaxPosition;
        public Point PtMinTrackSize;
        public Point PtMaxTrackSize;
    }

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const int GWLP_WNDPROC = -4;
    private const uint WM_GETMINMAXINFO = 0x0024;

    // both rooted so the GC never collects the hook while it is installed
    private static WndProc? _minSizeHook;
    private static WndProc? _previousWndProc;
    private static int _minTrackWidth;
    private static int _minTrackHeight;

    /// <summary>
    /// Opens the window at the smaller of the desired size and the work area,
    /// so the title bar stays on screen on any monitor.
    /// </summary>
    private void ResizeToDesired()
    {
        var scale = PrimaryScreenDpi() / 96.0;
        if (!SystemParametersInfo(SPI_GETWORKAREA, 0, out var work, 0))
        {
            return;
        }

        var width = (int)Math.Min(DesiredWidthDiu * scale, work.Right - work.Left);
        var height = (int)Math.Min(DesiredHeightDiu * scale, work.Bottom - work.Top);
        AppWindow.Resize(new SizeInt32(width, height));
    }

    /// <summary>
    /// Installs the minimum-size hook once the window is fully up: WinUI
    /// replaces the window procedure during activation, so the previous proc
    /// must be captured only after the first frame (installing during the
    /// constructor would forward messages to a transient bootstrap proc).
    /// </summary>
    private async void StartMinSizeHook()
    {
        await Task.Delay(300).ConfigureAwait(true);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_minSizeHook is not null)
                {
                    return;
                }

                var hwnd = WindowNative.GetWindowHandle(this);
                if (hwnd == IntPtr.Zero)
                {
                    return;
                }

                var dpi = GetDpiForWindow(hwnd);
                var scale = (dpi > 0 ? dpi : 96) / 96.0;
                _minTrackWidth = (int)(MinWidthDiu * scale);
                _minTrackHeight = (int)(MinHeightDiu * scale);
                _previousWndProc = (WndProc)Marshal.GetDelegateForFunctionPointer(
                    GetWindowLongPtr(hwnd, GWLP_WNDPROC), typeof(WndProc));
                _minSizeHook = MinSizeWndProc;
                SetWindowLongPtr(hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_minSizeHook));
            });

            await Task.Delay(200).ConfigureAwait(true);
        }
    }

    private static IntPtr MinSizeWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            info.PtMinTrackSize = new Point { X = _minTrackWidth, Y = _minTrackHeight };
            Marshal.StructureToPtr(info, lParam, false);
            return IntPtr.Zero;
        }

        return _previousWndProc is null
            ? DefWindowProcPtr(hWnd, msg, wParam, lParam)
            : _previousWndProc(hWnd, msg, wParam, lParam);
    }

    // explicit W entry points: the unsuffixed P/Invoke resolved to the 32-bit
    // Get/SetWindowLong here, which truncates 64-bit window procedures
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW", SetLastError = true)]
    private static extern IntPtr DefWindowProcPtr(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out Rect pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, uint dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private const uint SPI_GETWORKAREA = 0x0030;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const uint MDT_EFFECTIVE_DPI = 0;

    /// <summary>The effective DPI of the monitor the cursor is on (96 on failure).</summary>
    private static uint PrimaryScreenDpi()
    {
        if (GetCursorPos(out var pos))
        {
            var monitor = MonitorFromPoint(pos, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero
                && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpi, out _) == 0 && dpi > 0)
            {
                return dpi;
            }
        }

        return 96;
    }
}
