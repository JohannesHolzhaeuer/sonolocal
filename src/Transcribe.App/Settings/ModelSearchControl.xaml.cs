using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Transcribe.Core;
using Windows.System;

namespace Transcribe.App.Settings;

/// <summary>
/// Searches the Hugging Face Hub for GGUF LLM models the way Magnitude does
/// (see <see cref="HuggingFaceHub.SearchAsync"/>): a text lists the most
/// downloaded matching repositories (an empty text the trending ones); the
/// selected repository's versions (quantizations) are listed with their size
/// and whether they fit the machine's RAM (<see cref="HuggingFaceHub.Verdict"/>,
/// counted like the catalog's recommendation); "Download" fetches the version's
/// files as the signed-in Hugging Face user, checks them against the Hub's
/// SHA-256 and remembers the model in the saved searched models (<see
/// cref="AppSettings.HubModels"/>). The host is told through <see
/// cref="ModelAdded"/> (to offer and select the model) and <see
/// cref="SettingsChanged"/> (a renewed sign-in token). Used by the wizard's
/// Models step and the settings' llama section.
/// </summary>
public sealed partial class ModelSearchControl : UserControl, IDisposable
{
    /// <summary>One row of the results list.</summary>
    public sealed record Result(HubModel Model)
    {
        public string Title => Model.Repository;

        public string Detail
        {
            get
            {
                var parts = new List<string>();
                if (Model.Downloads is { } downloads)
                {
                    parts.Add($"{downloads.ToString("N0", CultureInfo.CurrentCulture)} downloads");
                }

                if (Model.Likes is { } likes)
                {
                    parts.Add($"{likes.ToString("N0", CultureInfo.CurrentCulture)} likes");
                }

                if (Model.Architecture is { } architecture)
                {
                    parts.Add(architecture);
                }

                if (Model.GgufFiles.Count > 0)
                {
                    parts.Add($"{Model.GgufFiles.Count} GGUF file(s)");
                }

                return parts.Count > 0 ? string.Join(" · ", parts) : "details on Hugging Face";
            }
        }

        public string Badge => Model.Gated ? "gated" : "";
    }

    /// <summary>One entry of the version list: the version and its describing text.</summary>
    public sealed record VersionChoice(HubVersion Version, string Text)
    {
        public override string ToString() => Text;
    }

    private string _baseDir = AppPaths.BaseDir;
    private string _modelsDir = ModelStore.ModelsRoot(AppPaths.BaseDir);
    private double _ramGb;
    private string _llamaBackend = "cpu";
    private readonly HuggingFaceHub _hub = new();
    private readonly DownloadDisplay _downloads;
    private HubModel? _repository;
    private CancellationTokenSource? _cts;
    private bool _busy;

    /// <summary>Raised after a downloaded model was added to the saved searched models.</summary>
    public event EventHandler<ModelInfo>? ModelAdded;

    /// <summary>Raised after the control saved changed settings (a renewed sign-in token, an added model).</summary>
    public event EventHandler<AppSettings>? SettingsChanged;

    public ModelSearchControl()
    {
        InitializeComponent();
        _downloads = new DownloadDisplay(DownloadBar, DownloadText);
        SignIn.SettingsChanged += (_, settings) => SettingsChanged?.Invoke(this, settings);
    }

    /// <summary>
    /// Prepares a search for the given folders and machine: the models go to
    /// <paramref name="modelsDir"/>, the verdicts count <paramref name="ramGb"/>
    /// (0 = unknown) and the speed estimate is for <paramref name="llamaBackend"/>.
    /// </summary>
    public void Load(string baseDir, string modelsDir, double ramGb, string llamaBackend)
    {
        _baseDir = baseDir;
        _modelsDir = modelsDir;
        _ramGb = ramGb;
        _llamaBackend = llamaBackend;
        SignIn.Load(baseDir, AppState.Load(baseDir));
    }

    // the search

    private async void OnSearch(object sender, RoutedEventArgs e) => await SearchAsync();

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = SearchAsync();
        }
    }

    private async Task SearchAsync()
    {
        var query = SearchBox.Text.Trim();
        await RunAsync(async cancellationToken =>
        {
            var settings = await FreshSettingsAsync(cancellationToken);
            var found = await _hub.SearchAsync(query, token: settings.HfToken, cancellationToken: cancellationToken);
            ResultsList.ItemsSource = found.Select(model => new Result(model)).ToList();
            ResultsList.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            VersionPanel.Visibility = Visibility.Collapsed;
            StatusText.Text = found.Count == 0
                ? $"No GGUF model on Hugging Face matches \"{query}\"."
                : $"{found.Count} repositories{(query.Length == 0 ? " trending now" : $" matching \"{query}\"")}, the most downloaded first.";
        });
    }

    private async void OnResultSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (ResultsList.SelectedItem is not Result result)
        {
            VersionPanel.Visibility = Visibility.Collapsed;
            return;
        }

        await RunAsync(async cancellationToken =>
        {
            var settings = await FreshSettingsAsync(cancellationToken);
            _repository = result.Model;
            var files = await _hub.FilesAsync(result.Model.Repository, result.Model.Sha, settings.HfToken, cancellationToken);
            var versions = HuggingFaceHub.Versions(files);
            VersionBox.ItemsSource = versions
                .Select(version => new VersionChoice(version, $"{version.Name}  —  {Provisioner.HumanSize(version.Size)}  —  {HuggingFaceHub.Verdict(version, _ramGb)}"))
                .ToList();
            VersionBox.SelectedIndex = versions.Count > 0 ? 0 : -1;
            VersionPanel.Visibility = versions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (versions.Count == 0)
            {
                StatusText.Text = $"{result.Model.Repository} has no GGUF model file to download (only a projector or metadata).";
            }
        });
    }

    private void OnVersionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_repository is not { } repository || VersionBox.SelectedItem is not VersionChoice choice)
        {
            DownloadButton.IsEnabled = false;
            return;
        }

        var model = HuggingFaceHub.ModelFor(repository, choice.Version);
        var files = string.Join(Environment.NewLine, choice.Version.Files.Select(file =>
            $"{file.Path} ({Provisioner.HumanSize(file.Size)}){(file.Sha256 is null ? "" : " - SHA-256 checked")}{(File.Exists(Path.Combine(_modelsDir, model.Family, file.Path)) ? " - downloaded" : "")}"));
        VersionText.Text = $"{HuggingFaceHub.Verdict(choice.Version, _ramGb)}; ~{model.Estimate(_llamaBackend)} on this machine."
            + Environment.NewLine + files;
        DownloadButton.IsEnabled = !_busy;
    }

    // the download

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (VersionBox.SelectedItem is not VersionChoice choice || _repository is not { } repository)
        {
            return;
        }

        await RunAsync(async cancellationToken =>
        {
            var settings = await FreshSettingsAsync(cancellationToken);
            var model = HuggingFaceHub.ModelFor(repository, choice.Version);
            // the files come from the commit the search listed, as the
            // signed-in user; the store checks each against the Hub's SHA-256
            var authorization = HuggingFaceHub.Authorization(settings.HfToken);
            var store = new ModelStore(
                _baseDir,
                downloadFile: (url, dest, progress, token) => Provisioner.DefaultDownloadFileAuthorized(url, authorization, dest, progress, token),
                milestone: line => DispatcherQueue.TryEnqueue(() => DownloadText.Text = line),
                modelsDir: _modelsDir,
                downloadProgress: progress => DispatcherQueue.TryEnqueue(
                    () => _downloads.Show(progress.Model.Name, progress.BytesDownloaded, progress.TotalBytes)));
            DownloadBar.Visibility = Visibility.Visible;
            StatusText.Text = $"Downloading {model.Name} from {model.Repo} ...";
            var path = await store.EnsureAsync(model, cancellationToken);
            // the same file name replaces its earlier entry
            var models = settings.HubModels.Where(m => m.File != model.File).Append(model).ToList();
            Save(settings with { HubModels = models });
            StatusText.Text = $"{model.Name} is downloaded: {path}";
            ModelAdded?.Invoke(this, model);
        });
    }

    private void OnOpenRepository(object sender, RoutedEventArgs e)
    {
        if (_repository is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo($"{HuggingFaceHub.Endpoint}/{_repository.Repository}") { UseShellExecute = true });
        }
        catch (Exception exc)
        {
            Debug.WriteLine($"could not open the repository page: {exc.Message}");
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => _cts?.Cancel();

    /// <summary>Ends a search or download that still runs.</summary>
    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    // the plumbing

    /// <summary>
    /// The saved settings with a sign-in token that was renewed when it was
    /// about to expire (the renewed settings are saved); a rejected renewal
    /// keeps the saved token and is reported.
    /// </summary>
    private async Task<AppSettings> FreshSettingsAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await SignIn.FreshAsync(cancellationToken);
        }
        catch (HubException exc)
        {
            StatusText.Text = $"The Hugging Face sign-in could not be renewed ({exc.Message}): sign in again under \"Hugging Face account\".";
            return AppState.Load(_baseDir) ?? new AppSettings(AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        }
    }

    private void Save(AppSettings settings)
    {
        AppState.Save(settings, _baseDir);
        SettingsChanged?.Invoke(this, settings);
    }

    /// <summary>Runs a search or a download while the control shows it busy; a failure is reported, never thrown.</summary>
    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _cts = new CancellationTokenSource();
        SearchButton.IsEnabled = false;
        DownloadButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        Message.IsOpen = false;
        StatusText.Text = "";
        try
        {
            await action(_cts.Token);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            StatusText.Text = "cancelled";
        }
        catch (Exception exc)
        {
            StatusText.Text = "failed: " + exc.Message;
        }
        finally
        {
            _cts = null;
            _busy = false;
            SearchButton.IsEnabled = true;
            DownloadButton.IsEnabled = VersionBox.SelectedItem is not null;
            CancelButton.Visibility = Visibility.Collapsed;
            DownloadBar.Visibility = Visibility.Collapsed;
            DownloadText.Text = "";
        }
    }
}
