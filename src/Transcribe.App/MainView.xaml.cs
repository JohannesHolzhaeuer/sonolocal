using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Wizard;
using Transcribe.Core;
using WinRT.Interop;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Transcribe.App;

/// <summary>
/// The recordings workbench shown after setup. Recordings arrive from three
/// sources: the Plaud Note device (BLE or USB), audio files from the machine
/// (imported, converted to FLAC with ffmpeg), and the Plaud cloud (the
/// official plaud CLI). Everything lands in the recordings directory (one
/// subdirectory per recording) and is transcribed/summarized locally -
/// everything logged in the pane at the bottom.
/// </summary>
public sealed partial class MainView : UserControl
{
    private sealed record ComboItem(string Name, string Value)
    {
        public override string ToString() => Name;
    }

    private sealed record DeviceItem(string Id, string Label, string Detail);

    private sealed record CloudItem(string Id, string Name, string Detail);

    private sealed record LocalItem(string Id, string Label, string Status);

    private readonly SetupService _service;
    private readonly SetupContext _context;
    private readonly Window _window;
    private readonly Action _rerun;

    private RecordingService? _recordings;
    private string _recordingsDir = AppPaths.DefaultRecordingsDir;
    private bool _loaded;
    private bool _busy;
    private bool _cloudInstalled;

    public MainView(SetupService service, SetupContext context, Window window, Action rerun)
    {
        InitializeComponent();
        _service = service;
        _context = context;
        _window = window;
        _rerun = rerun;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var system = await Task.Run(() => _service.DetectSystem());
        var envState = EnvironmentState.Load(_context.BaseDir);
        var backend = envState?.TryGetValue("backend", out var recordedBackend) == true
            ? recordedBackend as string
            : Backends.Pick(system);
        var statuses = await Task.Run(() => new Provisioner(_context.BaseDir).CheckAll(Tools.All, backend));
        var recommendation = Models.Recommend(system, Backends.Pick(system));
        var settings = PlaudState.Load(_context.BaseDir);
        _recordingsDir = settings?.RecordingsDir ?? AppPaths.DefaultRecordingsDir;
        _recordings = new RecordingService(
            _context.BaseDir,
            _recordingsDir,
            milestone: line => DispatcherQueue.TryEnqueue(() => Log(line)),
            progress: percent => DispatcherQueue.TryEnqueue(() => OnProgress(percent)));

        BackendBox.ItemsSource = new[]
        {
            new ComboItem("BLE (wireless)", "ble"),
            new ComboItem("USB (wired)", "usb"),
        };
        WhisperBox.ItemsSource = Models.WhisperModels
            .Select(m => new ComboItem(m.Name, m.File)).ToList();
        LlamaBox.ItemsSource = Models.LlamaModels
            .Select(m => new ComboItem(m.Name, m.File)).ToList();

        Select(BackendBox, settings?.Backend ?? "ble");
        Select(WhisperBox, settings?.WhisperModel ?? recommendation.Whisper.File);
        Select(LlamaBox, settings?.LlamaModel ?? recommendation.Llama.File);
        RecordingTypeBox.ItemsSource = WhisperPrompt.Types;
        var savedType = settings?.WhisperRecordingType ?? "general";
        RecordingTypeBox.SelectedItem = WhisperPrompt.Types.FirstOrDefault(t => t.Value == savedType)
            ?? WhisperPrompt.Types[0];
        DictionaryBox.Text = settings?.WhisperDictionary ?? "";
        MountBox.Text = settings?.Mount ?? "";
        _loaded = true;
        MountBox.IsEnabled = Backend() == "usb";
        UpdateCloudStatus();

        var plaude = PlaudToolchain.FindInstalled(_context.BaseDir) ?? Plaud.FindPlaud();
        PlaudeText.Text = plaude is null
            ? "Not set up yet - open the setup wizard (Recordings step) and provision it there, "
              + $"or install it from {Plaud.Repo}."
            : $"Available: {plaude}";

        var missing = statuses.Where(s => !s.Ok).Select(s => s.Spec.Name).ToList();
        StatusText.Text = $"{system.Describe()}  |  tools: {string.Join(", ", statuses.Select(s => s.Spec.Name + (s.Ok ? " ok" : $" MISSING ({s.Detail})")))}"
            + (missing.Count > 0 ? $"  |  attention: {string.Join(", ", missing)} - re-run the setup wizard" : "")
            + $"  |  recordings: {_recordingsDir}";

        RefreshLocal();
    }

    private static void Select(ComboBox box, string value)
    {
        var item = box.Items.OfType<ComboItem>().FirstOrDefault(i => i.Value == value);
        if (item is not null)
        {
            box.SelectedItem = item;
        }
    }

    // -- settings -------------------------------------------------------------

    private void OnMountChanged(object sender, TextChangedEventArgs e) => SaveSettings();

    private void OnSettingsTextChanged(object sender, TextChangedEventArgs e) => SaveSettings();

    private void OnSettingsChanged(object sender, SelectionChangedEventArgs e) => SaveSettings();

    private void SaveSettings()
    {
        if (!_loaded)
        {
            return;
        }

        var dictionary = DictionaryBox.Text.Trim();
        var settings = PlaudState.Load(_context.BaseDir) ?? new PlaudSettings(
            _recordingsDir, "ble", null, null, null);
        PlaudState.Save(settings with
        {
            Backend = Backend(),
            Mount = string.IsNullOrEmpty(Mount()) ? null : Mount(),
            WhisperModel = (WhisperBox.SelectedItem as ComboItem)?.Value,
            LlamaModel = (LlamaBox.SelectedItem as ComboItem)?.Value,
            WhisperRecordingType = (RecordingTypeBox.SelectedItem as WhisperPrompt.RecordingType)?.Value ?? "general",
            WhisperDictionary = dictionary.Length == 0 ? null : dictionary,
        }, _context.BaseDir);
        MountBox.IsEnabled = Backend() == "usb";
    }

    private string Backend() => (BackendBox.SelectedItem as ComboItem)?.Value ?? "ble";

    private string? Mount()
    {
        var text = MountBox.Text.Trim();
        return text.Length == 0 ? null : text;
    }

    private ModelInfo WhisperModel() =>
        Models.Resolve("whisper", (WhisperBox.SelectedItem as ComboItem)?.Value ?? "ggml-base.bin");

    private ModelInfo LlamaModel() =>
        Models.Resolve("llama", (LlamaBox.SelectedItem as ComboItem)?.Value ?? "Llama-3.2-1B-Instruct-Q4_K_M.gguf");

    private string? WhisperInitialPrompt() =>
        WhisperPrompt.Build((RecordingTypeBox.SelectedItem as WhisperPrompt.RecordingType)?.Value, DictionaryBox.Text);

    // -- actions ----------------------------------------------------------------

    private async void OnListDevice(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            var recordings = await Task.Run(
                () => _recordings!.ListDevice(Backend(), Mount()));
            DeviceList.ItemsSource = recordings
                .Select(r => new DeviceItem(
                    r.Id,
                    $"{r.Id}  {r.Kind}  {r.StartedAt:yyyy-MM-dd HH:mm}",
                    $"{RecordingService.DescribeDuration(r.DurationSeconds)}"
                        + (Plaud.IsDownloaded(_recordingsDir, r.Id) ? "  (already downloaded)" : "")))
                .ToList();
            Log($"{recordings.Count} recording(s) on the device");
        });
    }

    private async void OnDownloadSelected(object sender, RoutedEventArgs e)
    {
        var item = DeviceList.SelectedItem as DeviceItem;
        if (item is null)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _recordings!.DownloadAsync(item.Id, Backend(), Mount());
            RefreshLocal();
        });
    }

    private async void OnTranscribeSelected(object sender, RoutedEventArgs e)
    {
        var item = LocalList.SelectedItem as LocalItem;
        if (item is null)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _recordings!.TranscribeAsync(item.Id, WhisperModel(), WhisperInitialPrompt());
            RefreshLocal();
        });
    }

    private async void OnSummarizeSelected(object sender, RoutedEventArgs e)
    {
        var item = LocalList.SelectedItem as LocalItem;
        if (item is null)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _recordings!.SummarizeAsync(item.Id, LlamaModel());
            RefreshLocal();
        });
    }

    private async void OnProcessAll(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            var done = await _recordings!.ProcessAllNewAsync(
                Backend(), Mount(), WhisperModel(), LlamaModel(), WhisperInitialPrompt());
            RefreshLocal();
            Log(done == 0 ? "nothing to do" : $"{done} recording(s) processed");
        });
    }

    // -- local file import --------------------------------------------------------

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<StorageFile> files;
        try
        {
            files = await PickAudioFilesAsync();
        }
        catch (Exception exc)
        {
            Log($"error: could not open the file picker: {exc.Message}");
            return;
        }

        if (files.Count == 0)
        {
            return;
        }

        Log($"importing {files.Count} audio file(s) ... each is converted, then transcribed and summarized");
        await RunAsync(async () =>
        {
            foreach (var file in files)
            {
                await _recordings!.ImportAndProcessAsync(
                    file.Path, WhisperModel(), LlamaModel(), WhisperInitialPrompt());
            }

            RefreshLocal();
        });
    }

    private Task<IReadOnlyList<StorageFile>> PickAudioFilesAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.Desktop,
        };
        foreach (var extension in Plaud.AudioExtensions)
        {
            picker.FileTypeFilter.Add(extension);
        }

        // The WinRT picker must be tied to the window it opens in.
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
        return picker.PickMultipleFilesAsync().AsTask();
    }

    // -- Plaud cloud ------------------------------------------------------------------

    private void UpdateCloudStatus()
    {
        _cloudInstalled = PlaudCloudToolchain.FindInstalled(_context.BaseDir) is not null;
        var loggedIn = _cloudInstalled && File.Exists(PlaudCloudToolchain.TokenFile(_context.BaseDir));
        CloudText.Text = _cloudInstalled
            ? $"Installed (@plaud-ai/cli {PlaudCloudToolchain.CliVersion}, Node.js {PlaudCloudToolchain.NodeVersion})."
              + (loggedIn
                  ? " Logged in."
                  : " Not logged in yet - \"Log in\" opens the browser once (the token is stored with the app).")
            : "Not set up yet. \"Set up\" downloads a pinned Node.js distribution and the official Plaud cloud "
              + "CLI into the tools folder (about 90 MB, once). Only needed for the cloud recordings source.";
        CloudSetupButton.Visibility = _cloudInstalled ? Visibility.Collapsed : Visibility.Visible;
        SetBusy();
    }

    private async void OnCloudSetup(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            var toolchain = new PlaudCloudToolchain(
                _context.BaseDir,
                milestone: line => DispatcherQueue.TryEnqueue(() => Log(line)));
            var status = await toolchain.EnsureAsync();
            UpdateCloudStatus();
            Log(status.Ok
                ? "plaud cloud CLI ready"
                : $"plaud cloud CLI setup failed: {status.Detail}");
        });
    }

    private async void OnCloudLogin(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            var installed = PlaudCloudToolchain.FindInstalled(_context.BaseDir);
            if (installed is null)
            {
                return;
            }

            Log("opening the browser for the Plaud login ... it waits up to 2 minutes for the browser");
            var (rc, stdout, stderr) = await _recordings!.RunCloudAsync(
                PlaudCloud.LoginCommand(installed.Value.Node, installed.Value.Cli), PlaudCloud.LoginTimeoutMs);
            if (rc == PlaudCloud.ExitOk)
            {
                Log($"login: {stdout.Trim().Replace('\n', ' ')}");
                UpdateCloudStatus();
            }
            else
            {
                throw PlaudCloud.DescribeFailure(rc, stdout, stderr);
            }
        });
    }

    private async void OnCloudList(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            var files = await _recordings!.ListCloud();
            CloudList.ItemsSource = files
                .Select(f => new CloudItem(
                    f.Id,
                    f.Name,
                    $"{f.Id}  {(f.Date is { } date ? date.ToString("yyyy-MM-dd") : "date unknown")}"
                        + $"  {RecordingService.DescribeDuration(f.DurationMs is null ? 0 : f.DurationMs.Value / 1000.0)}"
                        + (Plaud.IsDownloaded(_recordingsDir, f.Id) ? "  (already downloaded)" : "")))
                .ToList();
            Log($"{files.Count} file(s) in the Plaud cloud (most recent first)");
        });
    }

    private async void OnCloudProcess(object sender, RoutedEventArgs e)
    {
        var item = CloudList.SelectedItem as CloudItem;
        if (item is null)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _recordings!.ProcessCloudAsync(item.Id, WhisperModel(), LlamaModel(), WhisperInitialPrompt());
            RefreshLocal();
        });
    }

    // -- plumbing -----------------------------------------------------------------

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        SetBusy();
        try
        {
            await action();
        }
        catch (Exception exc)
        {
            Log($"error: {exc.Message}");
            var hint = exc switch
            {
                PlaudException p => p.Hint,
                ProcessingException p => p.Hint,
                _ => "",
            };
            if (hint.Length > 0)
            {
                Log($"hint: {hint}");
            }
        }
        finally
        {
            _busy = false;
            SetBusy();
        }
    }

    private void SetBusy()
    {
        if (_busy)
        {
            ProgressPanel.Visibility = Visibility.Visible;
            OnProgress(null); // indeterminate until a step reports a percentage
        }
        else
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
        }

        ListButton.IsEnabled = !_busy;
        ProcessAllButton.IsEnabled = !_busy;
        ImportButton.IsEnabled = !_busy;
        CloudSetupButton.IsEnabled = !_busy;
        CloudLoginButton.IsEnabled = !_busy && _cloudInstalled;
        CloudListButton.IsEnabled = !_busy && _cloudInstalled;
        CloudProcessButton.IsEnabled = !_busy && CloudList.SelectedItem is not null;
        DownloadButton.IsEnabled = !_busy && DeviceList.SelectedItem is not null;
        TranscribeButton.IsEnabled = !_busy && LocalList.SelectedItem is not null;
        SummarizeButton.IsEnabled = !_busy && LocalList.SelectedItem is not null;
    }

    private void OnDeviceSelection(object sender, SelectionChangedEventArgs e) => SetBusy();

    private void OnCloudSelection(object sender, SelectionChangedEventArgs e) => SetBusy();

    private void OnLocalSelection(object sender, SelectionChangedEventArgs e) => SetBusy();

    private void RefreshLocal()
    {
        LocalList.ItemsSource = Plaud.ListLocal(_recordingsDir)
            .Select(l => new LocalItem(
                l.Id,
                $"{l.Id}  {l.StartedAt:yyyy-MM-dd HH:mm}",
                $"audio {Mark(l.HasAudio)}   transcript {Mark(l.HasTranscript)}   summary {Mark(l.HasSummary)}"))
            .ToList();
    }

    private static string Mark(bool present) => present ? "✓" : "–";

    private void Log(string line)
    {
        LogText.Text += $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}";
        LogScroll.ScrollToVerticalOffset(double.PositiveInfinity);
    }

    /// <summary>The progress of the current step: a percentage when known (whisper), else indeterminate.</summary>
    private void OnProgress(double? percent)
    {
        if (percent is null)
        {
            ProgressBar.IsIndeterminate = true;
            ProgressBar.Value = 0;
            ProgressText.Text = "";
        }
        else
        {
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = Math.Clamp(percent.Value, 0.0, 100.0);
            ProgressText.Text = $"{(int)percent:0}%";
        }
    }

    private void OnRerun(object sender, RoutedEventArgs e) => _rerun();
}
