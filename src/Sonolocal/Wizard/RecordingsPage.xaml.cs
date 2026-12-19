using Microsoft.UI.Xaml;
using Sonolocal.Core;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Sonolocal.App.Wizard;

/// <summary>Chooses the directory for locally imported audio and its processing outputs.</summary>
public sealed partial class RecordingsPage : WizardPage
{
    private readonly Window _window;
    private SetupContext? _context;

    public RecordingsPage(Window window)
    {
        InitializeComponent();
        _window = window;
    }

    public override string Title => "Recordings";

    public override Task LoadAsync(SetupContext context)
    {
        _context = context;
        var saved = AppState.Load(context.BaseDir);
        if (saved is not null)
        {
            context.RecordingsDir = saved.RecordingsDir;
        }

        DirBox.Text = context.RecordingsDir;
        return Task.CompletedTask;
    }

    public override bool CanGoForward(SetupContext context) => !string.IsNullOrWhiteSpace(context.RecordingsDir);

    private void OnDirChanged(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
    {
        if (_context is not null)
        {
            _context.RecordingsDir = DirBox.Text.Trim();
        }

        RaiseStateChanged();
    }

    /// <summary>Picks the directory with the folder dialog; the text box applies the choice.</summary>
    private async void OnChooseDir(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Desktop };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            DirBox.Text = folder.Path;
        }
    }
}
