using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sonolocal.Core;

namespace Sonolocal.App.Workbench;

/// <summary>
/// The "Change profile ..." dialog of one recording (the library tile's and
/// the detail view's button): the saved profiles - "No profile" first - with
/// the recording's profile preselected, and a line with the selected
/// profile's settings (its language, hint, attribution, ...). "Save" keeps
/// the choice for the recording (see <see cref="FileList.SaveProfile"/>): its
/// next run takes the settings of the profile for the steps that still run;
/// finished steps are kept. "Manage profiles ..." opens the profiles
/// settings (the caller's <see cref="WorkbenchPage.NewProfileRequested"/>).
/// </summary>
public static class ProfileDialog
{
    /// <summary>
    /// Shows the dialog for the recording <paramref name="id"/> (titled
    /// <paramref name="title"/> in the text) with the profiles of
    /// <paramref name="context"/>; returns whether the user saved a profile
    /// (the recording's saved settings changed). <paramref name="manageProfiles"/>
    /// runs when the user asks for the profiles settings.
    /// </summary>
    public static async Task<bool> ShowAsync(
        XamlRoot xamlRoot, WorkbenchContext context, string id, string title, Action manageProfiles)
    {
        var choices = FileList.Choices(context.Profiles);
        var saved = AppState.LoadFileSettings(id, context.BaseDir)?.Profile;
        var box = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        foreach (var choice in choices)
        {
            box.Items.Add(choice);
        }

        // preselect what the next run would use
        box.SelectedItem = FileList.ChoiceFor(saved, choices);
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8, FontSize = 12 };
        void Describe() => description.Text = DescribeChoice(box.SelectedItem as WorkbenchItem.ProfileChoice, context.Profiles);
        box.SelectionChanged += (_, _) => Describe();
        Describe();

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Profile of the recording",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"{title}: the profile's settings (language, whisper hint, speaker attribution, "
                            + "spelling correction, audio enhancement, VAD, summary instructions) apply to the "
                            + "steps that still run; finished steps are kept. Resume processing to run them.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    box,
                    description,
                },
            },
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Manage profiles ...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await Dialogs.ShowAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            FileList.SaveProfile(context, id, (box.SelectedItem as WorkbenchItem.ProfileChoice)?.Name);
            return true;
        }

        if (result == ContentDialogResult.Secondary)
        {
            manageProfiles();
        }

        return false;
    }

    /// <summary>
    /// The settings of the selected choice (for the line under the box):
    /// the profile's summary, or what "no profile" means; a profile that is
    /// not saved (any more) is named as unknown.
    /// </summary>
    private static string DescribeChoice(WorkbenchItem.ProfileChoice? choice, IReadOnlyList<Profile> profiles) =>
        choice?.Name is not { } name
            ? "No profile: the environment's default settings (language detected, VAD on with the default values)."
            : profiles.FirstOrDefault(p => p.Name == name) is { } profile
                ? profile.Summary
                : $"The profile \"{name}\" no longer exists.";
}
