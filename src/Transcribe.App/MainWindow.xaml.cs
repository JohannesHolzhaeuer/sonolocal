using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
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
