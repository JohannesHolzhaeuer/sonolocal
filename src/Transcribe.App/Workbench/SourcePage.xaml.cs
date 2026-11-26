using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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
        ShowSelected();
        return Task.CompletedTask;
    }

    private void OnPick(object sender, RoutedEventArgs e)
    {
        _context?.Source = (sender as Button) == CloudButton ? "cloud"
            : (sender as Button) == LocalButton ? "local" : "device";
        ShowSelected();
    }

    private void ShowSelected()
    {
        var selected = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        var unselected = new SolidColorBrush((Color)Application.Current.Resources["Transparent"]);
        Highlight(DeviceButton, _context?.Source == "device");
        Highlight(CloudButton, _context?.Source == "cloud");
        Highlight(LocalButton, _context?.Source == "local");

        void Highlight(Button button, bool isSelected) =>
            button.Background = isSelected ? selected : unselected;
    }
}
