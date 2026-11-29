using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Transcribe.Core;
using Windows.UI;

namespace Transcribe.App.Workbench;

/// <summary>Step 1 of the workbench: pick where the recordings of this run come from.</summary>
public sealed partial class SourcePage : WorkbenchPage
{
    private WorkbenchContext? _context;

    public SourcePage()
    {
        InitializeComponent();
    }

    public override string Title => "Source";

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        // the remembered state (a start that skipped to the file list comes
        // back here with Back; the choice made so far is pre-selected)
        RememberCheckBox.IsChecked = context.RememberSource;
        ShowSelected();
        return Task.CompletedTask;
    }

    public override void CommitSelection(WorkbenchContext context)
    {
        // the choice the run goes on with: remembered (the next start skips
        // this step) or forgotten (the source page is shown on the start)
        PlaudState.SaveSource(context.RememberSource ? context.Source : null, context.BaseDir);
    }

    private void OnPick(object sender, RoutedEventArgs e)
    {
        _context?.Source = (sender as Button) == CloudButton ? "cloud"
            : (sender as Button) == LocalButton ? "local" : "device";
        ShowSelected();
    }

    private void OnRememberToggled(object sender, RoutedEventArgs e)
    {
        if (_context is { } context)
        {
            context.RememberSource = RememberCheckBox.IsChecked == true;
        }
    }

    private void ShowSelected()
    {
        // The WinUI resource indexer throws (unlike WPF) when a key is missing,
        // and system themes can define different resources, so resolve the
        // highlight brush defensively instead of hard-coding a lookup.
        var selected = Application.Current.Resources
            .TryGetValue("SubtleFillColorSecondaryBrush", out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(new Color { R = 0x80, G = 0x80, B = 0x80 });
        var unselected = new SolidColorBrush(new Color()); // fully transparent
        Highlight(DeviceButton, _context?.Source == "device");
        Highlight(CloudButton, _context?.Source == "cloud");
        Highlight(LocalButton, _context?.Source == "local");

        void Highlight(Button button, bool isSelected) =>
            button.Background = isSelected ? selected : unselected;
    }
}
