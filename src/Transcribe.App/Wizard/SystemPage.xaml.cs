using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Detects the system and lets the user confirm the runtime backend.</summary>
public sealed partial class SystemPage : WizardPage
{
    private SetupContext? _context;

    public SystemPage()
    {
        InitializeComponent();
    }

    public override string Title => "System";

    public override async Task LoadAsync(SetupContext context)
    {
        _context = context;
        StatusText.Text = "Detecting your system ...";
        FactsBox.Visibility = Visibility.Collapsed;

        var system = await Task.Run(() => SystemDetector.Detect());
        context.System = system;
        context.Backend = Backends.Pick(system);

        FactsBox.Visibility = Visibility.Visible;
        FactsText.Text = system.Describe();
        StatusText.Text = "Here is what transcribe detected:";
        HintText.Text =
            system.HasGpu
                ? "An NVIDIA GPU was detected, so CUDA is the recommended backend."
                : system.VulkanAvailable
                    ? "No NVIDIA GPU was detected, but a Vulkan runtime is available."
                    : "No GPU backend was detected; transcribe will use the CPU.";
        RaiseStateChanged();
    }

    public override bool CanGoForward(SetupContext context) => context.System is not null;

    private void OnBackendChanged(object sender, RoutedEventArgs e)
    {
        if (_context?.System is null)
        {
            return;
        }

        var picked = (BackendCombo.SelectedItem as ComboBoxItem)?.Content.ToString();
        _context.Backend = picked switch
        {
            "NVIDIA CUDA" => "cuda",
            "Vulkan" => "vulkan",
            "CPU" => "cpu",
            _ => Backends.Pick(_context.System),
        };
    }
}
