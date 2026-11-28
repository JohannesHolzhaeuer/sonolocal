using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Detects the system and lets the user confirm the runtime backends.</summary>
public sealed partial class SystemPage : WizardPage
{
    private SetupContext? _context;
    private bool _loading;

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
        context.WhisperBackend = Backends.PickForTool(system, "whisper");
        context.LlamaBackend = Backends.PickForTool(system, "llama");

        // select the matching item when the picked backend is not the auto one
        // (the user came back after choosing an explicit backend)
        _loading = true;
        Select(WhisperBackendCombo, context.WhisperBackend, WhisperAuto(system), WhisperValue);
        Select(LlamaBackendCombo, context.LlamaBackend, LlamaAuto(system), LlamaValue);
        _loading = false;

        FactsBox.Visibility = Visibility.Visible;
        FactsText.Text = system.Describe();
        StatusText.Text = "Here is what transcribe detected:";
        HintText.Text = HintFor(system);
        RaiseStateChanged();
    }

    public override bool CanGoForward(SetupContext context) => context.System is not null;

    private static string WhisperAuto(SystemInfo system) => Backends.PickForTool(system, "whisper");

    private static string LlamaAuto(SystemInfo system) => Backends.PickForTool(system, "llama");

    private static string? WhisperValue(string content) => content switch
    {
        "NVIDIA CUDA" => "cuda",
        "Vulkan" => "vulkan",
        "CPU" => "cpu",
        _ => null, // Auto (recommended)
    };

    private static string? LlamaValue(string content) => content switch
    {
        "NVIDIA CUDA" => "cuda",
        "Intel SYCL (Intel GPU)" => "sycl",
        "Vulkan" => "vulkan",
        "CPU" => "cpu",
        _ => null, // Auto (recommended)
    };

    /// <summary>Selects the item matching <paramref name="backend"/>; Auto when it is the auto-picked one.</summary>
    private static void Select(ComboBox box, string backend, string autoBackend, Func<string, string?> valueOf)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            var value = valueOf(item.Content.ToString()!);
            if (value is null ? backend == autoBackend : value == backend)
            {
                box.SelectedItem = item;
                break;
            }
        }
    }

    private void OnWhisperBackendChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _context?.System is not { } system)
        {
            return;
        }

        var picked = (WhisperBackendCombo.SelectedItem as ComboBoxItem)?.Content.ToString();
        _context.WhisperBackend = WhisperValue(picked ?? "") ?? WhisperAuto(system);
    }

    private void OnLlamaBackendChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _context?.System is not { } system)
        {
            return;
        }

        var picked = (LlamaBackendCombo.SelectedItem as ComboBoxItem)?.Content.ToString();
        _context.LlamaBackend = LlamaValue(picked ?? "") ?? LlamaAuto(system);
    }

    private static string HintFor(SystemInfo system) =>
        system.HasGpu
            ? "An NVIDIA GPU was detected, so CUDA is the recommended backend for both tools."
            : system.HasIntelGpu
                ? "An Intel GPU was detected: llama.cpp uses the Intel SYCL backend (prebuilt binaries that "
                    + "ship their oneAPI runtime), and whisper.cpp runs on "
                    + (system.VulkanAvailable ? "Vulkan." : "the CPU (whisper.cpp has no Intel SYCL build).")
                : system.VulkanAvailable
                    ? "No NVIDIA GPU was detected, but a Vulkan runtime is available."
                    : "No GPU backend was detected; transcribe will use the CPU.";
}
