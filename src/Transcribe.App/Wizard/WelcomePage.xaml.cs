namespace Transcribe.App.Wizard;

/// <summary>First wizard page: what the app does and what the wizard will do.</summary>
public sealed partial class WelcomePage : WizardPage
{
    public WelcomePage()
    {
        InitializeComponent();
    }

    public override string Title => "Welcome";
}
