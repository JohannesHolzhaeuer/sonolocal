using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Transcribe.App.Workbench;

/// <summary>
/// Step 2 (local source): the audio files on this machine, ticked for
/// processing, each with its profile (unprocessed files are ticked by
/// default).
/// </summary>
public sealed partial class LocalPage : WorkbenchPage
{
    private sealed record Row(string Path, string Label, string Detail, bool Imported) : INotifyPropertyChanged
    {
        private IReadOnlyList<WorkbenchItem.ProfileChoice> _profileChoices = [];
        private WorkbenchItem.ProfileChoice? _choice;

        public bool IsChecked { get; set; }

        /// <summary>
        /// The row's profile choices; raises a change notification so the row's
        /// ComboBox picks up a re-applied profile list (after the profiles page).
        /// </summary>
        public IReadOnlyList<WorkbenchItem.ProfileChoice> ProfileChoices
        {
            get => _profileChoices;
            set
            {
                _profileChoices = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProfileChoices)));
            }
        }

        /// <summary>The selected profile choice (notified so a rename re-points the selection).</summary>
        public WorkbenchItem.ProfileChoice? Choice
        {
            get => _choice;
            set
            {
                _choice = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Choice)));
            }
        }

        /// <summary>The profile name the row applies; <see langword="null"/> = no profile.</summary>
        public string? Profile => Choice?.Name;

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly Window _window;
    private WorkbenchContext? _context;
    private List<Row> _rows = [];
    private bool _suppressRowEvents;
    private bool _suppressInputEvents;

    public LocalPage(Window window)
    {
        InitializeComponent();
        _window = window;
    }

    public override string Title => "Audio files";

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        // pre-add the files picked in a previous pass (they stay ticked)
        var committed = new HashSet<string>(
            context.Items.Where(i => i.Item.SourceFile is not null).Select(i => i.Item.SourceFile!),
            StringComparer.OrdinalIgnoreCase);
        foreach (var path in committed)
        {
            AddRow(path, committed: true);
        }

        // the saved input directory
        var saved = AppState.Load(context.BaseDir);
        _suppressInputEvents = true;
        InputDirBox.Text = saved?.InputDir ?? "";
        _suppressInputEvents = false;

        // the files in the input directory are always added to the list
        if (saved?.InputDir is { Length: > 0 } inputDir)
        {
            foreach (var path in Recordings.ListAudioFiles(inputDir))
            {
                AddRow(path);
            }
        }

        RefreshList();
        return Task.CompletedTask;
    }

    public override bool CanGoForward(WorkbenchContext context) => _rows.Any(r => r.IsChecked);

    public override void CommitSelection(WorkbenchContext context)
    {
        context.Items = _rows.Where(r => r.IsChecked)
            .Select(r =>
            {
                var id = RecordingService.SanitizeId(Path.GetFileNameWithoutExtension(r.Path));
                return new WorkbenchItem(
                    new RecordingService.WorkItem(id, "local", SourceFile: r.Path),
                    r.Label, r.Detail, r.Imported, null)
                {
                    Settings = FileList.Settings(context, id, r.Profile),
                };
            })
            .ToList();
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<StorageFile> files;
        try
        {
            files = await PickAudioFilesAsync();
        }
        catch (Exception exc)
        {
            SelectionText.Text = $"could not open the file picker: {exc.Message}";
            return;
        }

        var added = 0;
        foreach (var file in files)
        {
            if (AddRow(file.Path))
            {
                added++;
            }
        }

        RefreshList();
        SelectionText.Text = added == 0
            ? "no new files"
            : $"{added} file(s) added - tick the ones to process";
    }

    // -- input directory ------------------------------------------------------------------

    private void OnInputDirChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressInputEvents || _context is not { } context)
        {
            return;
        }

        var dir = InputDirBox.Text.Trim();
        AppState.SaveInputDir(dir.Length == 0 ? null : dir, context.BaseDir);
    }

    private async void OnChooseInputDir(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context)
        {
            return;
        }

        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.Desktop,
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));

        StorageFolder? folder;
        try
        {
            folder = await picker.PickSingleFolderAsync();
        }
        catch (Exception exc)
        {
            SelectionText.Text = $"could not open the folder picker: {exc.Message}";
            return;
        }

        if (folder is null)
        {
            return;
        }

        _suppressInputEvents = true;
        InputDirBox.Text = folder.Path;
        _suppressInputEvents = false;
        AppState.SaveInputDir(folder.Path, context.BaseDir);

        // the files in the chosen directory are always added to the list
        var added = 0;
        foreach (var path in Recordings.ListAudioFiles(folder.Path))
        {
            if (AddRow(path))
            {
                added++;
            }
        }

        RefreshList();
        SelectionText.Text = added == 0
            ? "no audio files in the chosen directory"
            : $"{added} file(s) from the input directory added";
    }

    private void OnClearInputDir(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context)
        {
            return;
        }

        _suppressInputEvents = true;
        InputDirBox.Text = "";
        _suppressInputEvents = false;
        AppState.SaveInputDir(null, context.BaseDir);
    }

    // -- drag and drop ------------------------------------------------------------------

    // The format id of the files in a drag payload (the value of the
    // StandardDataFormats.StorageItems constant, which the Windows App SDK
    // projection does not include).
    private const string StorageItemsFormat = "StorageItems";

    /// <summary>
    /// While a drag hovers over the page, offer a copy drop for file payloads.
    /// The individual files cannot be read synchronously during the drag
    /// (only on the drop), so the audio filter runs in <see cref="OnDrop"/>.
    /// </summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = e.DataView.Contains(StorageItemsFormat)
            ? DataPackageOperation.Copy
            : DataPackageOperation.None;
        e.Handled = e.AcceptedOperation != DataPackageOperation.None;
    }

    /// <summary>Adds every dropped audio file to the list (folders and other files are skipped).</summary>
    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StorageItemsFormat))
        {
            return;
        }

        IReadOnlyList<IStorageItem> items;
        try
        {
            items = await e.DataView.GetStorageItemsAsync().AsTask();
        }
        catch (Exception)
        {
            SelectionText.Text = "could not read the dropped files";
            return;
        }

        var added = 0;
        var skipped = 0;
        foreach (var item in items)
        {
            if (item is not StorageFile file || !Recordings.IsAudioFile(file.Path))
            {
                skipped++;
                continue;
            }

            if (AddRow(file.Path))
            {
                added++;
            }
        }

        RefreshList();
        SelectionText.Text = added == 0
            ? skipped == 0
                ? "no files dropped"
                : $"{skipped} item(s) dropped, none is a supported audio file"
            : $"{added} file(s) dropped - tick the ones to process";
    }

    // -- row events -----------------------------------------------------------------------

    private void OnRowToggled(object sender, RoutedEventArgs e)
    {
        UpdateSummary();
        RaiseStateChanged();
    }

    private void OnRowProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRowEvents || _context is not { } context)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: Row row })
        {
            var id = RecordingService.SanitizeId(Path.GetFileNameWithoutExtension(row.Path));
            FileList.SaveProfile(context, id, row.Profile);
        }
    }

    private void OnNewProfile(object sender, RoutedEventArgs e) => RequestNewProfile();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RemoveButton.IsEnabled = ItemList.SelectedItem is not null;
        RaiseStateChanged();
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (ItemList.SelectedItem is not Row row)
        {
            return;
        }

        _rows.Remove(row);
        RefreshList();
    }

    // -- the list -----------------------------------------------------------------------

    /// <summary>Applies the saved profile list to the rows (after the profiles page); a rename re-points their selections.</summary>
    public override void RefreshProfiles(
        IReadOnlyList<Profile> profiles, string? renamedFrom = null, string? renamedTo = null)
    {
        var choices = FileList.Choices(profiles);
        foreach (var row in _rows)
        {
            row.ProfileChoices = choices;
            // the in-memory selection wins over the disk (un-committed picks must
            // survive); a rename maps the old name to the new one
            var name = row.Profile;
            if (renamedFrom is not null && renamedTo is not null && name == renamedFrom)
            {
                name = renamedTo;
            }

            row.Choice = FileList.ChoiceFor(name, choices);
        }

        RefreshList();
    }

    /// <summary>True when the file was not in the list yet.</summary>
    private bool AddRow(string path, bool committed = false)
    {
        if (_rows.Any(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var id = RecordingService.SanitizeId(Path.GetFileNameWithoutExtension(path));
        var imported = _context is not null && Recordings.IsImported(_context.RecordingsDir, id);
        var choices = FileList.Choices(_context?.Profiles ?? []);
        _rows.Add(new Row(
            path,
            Path.GetFileName(path),
            $"{Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}"
                + (imported ? "   (already imported - will be re-processed)" : ""),
            imported)
        {
            IsChecked = committed || !imported,
            ProfileChoices = choices,
            Choice = FileList.ChoiceFor(AppState.LoadFileSettings(id, _context?.BaseDir)?.Profile, choices),
        });
        UpdateSummary();
        return true;
    }

    private void RefreshList()
    {
        _suppressRowEvents = true;
        ItemList.ItemsSource = null;
        ItemList.ItemsSource = _rows;
        _suppressRowEvents = false;
        RemoveButton.IsEnabled = ItemList.SelectedItem is not null;
        UpdateSummary();
        RaiseStateChanged();
    }

    private void UpdateSummary()
    {
        if (_rows.Count == 0)
        {
            SelectionText.Text = "";
            return;
        }

        var ticked = _rows.Count(r => r.IsChecked);
        SelectionText.Text = $"{_rows.Count} file(s) in the list - {ticked} will be processed "
            + "(tick the ones to process)";
    }

    private Task<IReadOnlyList<StorageFile>> PickAudioFilesAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.Desktop,
        };
        foreach (var extension in Recordings.AudioExtensions)
        {
            picker.FileTypeFilter.Add(extension);
        }

        // The WinRT picker must be tied to the window it opens in.
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
        return picker.PickMultipleFilesAsync().AsTask();
    }
}
