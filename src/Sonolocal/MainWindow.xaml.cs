using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sonolocal.App.Settings;
using Sonolocal.App.Wizard;
using Sonolocal.App.Workbench;
using Sonolocal.Core;
using WinRT.Interop;

namespace Sonolocal.App;

/// <summary>
/// The main window. Two modes share the page host and the navigation bar:
/// the setup wizard (first start / environment problems) and the workbench
/// (the recordings library, the audio file list, the processing run and a
/// recording's details). The settings page is non-modal: it is shown over the
/// current page, which stays alive underneath. The gear button in the header
/// is always available.
/// </summary>
public sealed partial class MainWindow : Window
{
    private enum Mode { Wizard, Workbench }

    // the workbench pages, by index of _workbenchPages
    private const int LibraryIndex = 0;
    private const int FileListIndex = 1;
    private const int ProcessingIndex = 2;
    private const int DetailIndex = 3;

    private readonly SetupService _service;
    private readonly SetupContext _wizardContext;
    private readonly WorkbenchContext _workbenchContext;
    private readonly RecordingService _recordings;

    private readonly WizardPage[] _wizardPages;
    private readonly WorkbenchPage[] _workbenchPages;
    private readonly SettingsPage _settingsPage;
    private Mode _mode;
    private int _wizardIndex;
    private WizardPage? _wizardCurrent;
    private int _workbenchIndex;
    private WorkbenchPage? _workbenchCurrent;

    // whether the settings page is shown (over the mode's page), and the
    // mode/page it returns to
    private bool _settingsOpen;
    private (Mode Mode, int Index)? _settingsReturn;

    public MainWindow()
    {
        InitializeComponent();
        // The Mica material of Windows 11 app windows (the Settings app
        // look): the pages sit on it and their items are the cards. On
        // Windows 10 it falls back to the solid window background.
        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
        // The header row is the title bar (AppTitleBar): the window's content
        // extends into the title bar, so the Mica material reaches the top
        // edge and only the caption buttons (minimize, maximize, close) are
        // drawn by the system - the look of the Windows 11 apps. The header's
        // buttons stay clickable; dragging the rest of the header moves the
        // window. The tall caption buttons match the 48 px header.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }
        // ApplicationIcon embeds the Win32 executable icon, but WinUI does not
        // automatically use it for the title bar/Alt-Tab. Set both via AppWindow.
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));
        StartMaximized();
        StartMinSizeHook();
        _service = new SetupService();
        _wizardContext = new SetupContext();
        _workbenchContext = new WorkbenchContext { BaseDir = _service.BaseDir };
        _recordings = new RecordingService(
            _service.BaseDir,
            AppPaths.DefaultRecordingsDir,
            milestone: line => DispatcherQueue.TryEnqueue(() => _workbenchCurrent?.ShowMilestone(line)),
            progress: percent => DispatcherQueue.TryEnqueue(() => _workbenchCurrent?.ShowProgress(percent)),
            logLine: line => DispatcherQueue.TryEnqueue(() => _workbenchCurrent?.ShowLogLine(line)),
            modelDownloadProgress: progress => DispatcherQueue.TryEnqueue(
                () => _workbenchCurrent?.ShowModelDownloadProgress(progress)),
            // ProcessingPage coalesces these full snapshots before marshalling to the UI thread.
            liveOutput: update => _workbenchCurrent?.ShowLiveOutput(update),
            // the summary card image is rendered offline right after the summary
            cardImageRenderer: CardImageRenderer.RenderAsync,
            // the step that is about to run: the processing page shows its output only
            stepStarted: update => DispatcherQueue.TryEnqueue(() => _workbenchCurrent?.ShowStepStarted(update)),
            // a model added through the Hugging Face search may come from a
            // gated repository: the run's downloads go as the signed-in user
            // (the token is read when a download starts, so a renewed one is used)
            seams: new RecordingService.RecordingServiceSeams
            {
                DownloadFile = (url, dest, progress, token) => Provisioner.DefaultDownloadFileAuthorized(
                    url, HuggingFaceHub.Authorization(_workbenchContext.HfToken), dest, progress, token),
            });

        _wizardPages =
        [
            new WelcomePage(),
            new SystemPage(),
            new ToolsPage(),
            new ModelsPage(this),
            new RecordingsPage(this),
            new SpeakersPage(),
            new DonePage(),
        ];
        _workbenchPages =
        [
            new SourcePage(),
            new LocalPage(this),
            new ProcessingPage(_recordings),
            new DetailPage(),
        ];
        var processing = (ProcessingPage)_workbenchPages[ProcessingIndex];
        // a run that ended in a crash while the APU's power was reduced: the
        // user's power settings come back before anything else
        PowerStepDown.Recover(PowerStepDown.RecoveryFile(AppPaths.BaseDir));
        // the saved temperature limit applies from the start: the processing
        // view and the settings' temperature section show the throttle's value
        processing.Throttle.Limit = AppState.Load(_service.BaseDir)?.MaxTemperature;
        processing.RestartRequested += OnRestartRequested;
        processing.HomeRequested += OnRestartRequested;
        processing.DetailsRequested += OnDetailsRequested;
        // The processing page fills the page area: its MinHeight follows the page
        // viewport, so the output pane takes the remaining height instead of a
        // fixed height (the page sizes that row itself). A maximized window shows
        // every element without scrolling; when the window is too small for the
        // content the page grows beyond the viewport and the window scrolls
        // instead of clipping.
        processing.SetBinding(FrameworkElement.MinHeightProperty, new Microsoft.UI.Xaml.Data.Binding
        {
            Source = PageScroll,
            Path = new PropertyPath(nameof(ScrollViewer.ViewportHeight)),
        });
        var library = (SourcePage)_workbenchPages[LibraryIndex];
        library.ImportRequested += (_, _) =>
        {
            _workbenchPages[LibraryIndex].CommitSelection(_workbenchContext);
            _ = EnterWorkbench(FileListIndex);
        };
        library.ResumeRequested += (_, item) => ResumeRecording(item.Id);
        ((DetailPage)_workbenchPages[DetailIndex]).ResumeRequested += (_, id) => ResumeRecording(id);
        library.DetailsRequested += OnDetailsRequested;
        ((DetailPage)_workbenchPages[DetailIndex]).BackRequested += (_, _) => _ = EnterWorkbench(LibraryIndex);
        _settingsPage = new SettingsPage(this, _service, processing.Throttle);
        _settingsPage.ProfilesSaved += OnProfilesSaved;
        _settingsPage.WizardRequested += OnSettingsWizardRequested;
        _settingsPage.DirectoriesChanged += OnDirectoriesChanged;
        foreach (var page in _workbenchPages)
        {
            page.NewProfileRequested += OnNewProfileRequested;
        }

        // The wizard only shows while whisper/llama or the local recordings
        // directory are not set up; otherwise the recordings library opens.
        if (_service.WorkbenchReady())
        {
            _ = InitializeWorkbenchAsync();
        }
        else
        {
            _ = ShowWizardPage(0);
        }

        ((FrameworkElement)Content).Loaded += OnContentLoaded;
    }

    private async void OnContentLoaded(object sender, RoutedEventArgs e)
    {
        ((FrameworkElement)Content).Loaded -= OnContentLoaded;
        await CheckToolUpdatesAsync();
    }

    /// <summary>
    /// Best-effort background release check: offline/API failures never hold up
    /// startup. Real updates are offered once the loaded window can host a dialog.
    /// </summary>
    private async Task CheckToolUpdatesAsync(bool offerUpdates = true)
    {
        try
        {
            var updates = await Task.Run(() =>
                new ToolUpdateChecker(new Provisioner(_service.BaseDir)).CheckAsync());
            _settingsPage.SetAvailableUpdates(updates);
            if (updates.Count == 0)
            {
                ToolUpdateIndicator.Visibility = Visibility.Collapsed;
                ToolTipService.SetToolTip(SettingsButton, "Settings");
                return;
            }

            ToolUpdateIndicator.Visibility = Visibility.Visible;
            var versions = string.Join("\n", updates.Select(u => $"{u.Spec.Name}: {u.InstalledVersion} → {u.LatestVersion}"));
            ToolTipService.SetToolTip(
                SettingsButton,
                $"Tool updates available: {versions.Replace("\n", ", ")}. Open the settings.");
            var processing = (ProcessingPage)_workbenchPages[2];
            if (!offerUpdates || processing.IsRunning)
            {
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = updates.Count == 1 ? "A tool update is available" : "Tool updates are available",
                Content = new TextBlock
                {
                    Text = $"Update the installed tools to their newest releases?\n\n{versions}",
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                },
                PrimaryButtonText = "Update now",
                CloseButtonText = "Not now",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary || processing.IsRunning)
            {
                return;
            }

            await OpenSettingsAsync();
            await _settingsPage.ApplyAvailableUpdatesAsync();
            await CheckToolUpdatesAsync(offerUpdates: false);
        }
        catch (Exception)
        {
            // A release check and update confirmation are advisory. In particular,
            // closing the window while the network request runs must stay harmless.
        }
    }

    // -- setup wizard ---------------------------------------------------------

    private async Task ShowWizardPage(int index)
    {
        _mode = Mode.Wizard;
        NavBar.Visibility = Visibility.Visible;
        // the recordings library needs the set-up environment: the title bar's
        // microphone button is off until the workbench opens
        RecordingsButton.IsEnabled = false;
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
        // the settings page is over the wizard: its nav (Back only) is up
        if (_settingsOpen)
        {
            return;
        }

        NextButton.Visibility = Visibility.Visible;
        var page = _wizardPages[_wizardIndex];
        StepText.Text = $"{page.Title}  ({_wizardIndex + 1} of {_wizardPages.Length})";
        BackButton.IsEnabled = _wizardIndex > 0;
        SetNextAction(
            _wizardIndex == _wizardPages.Length - 1 ? "Finish" : "Next",
            _wizardIndex == _wizardPages.Length - 1 ? Symbol.Accept : Symbol.Forward);
        NextButton.IsEnabled = page.CanGoForward(_wizardContext);
    }

    // -- workbench --------------------------------------------------------------

    /// <summary>
    /// Fills the workbench context from the saved state (recordings directory,
    /// backend, models, hints) and enters the workbench at the given page.
    /// </summary>
    private async Task InitializeWorkbenchAsync()
    {
        var system = await Task.Run(() => SetupService.DetectSystem());
        _workbenchContext.System = system;
        var envState = EnvironmentState.Load(_service.BaseDir);
        _workbenchContext.Backend = envState?.TryGetValue("backend", out var recorded) == true && recorded is string s
            ? s
            : SetupService.PickBackend(system);
        // each tool may be installed for its own backend (llama on an Intel
        // GPU runs SYCL while whisper runs Vulkan/CPU)
        _workbenchContext.WhisperBackend = envState is null
            ? SetupService.PickToolBackend(system, "whisper")
            : Provisioner.ToolBackendFor(envState, "whisper") ?? _workbenchContext.Backend;
        _workbenchContext.LlamaBackend = envState is null
            ? SetupService.PickToolBackend(system, "llama")
            : Provisioner.ToolBackendFor(envState, "llama") ?? _workbenchContext.Backend;

        var settings = AppState.Load(_service.BaseDir);
        var recommendationLanguage = Profile.RecommendationLanguage(settings?.Profiles ?? []);
        var recommendation = SetupService.RecommendModels(system, _workbenchContext.Backend, recommendationLanguage);
        _workbenchContext.WhisperModel = settings?.WhisperModel ?? recommendation.Whisper.File;
        _workbenchContext.LlamaModel = settings?.LlamaModel ?? recommendation.Llama.File;
        _workbenchContext.RecordingType = settings?.WhisperRecordingType ?? "general";
        _workbenchContext.Dictionary = settings?.WhisperDictionary;
        _workbenchContext.SummaryLanguage = settings?.SummaryLanguage;
        _workbenchContext.AudioEnhance = settings?.AudioEnhance ?? true;
        _workbenchContext.SpeakerAttribution = settings?.SpeakerAttribution ?? false;
        _workbenchContext.HfToken = settings?.HfToken;
        _workbenchContext.HubModels = settings?.HubModels ?? [];
        _workbenchContext.Profiles = settings?.Profiles ?? [];
        _workbenchContext.DeviceBackend = settings?.Backend ?? "ble";
        _workbenchContext.Mount = settings?.Mount;
        _workbenchContext.RecordingsDir = settings?.RecordingsDir ?? AppPaths.DefaultRecordingsDir;
        _workbenchContext.ModelsDir = settings?.ModelsDir ?? ModelStore.ModelsRoot(_service.BaseDir);
        // the remembered input source: the start skips the source page and
        // opens the file list of the remembered source directly
        _workbenchContext.Source = "local";
        _workbenchContext.RememberSource = false;
        _recordings.RecordingsDir = _workbenchContext.RecordingsDir;
        _recordings.ModelsDir = _workbenchContext.ModelsDir;

        await EnterWorkbench(WorkbenchEntryPage());
    }

    /// <summary>The recordings library always opens first, including "Start again".</summary>
    private static int WorkbenchEntryPage() => 0;

    private async Task EnterWorkbench(int index)
    {
        _mode = Mode.Workbench;
        RecordingsButton.IsEnabled = true;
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
    private static string[] WorkbenchSteps() => ["Recordings", "Audio files", "Processing"];

    private int WorkbenchStepIndex() => _workbenchIndex;

    /// <summary>
    /// The pages that carry their own buttons (the library, the processing
    /// page and a recording's details): the nav bar stays hidden on them.
    /// </summary>
    private bool PageHasOwnNavigation => _workbenchIndex is LibraryIndex or ProcessingIndex or DetailIndex;

    private void UpdateWorkbenchNav()
    {
        // the settings page is over the workbench: its nav (Back only) is up
        if (_settingsOpen)
        {
            return;
        }

        if (PageHasOwnNavigation)
        {
            NavBar.Visibility = Visibility.Collapsed;
            return;
        }

        NavBar.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Visible;
        NextButton.Visibility = Visibility.Visible;
        var steps = WorkbenchSteps();
        var step = WorkbenchStepIndex();
        StepText.Text = $"{steps[step]}  ({step + 1} of {steps.Length})";
        BackButton.IsEnabled = _workbenchIndex != LibraryIndex;
        // the file list is the last step before the run starts
        SetNextAction(
            _workbenchIndex == FileListIndex ? "Transcribe" : "Next",
            _workbenchIndex == FileListIndex ? Symbol.Play : Symbol.Forward);
        NextButton.IsEnabled = _workbenchCurrent?.CanGoForward(_workbenchContext) ?? false;
    }

    private void SetNextAction(string label, Symbol symbol)
    {
        NextButtonText.Text = label;
        NextButtonIcon.Symbol = symbol;
        AutomationProperties.SetName(NextButton, label);
    }

    // the pages that go back return to the recordings library: the file list and a recording's details
    private static int WorkbenchBackTarget() => 0;

    private void OnRestartRequested(object? sender, EventArgs e)
    {
        _workbenchContext.Items.Clear();
        ((ProcessingPage)_workbenchPages[ProcessingIndex]).Reset();
        // like the start: a remembered source skips the source page
        _ = EnterWorkbench(WorkbenchEntryPage());
    }

    /// <summary>
    /// Shows a recording's details: the library tile (a click on the tile or
    /// its details button) and the processing page's "Show details" (once a
    /// run ended) ask for them.
    /// </summary>
    private void OnDetailsRequested(object? sender, LibraryEntry entry)
    {
        ((DetailPage)_workbenchPages[DetailIndex]).Show(entry);
        _ = EnterWorkbench(DetailIndex);
    }

    /// <summary>
    /// Processes the steps a recording of the library is still missing (the
    /// library tile's and the detail view's "Resume processing"). A dialog
    /// asks where the run is to start: where the recording stopped (its
    /// finished steps stay) or at one of the steps the recording's settings
    /// enable - the outputs of that step and of every later one are moved to
    /// the Recycle Bin first (see <see cref="RecordingResetter"/>). The
    /// recording's saved settings stay, so its profile decides the leftover
    /// steps (the processing page's "Change profile ..." button adjusts it
    /// before the next run).
    /// </summary>
    private async void ResumeRecording(string id)
    {
        if (!await ChooseResumeStepAsync(id))
        {
            return;
        }

        var settings = AppState.LoadFileSettings(id, _workbenchContext.BaseDir) ?? new FileSettings();
        _workbenchContext.Items =
        [
            new WorkbenchItem(new RecordingService.WorkItem(id, "local"), id, "resume", true, null)
            {
                Settings = settings,
            },
        ];
        ((ProcessingPage)_workbenchPages[ProcessingIndex]).Reset();
        _ = EnterWorkbench(ProcessingIndex);
    }

    /// <summary>A choice of the resume dialog: no step (where the recording stopped) or the step the run starts at.</summary>
    private sealed record ResumeChoice(ProcessingStep? Step, string Title)
    {
        public override string ToString() => Title;
    }

    /// <summary>
    /// The steps a run can be resumed at, in the pipeline's order, with the
    /// labels of the processing page (see <see cref="RecordingResetter.ResumeSteps"/>).
    /// </summary>
    private static readonly (ProcessingStep Step, string Label)[] ResumeSteps =
    [
        (ProcessingStep.Enhance, "Improve audio"),
        (ProcessingStep.Transcribe, "Transcription"),
        (ProcessingStep.Attribute, "Speaker attribution"),
        (ProcessingStep.Correct, "Spelling correction"),
        (ProcessingStep.Summarize, "Summary"),
    ];

    /// <summary>
    /// Asks where the run of <paramref name="id"/> starts and, for a step,
    /// moves the outputs of that step and of every later one to the Recycle
    /// Bin. Returns whether the run may start: the dialog was confirmed and
    /// the reset, if one was chosen, succeeded (or the user chose to resume
    /// anyway after a reset that stopped halfway).
    /// </summary>
    private async Task<bool> ChooseResumeStepAsync(string id)
    {
        var settings = AppState.LoadFileSettings(id, _workbenchContext.BaseDir) ?? new FileSettings();
        var resolved = Profile.Resolve(
            settings, _workbenchContext.Profiles, null,
            _workbenchContext.SpeakerAttribution, _workbenchContext.AudioEnhance);
        var dir = _workbenchContext.RecordingsDir;
        var choices = new List<ResumeChoice>
        {
            new(null, "Where it stopped (finished steps stay)"),
        };
        foreach (var (step, label) in ResumeSteps)
        {
            if (IsStepEnabled(step, resolved))
            {
                var state = RecordingResetter.HasOutputs(dir, id, step) ? "done - redone" : "not done";
                choices.Add(new ResumeChoice(step, $"{label} ({state})"));
            }
        }

        var box = new ComboBox
        {
            ItemsSource = choices,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Resume processing",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"{id}: at which step should the run start? The outputs of that "
                            + "step and of every later one are moved to the Recycle Bin first; the "
                            + "audio stays.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    box,
                },
            },
            PrimaryButtonText = "Resume",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return false;
        }

        if (box.SelectedItem is not ResumeChoice { Step: { } from })
        {
            return true; // where it stopped
        }

        var result = await new RecordingResetter(NativeTrash.MoveToTrashAsync)
            .ResetAsync(dir, id, from, _workbenchContext.BaseDir);
        if (result.Error is null)
        {
            return true;
        }

        // the reset stopped halfway: the files moved so far are gone already;
        // the run can still start (its steps produce what is missing) or be
        // retried later
        var failure = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Could not reset the recording",
            Content = new TextBlock
            {
                Text = $"{id}: {result.Error.Message}\n\n{result.MovedFiles.Count} file(s) were moved "
                    + "already. Resume anyway (the missing steps run again) or try again later?",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Resume anyway",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await Dialogs.ShowAsync(failure) == ContentDialogResult.Primary;
    }

    /// <summary>
    /// Whether a run with <paramref name="resolved"/> executes the step: the
    /// transcription and the summary always run; the optional steps only
    /// when the recording's settings (its profile, else the run-wide values)
    /// enable them.
    /// </summary>
    private static bool IsStepEnabled(ProcessingStep step, ResolvedProfile resolved) => step switch
    {
        ProcessingStep.Enhance => resolved.AudioEnhance,
        ProcessingStep.Attribute => resolved.AttributeSpeakers,
        ProcessingStep.Correct => resolved.SpellingCorrection,
        _ => true,
    };

    // -- navigation bar -----------------------------------------------------------

    private void OnBack(object sender, RoutedEventArgs e) => GoBack();

    /// <summary>
    /// Back, for the nav bar's Back button and the mouse Back button alike:
    /// the settings page returns to the page it came from (discarding any
    /// unsaved changes made on the profiles section); the wizard goes to its
    /// previous page; the file list and a recording's details return to the
    /// recordings library. The library and the processing page have no page
    /// to go back to (a run on the processing page is not interrupted).
    /// </summary>
    private void GoBack()
    {
        if (_settingsOpen)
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

            return;
        }

        if (_workbenchIndex == FileListIndex || _workbenchIndex == DetailIndex)
        {
            _ = EnterWorkbench(WorkbenchBackTarget());
        }
    }

    private async void OnNext(object sender, RoutedEventArgs e)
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
            case LibraryIndex:
                _ = EnterWorkbench(FileListIndex);
                break;
            case FileListIndex:
                // the file list's "Transcribe" starts the run with the marked files
                _workbenchCurrent?.CommitSelection(_workbenchContext);
                _ = EnterWorkbench(ProcessingIndex);
                break;
        }
    }

    // -- recordings library ---------------------------------------------------------

    /// <summary>
    /// Shows the recordings library from any page (the title bar's microphone
    /// button). On the processing page a running run is cancelled first and
    /// awaited (see <see cref="ProcessingPage.ShowRecordingsAsync"/>); the
    /// settings page, if open, is dropped.
    /// </summary>
    private async void OnOpenRecordings(object sender, RoutedEventArgs e)
    {
        // the settings page is an overlay: the library is shown without it
        if (_settingsOpen)
        {
            _settingsReturn = null;
            _settingsOpen = false;
            SettingsHost.Content = null;
            SettingsCard.Visibility = Visibility.Collapsed;
            PageCard.Visibility = Visibility.Visible;
        }

        if (_workbenchCurrent is ProcessingPage processing)
        {
            await processing.ShowRecordingsAsync();
            return;
        }

        _ = EnterWorkbench(LibraryIndex);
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
            ?? AppState.Load(_service.BaseDir)?.RecordingsDir
            ?? AppPaths.DefaultRecordingsDir;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    // -- settings page -------------------------------------------------------------

    private async void OnOpenSettings(object sender, RoutedEventArgs e) => await OpenSettingsAsync();

    /// <summary>
    /// Shows the settings page over the current page. The current page is not
    /// left (no LoadAsync re-run, no state loss); "Back" in the nav bar returns
    /// to it.
    /// </summary>
    private async Task OpenSettingsAsync()
    {
        _settingsReturn ??= _mode == Mode.Wizard
            ? (Mode.Wizard, _wizardIndex)
            : (Mode.Workbench, _workbenchIndex);
        _settingsOpen = true;
        SettingsHost.Content = _settingsPage;
        SettingsCard.Visibility = Visibility.Visible;
        // the page below stays alive (its run keeps reporting into it) but
        // is not shown while the settings page is up
        PageCard.Visibility = Visibility.Collapsed;
        NavBar.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Visible;
        StepText.Text = SettingsPage.Title;
        BackButton.IsEnabled = true;
        NextButton.Visibility = Visibility.Collapsed;

        await _settingsPage.LoadAsync(_workbenchContext);
    }

    private Task CloseSettingsAsync()
    {
        var target = _settingsReturn;
        _settingsReturn = null;
        _settingsOpen = false;
        SettingsHost.Content = null;
        SettingsCard.Visibility = Visibility.Collapsed;
        PageCard.Visibility = Visibility.Visible;
        return target is { } t
            ? t.Mode == Mode.Wizard ? ShowWizardPage(t.Index) : EnterWorkbench(t.Index)
            : Task.CompletedTask;
    }

    private async void OnNewProfileRequested(object? sender, EventArgs e)
    {
        _settingsPage.ShowProfiles();
        await OpenSettingsAsync();
    }

    private void OnProfilesSaved(object? sender, ProfilesSection.SavedProfiles e)
    {
        // the settings stay open; the page below kept its rows (the settings
        // page is an overlay): update their profile boxes to the saved list
        // (and a rename's new name)
        _workbenchContext.Profiles = e.Profiles;
        _workbenchCurrent?.RefreshProfiles(e.Profiles, e.RenamedFrom, e.RenamedTo);
    }

    private void OnDirectoriesChanged(object? sender, EventArgs e)
    {
        // the run works with the service's folders: they follow the context
        _recordings.RecordingsDir = _workbenchContext.RecordingsDir;
        _recordings.ModelsDir = _workbenchContext.ModelsDir;
    }

    private async void OnSettingsWizardRequested(object? sender, EventArgs e)
    {
        // into the wizard: the settings page (and its return target) is
        // dropped, wizard Back goes to the wizard's previous page
        _settingsReturn = null;
        _settingsOpen = false;
        SettingsHost.Content = null;
        SettingsCard.Visibility = Visibility.Collapsed;
        PageCard.Visibility = Visibility.Visible;
        await ShowWizardPage(0);
    }

    // -- window procedure hook: minimum size and the mouse Back button -------------

    // The window has no XAML MinWidth/MinHeight (a WinUI 3 gap), and below a
    // certain size the layout falls apart: the pages span the window's full
    // width, but the widest rows (the profile editor's settings and the
    // five VAD number boxes, the file lists' rows) need a minimum width, and
    // header + content + nav bar need a minimum height. The minimum is
    // therefore enforced on the native window procedure: every
    // WM_GETMINMAXINFO is answered with it, which covers manual resizing, the
    // maximize toggle and the DWM. The values are device-independent;
    // WM_GETMINMAXINFO expects physical pixels, so they are converted with the
    // window's DPI when the hook is installed.
    private const int MinWidthDiu = 834;   // the widest page rows + margins
    private const int MinHeightDiu = 540;  // header + a full page + the nav bar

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
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const int XBUTTON1 = 1; // the mouse Back button (XBUTTON2 is Forward)

    // both rooted so the GC never collects the hook while it is installed
    private static WndProc? _minSizeHook;
    private static WndProc? _previousWndProc;
    private static int _minTrackWidth;
    private static int _minTrackHeight;

    /// <summary>
    /// What the mouse Back button does (the window's Back action); WinUI 3
    /// has no event for the extra mouse buttons, so the window procedure
    /// hook below reports the press.
    /// </summary>
    private static Action? _mouseBack;

    // the subclass of the content's input site child window (rooted like the size hook)
    private static WndProc? _mouseBackHook;
    private static WndProc? _previousMouseBackWndProc;

    /// <summary>
    /// The window starts maximized: the pages are built to span the window's
    /// full width, and the maximized state is where they get that space.
    /// Restoring to a floating window stays possible.
    /// </summary>
    private void StartMaximized()
    {
        // Windows App SDK 2.x: the window's presenter is the
        // Microsoft.UI.Windowing.OverlappedPresenter (the old
        // DesktopWindowPresenter was renamed), maximized through Maximize()
        ((OverlappedPresenter)AppWindow.Presenter).Maximize();
    }

    /// <summary>
    /// Installs the window procedure hook once the window is fully up (the
    /// minimum size and the mouse Back button, see
    /// <see cref="MinSizeWndProc"/>): WinUI replaces the window procedure
    /// during activation, so the previous proc must be captured only after
    /// the first frame (installing during the constructor would forward
    /// messages to a transient bootstrap proc).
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
                _previousWndProc = Marshal.GetDelegateForFunctionPointer<WndProc>(
                    GetWindowLongPtr(hwnd, GWLP_WNDPROC));
                // the mouse Back button goes back on the UI thread (a window
                // procedure runs on it, but outside XAML's own input handling)
                // the mouse Back button arrives at the window under the pointer: the
                // input site child window of the content, not the top-level window
                // (a window procedure runs on the UI thread, but outside XAML's own
                // input handling, so the Back action is queued onto it)
                _mouseBack = () => DispatcherQueue.TryEnqueue(GoBack);
                EnumChildWindows(hwnd, (child, _) =>
                {
                    if (ClassName(child) != "InputSiteWindowClass")
                    {
                        return true;
                    }

                    _previousMouseBackWndProc = Marshal.GetDelegateForFunctionPointer<WndProc>(
                        GetWindowLongPtr(child, GWLP_WNDPROC));
                    _mouseBackHook = MouseBackWndProc;
                    SetWindowLongPtr(child, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_mouseBackHook));
                    return false;
                }, IntPtr.Zero);
                _minSizeHook = MinSizeWndProc;
                SetWindowLongPtr(hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_minSizeHook));
            });

            await Task.Delay(200).ConfigureAwait(true);
        }
    }

    private static IntPtr MouseBackWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // the mouse Back button: the high word of wParam names the button
        if (msg == WM_XBUTTONDOWN && (int)(((long)wParam >> 16) & 0xFFFF) == XBUTTON1)
        {
            _mouseBack?.Invoke();
            return IntPtr.Zero;
        }

        return _previousMouseBackWndProc is null
            ? DefWindowProcPtr(hWnd, msg, wParam, lParam)
            : _previousMouseBackWndProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>The window's registered class name (the content's input site child window is told apart by it).</summary>
    private static string ClassName(IntPtr hwnd)
    {
        var name = new char[256];
        // the return value is the length of the copied name (0 without one)
        var length = GetClassName(hwnd, name, name.Length);
        return length > 0 ? new string(name, 0, length) : string.Empty;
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

    private delegate bool EnumChildProc(IntPtr child, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc proc, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] name, int max);

}
