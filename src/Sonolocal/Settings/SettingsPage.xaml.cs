using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sonolocal.App.Workbench;
using Sonolocal.Core;

namespace Sonolocal.App.Settings;

/// <summary>
/// The settings (the header's gear button): the sections in a list on the
/// left - info, directories, whisper, llama, Transcribe 2, Hugging Face,
/// pyannote, temperature and profiles - and the selected section's content on the
/// right, like the Windows Settings app. A page in the main window (not a
/// modal dialog): the page the user came from stays alive underneath (a
/// workbench's file rows, a run in progress); "Back" in the nav bar returns
/// to it.
/// </summary>
public sealed partial class SettingsPage : UserControl
{
    /// <summary>One entry of the section list: the section's name and icon.</summary>
    private sealed record NavItem(string Title, string Glyph)
    {
        // the list item's name for UI Automation
        public override string ToString() => Title;
    }

    /// <summary>The nav bar's title while the page is shown.</summary>
    public const string Title = "Settings";

    private readonly SetupService _service;
    private readonly SettingsSection[] _sections;
    private SettingsSection? _current;
    private SettingsState? _state;
    private IReadOnlyList<ToolUpdate> _availableUpdates = [];
    private WorkbenchContext? _context;
    private bool _refreshing;

    public SettingsPage(Window window, SetupService service, ThermalThrottle throttle)
    {
        InitializeComponent();
        _service = service;
        Throttle = throttle;
        _sections =
        [
            new InfoSection(this),
            new DirectoriesSection(this, window),
            new WhisperSection(this),
            new LlamaSection(this),
            new Transcribe2Section(this),
            new HuggingFaceSection(this),
            new PyannoteSection(this),
            new TemperatureSection(this),
            new ProfilesSection(this),
        ];
        NavList.ItemsSource = _sections.Select(s => new NavItem(s.Title, s.Glyph)).ToList();
    }

    /// <summary>The setup service the tool sections provision with.</summary>
    internal SetupService Service => _service;

    /// <summary>
    /// The temperature limit owner of the runs (the processing page's
    /// throttle), shared with the temperature section.
    /// </summary>
    internal ThermalThrottle Throttle { get; }

    /// <summary>
    /// What the sections show: the detected machine, the tools' statuses and
    /// the saved settings (<see langword="null"/> before the first load).
    /// </summary>
    public SettingsState? State => _state;

    /// <summary>Raised when the profiles were saved (with the saved list).</summary>
    public event EventHandler<ProfilesSection.SavedProfiles>? ProfilesSaved;

    /// <summary>Raised when the user wants the full setup wizard instead (the info section).</summary>
    public event EventHandler? WizardRequested;

    /// <summary>Raised when the recordings or models directory was saved.</summary>
    public event EventHandler? DirectoriesChanged;

    /// <summary>Called when the page is shown: reads the state, then the visible section.</summary>
    public async Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        // a page shown for the first time opens on the first section; one
        // shown again keeps the section the user left
        if (_current is null)
        {
            Show(_sections[0]);
        }

        await RefreshAsync();
    }

    /// <summary>
    /// Reads the machine, the tools' statuses and the settings again (after
    /// a setup action) and reloads the visible section. When every tool is
    /// installed, the recorded environment follows the installed state.
    /// </summary>
    public async Task RefreshAsync()
    {
        if (_context is not { } context || _refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            _state = await SettingsState.LoadAsync(context.BaseDir);
            if (_state.Tools.Count == Tools.All.Count && _state.Tools.All(t => t.Ok))
            {
                _service.RecordEnvironment(
                    _state.WhisperBackend == _state.LlamaBackend ? _state.WhisperBackend : "mixed",
                    _state.Tools, _state.ToolBackends());
            }

            if (_current is { } current)
            {
                await current.LoadAsync(context);
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>Makes release updates discovered at startup available to the tool sections.</summary>
    public void SetAvailableUpdates(IReadOnlyList<ToolUpdate> updates)
    {
        _availableUpdates = updates;
    }

    /// <summary>Whether a newer release of <paramref name="tool"/> ("whisper" or "llama") is available.</summary>
    public bool HasUpdate(string tool) =>
        _availableUpdates.Any(update => update.Spec.Name.Equals(tool, StringComparison.OrdinalIgnoreCase));

    /// <summary>The newest available version of <paramref name="tool"/> (see <see cref="HasUpdate"/>), or <see langword="null"/>.</summary>
    public string? LatestVersion(string tool) =>
        _availableUpdates.FirstOrDefault(update => update.Spec.Name.Equals(tool, StringComparison.OrdinalIgnoreCase))?.LatestVersion;

    /// <summary>
    /// Installs the updates discovered at startup: each tool with an update
    /// (and llama.cpp when the selected model needs a newer build) is
    /// replaced while its section is shown, so the log of the run is visible.
    /// </summary>
    public async Task ApplyAvailableUpdatesAsync()
    {
        var whisper = (WhisperSection)_sections[2];
        var llama = (LlamaSection)_sections[3];
        var pyannote = (PyannoteSection)_sections[6];
        if (_context is { } context)
        {
            // the sections' facts (the installed versions, the Qwen4 build
            // check) come from their load; only the visible one is loaded
            // when the page opens
            await llama.LoadAsync(context);
        }

        if (HasUpdate("whisper"))
        {
            Show(whisper);
            await whisper.EnsureToolAsync();
        }

        if (HasUpdate("llama") || llama.NeedsNewerBuild)
        {
            Show(llama);
            await llama.EnsureToolAsync();
        }

        if (HasUpdate("pyannote"))
        {
            // the pipeline's Python: the setup replaces it with the newest one
            Show(pyannote);
            await pyannote.EnsureToolAsync();
        }

        // the updates whose tool is installed afterwards are no longer
        // offered (the startup check reads the releases again right after)
        SetAvailableUpdates(_availableUpdates
            .Where(update => update.Spec == Tools.Pyannote
                ? _state?.Pyannote.Ok != true
                : _state?.Tools.FirstOrDefault(
                    t => t.Spec.Name.Equals(update.Spec.Name, StringComparison.OrdinalIgnoreCase)) is { Ok: false })
            .ToList());
    }

    /// <summary>Opens the profiles (the file lists' "Profiles" buttons).</summary>
    public void ShowProfiles() => Show(_sections[8]);

    /// <summary>Raises <see cref="ProfilesSaved"/> (the profiles section saved).</summary>
    internal void OnProfilesSaved(ProfilesSection.SavedProfiles saved) => ProfilesSaved?.Invoke(this, saved);

    /// <summary>Raises <see cref="WizardRequested"/> (the info section's wizard button).</summary>
    internal void OnWizardRequested() => WizardRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Raises <see cref="DirectoriesChanged"/> (the directories section saved a folder).</summary>
    internal void OnDirectoriesChanged() => DirectoriesChanged?.Invoke(this, EventArgs.Empty);

    private void OnSectionSelected(object sender, SelectionChangedEventArgs e)
    {
        // Show sets the selection itself: that event must not show again
        if (NavList.SelectedIndex is { } index && index >= 0 && !ReferenceEquals(_current, _sections[index]))
        {
            Show(_sections[index]);
        }
    }

    private void Show(SettingsSection section)
    {
        _current = section;
        SectionTitle.Text = section.Title;
        SectionHost.Content = section;
        var index = Array.IndexOf(_sections, section);
        if (NavList.SelectedIndex != index)
        {
            NavList.SelectedIndex = index;
        }

        if (_context is { } context && _state is not null)
        {
            _ = section.LoadAsync(context);
        }
    }
}
