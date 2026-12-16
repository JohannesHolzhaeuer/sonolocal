using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App.Workbench;

/// <summary>One selectable input item of a processing run.</summary>
/// <param name="Item">The unit the processing run is built from.</param>
/// <param name="Label">Primary list line (id or file name + date).</param>
/// <param name="Detail">Secondary list line (duration, download/import state).</param>
/// <param name="Imported">Whether transcript + summary already exist for it.</param>
/// <param name="DurationSeconds">Audio length when known (device/cloud), else <see langword="null"/>.</param>
public sealed record WorkbenchItem(
    RecordingService.WorkItem Item,
    string Label,
    string Detail,
    bool Imported,
    double? DurationSeconds)
{
    /// <summary>
    /// The per-file settings (the applied profile; the speaker names are
    /// added after attribution); persisted in <c>transcribe.json</c> keyed by the
    /// recording id.
    /// </summary>
    public FileSettings Settings { get; init; } = new();

    /// <summary>One selectable profile of a file-list row's profile box.</summary>
    public sealed record ProfileChoice(string? Name, string Label)
    {
        public override string ToString() => Label;
    }
}

/// <summary>
/// The shared behavior of the file-list source pages (device, cloud, local):
/// the rows' profile choices and persisting a row's profile choice.
/// </summary>
public static class FileList
{
    /// <summary>The profile choices of one row: "No profile" first, then the saved profiles.</summary>
    public static IReadOnlyList<WorkbenchItem.ProfileChoice> Choices(IReadOnlyList<Profile> profiles) =>
        (List<WorkbenchItem.ProfileChoice>)
        [
            new WorkbenchItem.ProfileChoice(null, "No profile"),
            .. profiles.Select(p => new WorkbenchItem.ProfileChoice(p.Name, p.Name)),
        ];

    /// <summary>The per-file settings a row commits: the saved ones with the row's profile applied.</summary>
    public static FileSettings Settings(WorkbenchContext context, string id, string? profile) =>
        (AppState.LoadFileSettings(id, context.BaseDir) ?? new FileSettings())
        with { Profile = profile };

    /// <summary>Persists a row's profile choice (keeping the saved speaker names).</summary>
    public static void SaveProfile(WorkbenchContext context, string id, string? profile)
    {
        var settings = AppState.LoadFileSettings(id, context.BaseDir) ?? new FileSettings();
        AppState.SaveFileSettings(id, settings with { Profile = profile }, context.BaseDir);
    }

    /// <summary>Persists the date the user picked for a recording (keeping its other saved settings).</summary>
    public static void SaveDate(WorkbenchContext context, string id, DateTime date)
    {
        var settings = AppState.LoadFileSettings(id, context.BaseDir) ?? new FileSettings();
        AppState.SaveFileSettings(id, settings with { Date = date }, context.BaseDir);
    }

    /// <summary>
    /// The choice object for a profile name (the "No profile" choice for
    /// <see langword="null"/>; a deleted profile falls back to it).
    /// </summary>
    public static WorkbenchItem.ProfileChoice? ChoiceFor(
        string? profile, IReadOnlyList<WorkbenchItem.ProfileChoice> choices) =>
        profile is null
            ? choices[0]
            : choices.FirstOrDefault(c => c.Name == profile) ?? choices[0];
}

/// <summary>
/// Shared state the workbench pages read and update while the user walks
/// through a processing run: source, selected items, models, and hints.
/// </summary>
public sealed class WorkbenchContext
{
    public string BaseDir { get; init; } = AppPaths.BaseDir;

    /// <summary>The detected machine (for the model recommendation); <see langword="null"/> when not detected.</summary>
    public SystemInfo? System { get; set; }

    /// <summary>The machine-wide backend the tools are installed for (for display).</summary>
    public string Backend { get; set; } = "cpu";

    /// <summary>Backend whisper.cpp is installed for (for time estimates).</summary>
    public string WhisperBackend { get; set; } = "cpu";

    /// <summary>Backend llama.cpp is installed for (for time estimates).</summary>
    public string LlamaBackend { get; set; } = "cpu";

    public string RecordingsDir { get; set; } = AppPaths.DefaultRecordingsDir;

    /// <summary>Root directory for the downloaded models.</summary>
    public string ModelsDir { get; set; } = ModelStore.ModelsRoot(AppPaths.BaseDir);

    /// <summary>The selected input source: "device" | "cloud" | "local".</summary>
    public string Source { get; set; } = "device";

    /// <summary>
    /// Whether a source is remembered (saved in <c>transcribe.json</c>) as the
    /// pre-selection for the next import. The recordings library still opens first.
    /// </summary>
    public bool RememberSource { get; set; }

    /// <summary>Device connection: "ble" | "usb".</summary>
    public string DeviceBackend { get; set; } = "ble";

    /// <summary>USB mount path (usb only).</summary>
    public string? Mount { get; set; }

    /// <summary>The items selected for processing (written by the source page).</summary>
    public List<WorkbenchItem> Items { get; set; } = [];

    /// <summary>Whisper model file (<see langword="null"/> = saved default / recommendation).</summary>
    public string? WhisperModel { get; set; }

    /// <summary>Llama model file (<see langword="null"/> = saved default / recommendation).</summary>
    public string? LlamaModel { get; set; }

    public string RecordingType { get; set; } = "general";

    public string? Dictionary { get; set; }

    /// <summary>The language the summary card is written in (a code of <see cref="Models.Languages"/>; <see langword="null"/> = the operating system's language).</summary>
    public string? SummaryLanguage { get; set; }

    /// <summary>The optional audio preprocessing (ffmpeg enhance) for this run; on by default.</summary>
    public bool AudioEnhance { get; set; } = true;

    /// <summary>The optional speaker attribution (pyannote) for this run.</summary>
    public bool SpeakerAttribution { get; set; }

    /// <summary>The Hugging Face token the speaker attribution needs (<see langword="null"/> = not set).</summary>
    public string? HfToken { get; set; }

    /// <summary>The models added through the Hugging Face search (see <see cref="AppSettings.HubModels"/>); the llama selection resolves against them too.</summary>
    public IReadOnlyList<ModelInfo> HubModels { get; set; } = [];

    /// <summary>The saved profiles (see <see cref="Profile"/>); the per-file profile choice.</summary>
    public IReadOnlyList<Profile> Profiles { get; set; } = [];
}

/// <summary>
/// Base class for the workbench pages (source, device, cloud, local,
/// processing). Pages are UserControls; the host calls <see cref="LoadAsync"/>
/// when the page becomes current, asks <see cref="CanGoForward"/> for the Next
/// button, and calls <see cref="CommitSelection"/> before leaving the source
/// page and the file lists. Long-running steps report through
/// <see cref="ShowMilestone"/> and <see cref="ShowProgress"/>.
/// </summary>
public abstract class WorkbenchPage : UserControl
{
    public abstract string Title { get; }

    /// <summary>Raised when the page's readiness may have changed (async work finished).</summary>
    public event EventHandler? StateChanged;

    /// <summary>Raised when the user asks to manage the profiles (the "Profiles" button).</summary>
    public event EventHandler? NewProfileRequested;

    protected void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Raises <see cref="NewProfileRequested"/> (the "Profiles" button).</summary>
    protected void RequestNewProfile() => NewProfileRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Called when the page becomes current.</summary>
    public virtual Task LoadAsync(WorkbenchContext context) => Task.CompletedTask;

    /// <summary>Whether the Next button should be enabled right now.</summary>
    public virtual bool CanGoForward(WorkbenchContext context) => true;

    /// <summary>
    /// Applies a saved profile list to the page (after the profiles page);
    /// the file-list pages update the rows' profile boxes. A rename
    /// (<paramref name="renamedFrom"/> → <paramref name="renamedTo"/>) re-points
    /// the rows' in-memory selections to the new name.
    /// </summary>
    public virtual void RefreshProfiles(
        IReadOnlyList<Profile> profiles, string? renamedFrom = null, string? renamedTo = null) { }

    /// <summary>
    /// Applies the page's choice when the run goes on with it (the source
    /// page: remembers or forgets the input source for the next start; the
    /// file lists: writes the selected items into the context).
    /// </summary>
    public virtual void CommitSelection(WorkbenchContext context) { }

    /// <summary>A milestone line of the step currently running on this page.</summary>
    public virtual void ShowMilestone(string line) { }

    /// <summary>
    /// A verbose tool output line (ffmpeg, whisper or llama) of the step
    /// currently running on this page.
    /// </summary>
    public virtual void ShowLogLine(string line) { }

    /// <summary>A full snapshot of the transcript or summary currently being generated.</summary>
    public virtual void ShowLiveOutput(LiveOutputUpdate update) { }

    /// <summary>The pipeline step of one recording that is about to run (see <see cref="ProcessingStep"/>).</summary>
    public virtual void ShowStepStarted(ProcessingStepUpdate update) { }

    /// <summary>The progress of the current step: a percentage, or <see langword="null"/> (indeterminate).</summary>
    public virtual void ShowProgress(double? percent) { }

    /// <summary>Byte-level progress of a model download.</summary>
    public virtual void ShowModelDownloadProgress(ModelDownloadProgress progress) { }
}
