using Microsoft.UI.Xaml;
using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Chooses the recordings directory and sets up plaude (found, or self-provisioned here).</summary>
public sealed partial class RecordingsPage : WizardPage
{
    private SetupContext? _context;
    private bool _busy;

    public RecordingsPage()
    {
        InitializeComponent();
    }

    public override string Title => "Recordings";

    public override async Task LoadAsync(SetupContext context)
    {
        _context = context;
        var saved = PlaudState.Load(context.BaseDir);
        if (saved is not null)
        {
            context.RecordingsDir = saved.RecordingsDir;
        }

        DirBox.Text = context.RecordingsDir;
        await UpdatePlaudeStatusAsync();
        await UpdateCloudStatusAsync();
    }

    public override bool CanGoForward(SetupContext context) => !string.IsNullOrWhiteSpace(context.RecordingsDir);

    private async Task UpdatePlaudeStatusAsync()
    {
        var installed = await Task.Run(() => new PlaudToolchain(_context!.BaseDir).Check());
        if (installed.Ok)
        {
            PlaudText.Text = $"Installed: {Path.Combine(_context!.BaseDir, installed.Path!)}";
            ProvisionButton.Visibility = Visibility.Collapsed;
            LogScroll.Visibility = Visibility.Collapsed;
            return;
        }

        var onPath = Plaud.FindPlaud();
        if (onPath is not null)
        {
            PlaudText.Text = $"Found on PATH: {onPath}";
            ProvisionButton.Visibility = Visibility.Collapsed;
            LogScroll.Visibility = Visibility.Collapsed;
            return;
        }

        PlaudText.Text = "Not found. It can be installed right here: the Rust toolchain is downloaded and "
            + "plaude is built locally (about 1.5 GB, a few minutes). "
            + "The rest of the setup works without it.";
        ProvisionButton.Visibility = Visibility.Visible;
    }

    private async Task UpdateCloudStatusAsync()
    {
        var installed = await Task.Run(() => new PlaudCloudToolchain(_context!.BaseDir).Check());
        if (installed.Ok)
        {
            CloudText.Text = $"Installed: {Path.Combine(_context!.BaseDir, installed.Path!)} ({installed.Version})";
            CloudProvisionButton.Visibility = Visibility.Collapsed;
            CloudLogScroll.Visibility = Visibility.Collapsed;
            return;
        }

        CloudText.Text = "Not installed. It can be set up right here: a pinned Node.js distribution and the "
            + "official Plaud cloud CLI (@plaud-ai/cli) are downloaded into the tools folder (about 90 MB, "
            + "a few minutes). Only needed for the Plaud cloud recordings source.";
        CloudProvisionButton.Visibility = Visibility.Visible;
    }

    private void OnDirChanged(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
    {
        if (_context is not null)
        {
            _context.RecordingsDir = DirBox.Text.Trim();
        }

        RaiseStateChanged();
    }

    private async void OnProvision(object sender, RoutedEventArgs e)
    {
        if (_context is null || _busy)
        {
            return;
        }

        _busy = true;
        ProvisionButton.IsEnabled = false;
        ProvisionButton.Content = "Provisioning plaude ...";
        LogText.Text = "";
        LogScroll.Visibility = Visibility.Visible;
        var context = _context;

        try
        {
            await Task.Run(() =>
            {
                var toolchain = new PlaudToolchain(
                    context.BaseDir,
                    milestone: line => DispatcherQueue.TryEnqueue(() =>
                    {
                        LogText.Text += line + Environment.NewLine;
                        LogScroll.ScrollToVerticalOffset(double.PositiveInfinity);
                    }));
                return toolchain.EnsureAsync();
            });
            await UpdatePlaudeStatusAsync();
        }
        finally
        {
            _busy = false;
            ProvisionButton.IsEnabled = true;
            ProvisionButton.Content = "Provision plaude (download Rust + build, a few minutes)";
        }
    }

    private async void OnCloudProvision(object sender, RoutedEventArgs e)
    {
        if (_context is null || _busy)
        {
            return;
        }

        _busy = true;
        CloudProvisionButton.IsEnabled = false;
        CloudProvisionButton.Content = "Setting up the Plaud cloud CLI ...";
        CloudLogText.Text = "";
        CloudLogScroll.Visibility = Visibility.Visible;
        var context = _context;

        try
        {
            var status = await Task.Run(() =>
            {
                var toolchain = new PlaudCloudToolchain(
                    context.BaseDir,
                    milestone: line => DispatcherQueue.TryEnqueue(() =>
                    {
                        CloudLogText.Text += line + Environment.NewLine;
                        CloudLogScroll.ScrollToVerticalOffset(double.PositiveInfinity);
                    }));
                return toolchain.EnsureAsync();
            });
            await UpdateCloudStatusAsync();
            if (!status.Ok)
            {
                CloudLogText.Text += $"setup failed: {status.Detail}{Environment.NewLine}";
            }
        }
        finally
        {
            _busy = false;
            CloudProvisionButton.IsEnabled = true;
            CloudProvisionButton.Content = "Set up (download Node.js + CLI, about 90 MB)";
        }
    }
}
