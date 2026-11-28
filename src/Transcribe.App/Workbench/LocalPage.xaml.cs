using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Transcribe.App.Workbench;

/// <summary>Step 2 (local source): pick the audio files on this machine to process.</summary>
public sealed partial class LocalPage : WorkbenchPage
{
    private sealed record Row(string Path, string Label, string Detail, bool Imported);

    private readonly Window _window;
    private WorkbenchContext? _context;
    private List<Row> _rows = [];

    public LocalPage(Window window)
    {
        InitializeComponent();
        _window = window;
    }

    public override string Title => "Audio files";

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        // pre-add the files picked in a previous pass
        foreach (var item in context.Items.Where(i => i.Item.Source == "local" && i.Item.SourceFile is not null))
        {
            AddRow(item.Item.SourceFile!);
        }

        RefreshList();
        return Task.CompletedTask;
    }

    public override bool CanGoForward(WorkbenchContext context) => ItemList.SelectedItems.Count > 0;

    public override void CommitSelection(WorkbenchContext context)
    {
        context.Items = ItemList.SelectedItems.OfType<Row>()
            .Select(r =>
            {
                var id = RecordingService.SanitizeId(Path.GetFileNameWithoutExtension(r.Path));
                return new WorkbenchItem(
                    new RecordingService.WorkItem(id, "local", SourceFile: r.Path),
                    r.Label, r.Detail, r.Imported, null)
                {
                    Settings = FileSettingsSeed.Seed(context, id),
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
            : $"{added} file(s) added - select the ones to process";
        RaiseStateChanged();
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
            if (item is not StorageFile file || !Plaud.IsAudioFile(file.Path))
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
            : $"{added} file(s) dropped - select the ones to process";
        RaiseStateChanged();
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        var selected = ItemList.SelectedItems.OfType<Row>().ToList();
        _rows.RemoveAll(r => selected.Contains(r));
        RefreshList();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RemoveButton.IsEnabled = ItemList.SelectedItems.Count > 0;
        RaiseStateChanged();
    }

    /// <summary>True when the file was not in the list yet.</summary>
    private bool AddRow(string path)
    {
        if (_rows.Any(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var id = RecordingService.SanitizeId(Path.GetFileNameWithoutExtension(path));
        var imported = _context is not null && Plaud.IsImported(_context.RecordingsDir, id);
        _rows.Add(new Row(
            path,
            Path.GetFileName(path),
            $"{Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}"
                + (imported ? "   (already imported - will be re-processed)" : ""),
            imported));
        return true;
    }

    private void RefreshList()
    {
        var selected = new HashSet<string>(_context?.Items
            .Where(i => i.Item.SourceFile is not null)
            .Select(i => i.Item.SourceFile!) ?? []);
        ItemList.ItemsSource = null;
        ItemList.ItemsSource = _rows;
        ItemList.SelectedItems.Clear();
        // re-select the files picked in a previous pass
        foreach (var row in _rows.Where(r => selected.Contains(r.Path)))
        {
            if (ItemList.ContainerFromItem(row) is ListBoxItem container)
            {
                container.IsSelected = true;
            }
            else
            {
                ItemList.SelectedItem = row;
            }
        }

        RemoveButton.IsEnabled = ItemList.SelectedItems.Count > 0;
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
}
