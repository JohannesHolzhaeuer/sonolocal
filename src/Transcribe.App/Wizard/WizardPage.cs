using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Wizard;

/// <summary>Shared state the wizard pages read and update while the user walks through setup.</summary>
public sealed class SetupContext
{
    public string BaseDir { get; init; } = AppPaths.BaseDir;

    public SystemInfo? System { get; set; }

    /// <summary>Backend to provision ("cuda" | "vulkan" | "cpu").</summary>
    public string Backend { get; set; } = "cpu";

    public string RecordingsDir { get; set; } = AppPaths.DefaultRecordingsDir;

    /// <summary>Whisper model file picked in the wizard (<see langword="null"/> = the recommendation).</summary>
    public string? WhisperModel { get; set; }

    /// <summary>Llama model file picked in the wizard (<see langword="null"/> = the recommendation).</summary>
    public string? LlamaModel { get; set; }

    /// <summary>The optional speaker attribution (pyannote), picked on the Speakers page.</summary>
    public bool SpeakerAttribution { get; set; }

    /// <summary>The Hugging Face token the speaker attribution needs (<see langword="null"/> = not set).</summary>
    public string? HfToken { get; set; }

    /// <summary>The recording's language (whisper's <c>-l</c> code, <c>auto</c> = detect), picked on the Models page.</summary>
    public string Language { get; set; } = "auto";

    public IReadOnlyList<ToolStatus> ToolStatuses { get; set; } = [];
}

/// <summary>
/// Base class for wizard pages. Pages are UserControls; the host calls
/// <see cref="LoadAsync"/> when the page becomes current and asks
/// <see cref="CanGoForward"/> before enabling the Next button. Pages raise
/// <see cref="StateChanged"/> when async work changes their readiness.
/// </summary>
public abstract class WizardPage : UserControl
{
    public abstract string Title { get; }

    /// <summary>Raised when the page's readiness may have changed (async work finished).</summary>
    public event EventHandler? StateChanged;

    protected void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Called when the page becomes current.</summary>
    public virtual Task LoadAsync(SetupContext context) => Task.CompletedTask;

    /// <summary>Whether the Next button should be enabled right now.</summary>
    public virtual bool CanGoForward(SetupContext context) => true;
}
