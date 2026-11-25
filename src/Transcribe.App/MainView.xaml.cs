using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Wizard;
using Transcribe.Core;

namespace Transcribe.App;

/// <summary>
/// The recordings workbench shown after setup: list the Plaud Note's recordings
/// (BLE or USB), download them into the recordings directory (one subdirectory
/// each), and transcribe/summarize them locally - everything logged in the pane
/// at the bottom.
/// </summary>
public sealed partial class MainView : UserControl
{
    private sealed record ComboItem(string Name, string Value)
    {
        public override string ToString() => Name;
    }

    private sealed record DeviceItem(string Id, string Label, string Detail);

    private sealed record LocalItem(string Id, string Label, string Status);

    private readonly SetupService _service;
    private readonly SetupContext _context;
    private readonly Action _rerun;

    private RecordingService? _recordings;
    private string _recordingsDir = AppPaths.DefaultRecordingsDir;
    private bool _loaded;
    private bool _busy;

    public MainView(SetupService service, SetupContext context, Action rerun)
    {
        InitializeComponent();
        _service = service;
        _context = context;
        _rerun = rerun;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var system = await Task.Run(() => _service.DetectSystem());
        var statuses = await Task.Run(() => new Provisioner(_context.BaseDir).CheckAll(Tools.All));
        var recommendation = Models.Recommend(system, Backends.Pick(system));
        var settings = PlaudState.Load(_context.BaseDir);
        _recordingsDir = settings?.RecordingsDir ?? AppPaths.DefaultRecordingsDir;
        _recordings = new RecordingService(
            _context.BaseDir,
            _recordingsDir,
            milestone: line => DispatcherQueue.TryEnqueue(() => Log(line)));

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
        MountBox.Text = settings?.Mount ?? "";
        _loaded = true;
        MountBox.IsEnabled = Backend() == "usb";

        var plaude = PlaudToolchain.FindInstalled(_context.BaseDir) ?? Plaud.FindPlaud();
        PlaudeText.Text = plaude is null
            ? "Not set up yet - open the setup wizard (Recordings step) and provision it there, "
              + $"or install it from {Plaud.Repo}."
            : $"Available: {plaude}";

        var missing = statuses.Where(s => !s.Ok).Select(s => s.Spec.Name).ToList();
        StatusText.Text = $"{system.Describe()}  |  tools: {string.Join(", ", statuses.Select(s => s.Spec.Name + (s.Ok ? " ok" : " MISSING")))}"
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

    private void OnSettingsChanged(object sender, SelectionChangedEventArgs e) => SaveSettings();

    private void SaveSettings()
    {
        if (!_loaded)
        {
            return;
        }

        var settings = PlaudState.Load(_context.BaseDir) ?? new PlaudSettings(
            _recordingsDir, "ble", null, null, null);
        PlaudState.Save(settings with
        {
            Backend = Backend(),
            Mount = string.IsNullOrEmpty(Mount()) ? null : Mount(),
            WhisperModel = (WhisperBox.SelectedItem as ComboItem)?.Value,
            LlamaModel = (LlamaBox.SelectedItem as ComboItem)?.Value,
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
            await _recordings!.TranscribeAsync(item.Id, WhisperModel());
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
                Backend(), Mount(), WhisperModel(), LlamaModel());
            RefreshLocal();
            Log(done == 0 ? "nothing to do" : $"{done} recording(s) processed");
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
        ListButton.IsEnabled = !_busy;
        ProcessAllButton.IsEnabled = !_busy;
        DownloadButton.IsEnabled = !_busy && DeviceList.SelectedItem is not null;
        TranscribeButton.IsEnabled = !_busy && LocalList.SelectedItem is not null;
        SummarizeButton.IsEnabled = !_busy && LocalList.SelectedItem is not null;
    }

    private void OnDeviceSelection(object sender, SelectionChangedEventArgs e) => SetBusy();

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

    private void OnRerun(object sender, RoutedEventArgs e) => _rerun();
}
