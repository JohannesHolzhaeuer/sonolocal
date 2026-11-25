using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Last wizard page: persists the setup (recordings dir + environment state) and summarizes it.</summary>
public sealed partial class DonePage : WizardPage
{
    private SetupContext? _context;

    public DonePage()
    {
        InitializeComponent();
    }

    public override string Title => "Done";

    public override Task LoadAsync(SetupContext context)
    {
        _context = context;
        if (context.System is not null)
        {
            PlaudState.SaveRecordingsDir(context.RecordingsDir, context.BaseDir);
            var service = new SetupService(context.BaseDir);
            if (context.ToolStatuses.Count == Tools.All.Count && context.ToolStatuses.All(s => s.Ok))
            {
                service.RecordEnvironment(context.Backend, context.ToolStatuses);
            }
        }

        Render(context);
        return Task.CompletedTask;
    }

    private void Render(SetupContext context)
    {
        var lines = new List<string>();
        if (context.System is { } system)
        {
            lines.Add($"backend:   {context.Backend}");
            lines.Add($"whisper + llama installed under: {Path.Combine(context.BaseDir, "tools")}");
        }

        lines.Add($"recordings: {context.RecordingsDir}");
        SummaryText.Text = string.Join(Environment.NewLine, lines);

        var plaude = PlaudToolchain.FindInstalled(context.BaseDir) ?? Plaud.FindPlaud();
        WarningsText.Text = plaude is null
            ? "Heads up: the plaude CLI is not set up yet, so Plaud Note recordings cannot be listed or "
              + "downloaded yet. You can provision it in the Recordings step of this wizard "
              + $"(or install it yourself from {Plaud.Repo})."
            : "";
    }

    public override bool CanGoForward(SetupContext context) => context.System is not null;
}
