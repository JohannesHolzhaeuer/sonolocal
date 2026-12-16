using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Transcribe.App.Settings;

/// <summary>
/// The directories section: where the processed recordings and the
/// downloaded models are kept. Both are saved in <c>transcribe.json</c>;
/// without a saved recordings directory the wizard picks one on first start.
/// </summary>
public sealed partial class DirectoriesSection : SettingsSection
{
    private readonly SettingsPage _hub;
    private readonly Window _window;
    private WorkbenchContext? _context;

    public DirectoriesSection(SettingsPage hub, Window window)
    {
        InitializeComponent();
        _hub = hub;
        _window = window;
    }

    public override string Title => "Directories";

    public override string Glyph => "\uE8B7";

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        if (_hub.State is not { } state)
        {
            return Task.CompletedTask;
        }

        var settings = state.Settings;
        RecordingsBox.Text = settings?.RecordingsDir ?? context.RecordingsDir;
        ModelsBox.Text = settings?.ModelsDir ?? ModelStore.ModelsRoot(context.BaseDir);
        return Task.CompletedTask;
    }

    private async void OnBrowseRecordings(object sender, RoutedEventArgs e) => await BrowseAsync(RecordingsBox);
    private async void OnBrowseModels(object sender, RoutedEventArgs e) => await BrowseAsync(ModelsBox);

    private async Task BrowseAsync(TextBox box)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Desktop };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            box.Text = folder.Path;
        }
    }

    private void OnSaveRecordings(object sender, RoutedEventArgs e)
    {
        var dir = RecordingsBox.Text.Trim();
        if (dir.Length == 0)
        {
            ShowMessage(InfoBarSeverity.Error, "The recordings directory must not be empty.");
            return;
        }

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception exc)
        {
            ShowMessage(InfoBarSeverity.Error, $"The recordings directory is not usable: {exc.Message}");
            return;
        }

        AppState.SaveRecordingsDir(dir, _context?.BaseDir);
        if (_context is not null)
        {
            _context.RecordingsDir = dir; // the pages below work with the new folder
        }

        ShowMessage(InfoBarSeverity.Success, $"Recordings directory set to {dir}.");
        _hub.OnDirectoriesChanged();
        _ = _hub.RefreshAsync();
    }

    private void OnSaveModels(object sender, RoutedEventArgs e)
    {
        var dir = ModelsBox.Text.Trim();
        if (dir.Length == 0)
        {
            ShowMessage(InfoBarSeverity.Error, "The models directory must not be empty.");
            return;
        }

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception exc)
        {
            ShowMessage(InfoBarSeverity.Error, $"The models directory is not usable: {exc.Message}");
            return;
        }

        var settings = _hub.State?.Settings
            ?? new AppSettings(_context?.RecordingsDir ?? AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        AppState.Save(settings with { ModelsDir = dir }, _context?.BaseDir);
        if (_context is not null)
        {
            _context.ModelsDir = dir; // the run downloads into the new folder
        }

        ShowMessage(InfoBarSeverity.Success, $"Models directory set to {dir}.");
        _hub.OnDirectoriesChanged();
        _ = _hub.RefreshAsync();
    }

    private void ShowMessage(InfoBarSeverity severity, string message)
    {
        DirMessage.Severity = severity;
        DirMessage.Message = message;
        DirMessage.IsOpen = true;
    }
}
