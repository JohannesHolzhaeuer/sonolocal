using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;

namespace Transcribe.App.Settings;

/// <summary>
/// Base class for the settings pages (the profiles and the environment
/// check): full pages in the main window's page host instead of modal
/// dialogs, so the content gets the window's width and the page the user
/// came from stays alive underneath (a workbench's file rows, a run in
/// progress). The host calls <see cref="LoadAsync"/> every time the page
/// is shown (a fresh check / re-seed on each open); "Back" in the nav bar
/// discards any changes and returns to the page the user came from.
/// </summary>
public abstract class SettingsPage : UserControl
{
    public abstract string Title { get; }

    /// <summary>
    /// The label of the nav bar's action button while this page is shown
    /// (<see langword="null"/> = the nav bar carries "Back" only). The
    /// button stays pinned at the window's bottom while the page content
    /// scrolls.
    /// </summary>
    public virtual string? ActionLabel => null;

    /// <summary>
    /// Runs the nav bar's action (the profiles page's "Save", which persists
    /// and raises <c>ProfilesSaved</c>); the host handles returning to the
    /// page below in the action's event handler.
    /// </summary>
    public virtual Task InvokeActionAsync() => Task.CompletedTask;

    /// <summary>Called when the page is shown.</summary>
    public virtual Task LoadAsync(WorkbenchContext context) => Task.CompletedTask;
}
