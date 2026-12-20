using Microsoft.UI.Xaml.Controls;
using Sonolocal.App.Workbench;

namespace Sonolocal.App.Settings;

/// <summary>
/// One section of the settings page (info, directories, whisper, llama,
/// Transcribe 2, Hugging Face, pyannote, temperature, profiles): a user
/// control the page
/// shows in its content pane. <see cref="LoadAsync"/> runs whenever the
/// section becomes visible, so every visit shows the current status.
/// </summary>
public abstract class SettingsSection : UserControl
{
    /// <summary>The section's title: over its content and in the page's navigation.</summary>
    public abstract string Title { get; }

    /// <summary>The section's icon in the navigation: a Segoe Fluent Icons glyph.</summary>
    public abstract string Glyph { get; }

    /// <summary>Called whenever the section is shown.</summary>
    public virtual Task LoadAsync(WorkbenchContext context) => Task.CompletedTask;
}
