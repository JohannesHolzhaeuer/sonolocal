using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Checks and provisions whisper.cpp + llama.cpp with live progress.</summary>
public sealed partial class ToolsPage : WizardPage
{
    private SetupContext? _context;
    private bool _busy;

    public ToolsPage()
    {
        InitializeComponent();
    }

    public override string Title => "Tools";

    public override async Task LoadAsync(SetupContext context)
    {
        _context = context;
        if (context.System is null)
        {
            return;
        }

        // a build for the old backend shows up as not installed here (with the reason);
        // each tool is checked against its own backend
        var backends = context.ToolBackends();
        ShowStatuses(await Task.Run(() =>
        {
            var provisioner = new Provisioner(context.BaseDir);
            return Tools.All
                .Select(spec => provisioner.Check(spec, backends[spec.Name]))
                .ToList();
        }));
        if (AllReady(context.ToolStatuses))
        {
            ProgressText.Text = "Both tools are installed - nothing to do.";
            SetupButton.IsEnabled = false;
        }
    }

    public override bool CanGoForward(SetupContext context) => AllReady(context.ToolStatuses);

    private static bool AllReady(IReadOnlyList<ToolStatus> statuses) =>
        statuses.Count == Tools.All.Count && statuses.All(s => s.Ok);

    private void ShowStatuses(IReadOnlyList<ToolStatus> statuses)
    {
        _context?.ToolStatuses = statuses;
        StatusList.ItemsSource = statuses;
    }

    private async void OnSetup(object sender, RoutedEventArgs e)
    {
        if (_context?.System is null || _busy)
        {
            return;
        }

        _busy = true;
        SetupButton.IsEnabled = false;
        LogText.Text = "";
        // the bar shows each download's exact progress (spinning while a
        // server keeps the size to itself); a milestone ends the display
        var download = new DownloadRate();
        DownloadBar.IsIndeterminate = true;
        var context = _context;
        var service = new SetupService(context.BaseDir);

        try
        {
            var result = await service.EnsureToolsAsync(
                context.ToolBackends(),
                context.System,
                milestone: line => DispatcherQueue.TryEnqueue(() =>
                {
                    LogText.Text += line + Environment.NewLine;
                    ProgressText.Text = line;
                    download.Clear();
                    DownloadBar.IsIndeterminate = true;
                }),
                downloadProgress: (done, total) => DispatcherQueue.TryEnqueue(() =>
                {
                    download.Update(done, total, DateTimeOffset.Now);
                    var percent = Provisioner.Percent(done, total);
                    DownloadBar.IsIndeterminate = percent is null;
                    DownloadBar.Value = percent ?? 0;
                    ProgressText.Text = "Downloading: " + download.Describe();
                }));
            ShowStatuses(result);
            ProgressText.Text = result.All(s => s.Ok)
                ? "All tools are ready."
                : "Some tools could not be set up; see the ERROR lines in the log below.";
        }
        finally
        {
            _busy = false;
            SetupButton.IsEnabled = true;
            DownloadBar.IsIndeterminate = false;
            DownloadBar.Value = 0;
            RaiseStateChanged();
        }
    }
}
