using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// The profiles section of the settings page: named settings bundles
/// (language, recording type, dictionary, the VAD settings, speaker
/// attribution, the pool of speaker names (the suggestions the naming dialog
/// offers), the audio enhancement toggle (On by default), the optional
/// spelling correction, and the summarization instructions). Models are
/// selected on the whisper and llama sections and are not profile settings.
/// The in-memory list is the single source of truth while the settings are
/// shown; "Save profile" validates the editor, persists the list to
/// <c>transcribe.json</c> and raises <see cref="ProfilesSaved"/> (the host
/// updates the pages below); leaving the settings discards unsaved changes.
/// </summary>
public sealed partial class ProfilesSection : SettingsSection
{
    private readonly SettingsPage _hub;
    private string _baseDir = AppPaths.BaseDir;
    private readonly List<Profile> _profiles = [];
    private Profile? _selected;

    /// <summary>The saved profiles; <see cref="RenamedFrom"/>/<see cref="RenamedTo"/> name a rename (null when none).</summary>
    public sealed record SavedProfiles(
        IReadOnlyList<Profile> Profiles, string? RenamedFrom, string? RenamedTo);

    public ProfilesSection(SettingsPage hub)
    {
        InitializeComponent();
        _hub = hub;
        LanguageBox.ItemsSource = Models.Languages;
        RecordingTypeBox.ItemsSource = WhisperPrompt.Types;
    }

    public override string Title => "Profiles";

    public override string Glyph => "\uE77B";

    /// <summary>
    /// Every show starts from the saved list: unsaved edits of an earlier
    /// visit are discarded (like "Back" did when this was a page of its own).
    /// </summary>
    public override Task LoadAsync(WorkbenchContext context)
    {
        _baseDir = context.BaseDir;
        _profiles.Clear();
        _profiles.AddRange(context.Profiles);
        _selected = null;
        ErrorText.Visibility = Visibility.Collapsed;
        SavedText.Text = "";
        DeleteButton.IsEnabled = false;
        ProfileList.ItemsSource = null;
        ProfileList.ItemsSource = _profiles;
        if (_profiles.Count > 0)
        {
            ProfileList.SelectedIndex = 0;
        }

        return Task.CompletedTask;
    }

    private void OnProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        var selected = ProfileList.SelectedItem as Profile;
        DeleteButton.IsEnabled = selected is not null;
        if (selected is null)
        {
            return;
        }

        _selected = selected;
        SeedPanel(selected);
    }

    /// <summary>Fills the edit panel with <paramref name="profile"/>'s values.</summary>
    private void SeedPanel(Profile profile)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        SavedText.Text = "";
        NameBox.Text = profile.Name;
        LanguageBox.SelectedItem = Models.Languages.FirstOrDefault(l => l.Code == profile.Language)
            ?? Models.Languages[0];
        RecordingTypeBox.SelectedItem = WhisperPrompt.Types.FirstOrDefault(t => t.Value == profile.RecordingType)
            ?? WhisperPrompt.Types[0];
        DictionaryBox.Text = profile.Dictionary ?? "";
        VadSwitch.IsOn = profile.VadEnabled;
        SetVadEnabled(profile.VadEnabled);
        VadThresholdBox.Value = profile.VadThreshold;
        VadMinSpeechBox.Value = profile.VadMinSpeechMs;
        VadMinSilenceBox.Value = profile.VadMinSilenceMs;
        VadSpeechPadBox.Value = profile.VadSpeechPadMs;
        VadOverlapBox.Value = profile.VadOverlap;
        AttributionSwitch.IsOn = profile.SpeakerAttribution;
        SeedSpeakers(profile.Speakers);
        EnhanceSwitch.IsOn = profile.AudioEnhance;
        SpellingSwitch.IsOn = profile.SpellingCorrection;
        SummaryPromptBox.Text = profile.SummaryPrompt;
        SpeakerCountBox.Value = profile.SpeakerCount ?? double.NaN;
    }

    private void OnVadToggled(object sender, RoutedEventArgs e)
    {
        SetVadEnabled(VadSwitch.IsOn);
    }

    // the parameter boxes are hidden (not only disabled) while VAD is off, so
    // the panel stays short enough to fit the window height
    private void SetVadEnabled(bool enabled)
    {
        VadParamsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        VadThresholdBox.IsEnabled = enabled;
        VadMinSpeechBox.IsEnabled = enabled;
        VadMinSilenceBox.IsEnabled = enabled;
        VadSpeechPadBox.IsEnabled = enabled;
        VadOverlapBox.IsEnabled = enabled;
    }

    // -- the speaker name pool --------------------------------------------------------

    /// <summary>Fills the name list with the profile's pool (the section's add/remove edit it).</summary>
    private void SeedSpeakers(IReadOnlyList<string>? speakers)
    {
        SpeakersList.Items.Clear();
        if (speakers is not null)
        {
            foreach (var name in speakers)
            {
                SpeakersList.Items.Add(name);
            }
        }

        SpeakerNameBox.Text = "";
        SpeakerRemoveButton.IsEnabled = false;
    }

    private void OnSpeakerSelected(object sender, SelectionChangedEventArgs e)
    {
        SpeakerRemoveButton.IsEnabled = SpeakersList.SelectedItem is not null;
    }

    private void OnSpeakerAdd(object sender, RoutedEventArgs e)
    {
        var name = SpeakerNameBox.Text.Trim();
        if (name.Length == 0)
        {
            return;
        }

        // a duplicate (ignoring case) is not added twice
        var existing = SpeakersList.Items.OfType<string>()
            .FirstOrDefault(s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            SpeakersList.Items.Add(name);
        }

        SpeakerNameBox.Text = "";
    }

    private void OnSpeakerRemove(object sender, RoutedEventArgs e)
    {
        if (SpeakersList.SelectedItem is not null)
        {
            SpeakersList.Items.Remove(SpeakersList.SelectedItem);
        }
    }

    private void OnNew(object sender, RoutedEventArgs e)
    {
        var name = $"Profile {_profiles.Count + 1}";
        while (_profiles.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            name = $"{name} copy";
        }

        _selected = new Profile(name);
        _profiles.Add(_selected);
        RefreshList();
        // re-applying the item source resets the ListView's selection (the
        // programmatic select does not stick), so the panel is seeded from
        // _selected - the source of truth - instead of the list's selection
        ProfileList.SelectedIndex = _profiles.Count - 1;
        SeedPanel(_selected);
    }

    private void RefreshList()
    {
        ProfileList.ItemsSource = null;
        ProfileList.ItemsSource = _profiles;
        ProfileList.SelectedItem = _selected is not null && _profiles.Contains(_selected) ? _selected : null;
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            return;
        }

        var index = _profiles.IndexOf(_selected);
        _profiles.Remove(_selected);
        _selected = null;
        RefreshList();
        if (_profiles.Count > 0)
        {
            ProfileList.SelectedIndex = Math.Min(index, _profiles.Count - 1);
        }
    }

    // "Save profile": validates the edit panel, persists the list and raises
    // ProfilesSaved (the host updates the pages below; the settings stay open)
    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            return;
        }

        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            ShowError("the name must not be empty");
            return;
        }

        if (_profiles.Any(p => !ReferenceEquals(p, _selected)
            && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowError($"a profile named \"{name}\" already exists");
            return;
        }

        var dictionary = DictionaryBox.Text.Trim();
        var summaryPrompt = SummaryPromptBox.Text.Trim();
        // the pool of speaker names (the suggestions of the naming dialog)
        var speakers = SpeakersList.Items.Count > 0
            ? SpeakersList.Items.OfType<string>().ToList()
            : null;
        var profile = new Profile(
            name,
            (LanguageBox.SelectedItem as Language)?.Code ?? "auto",
            (RecordingTypeBox.SelectedItem as WhisperPrompt.RecordingType)?.Value ?? "general",
            dictionary.Length == 0 ? null : dictionary,
            AttributionSwitch.IsOn,
            speakers,
            EnhanceSwitch.IsOn,
            SpellingSwitch.IsOn,
            VadSwitch.IsOn,
            VadThresholdBox.Value,
            (int)VadMinSpeechBox.Value,
            (int)VadMinSilenceBox.Value,
            (int)VadSpeechPadBox.Value,
            VadOverlapBox.Value,
            summaryPrompt,
            // an empty box is "let pyannote guess" (no count), not 0
            double.IsNaN(SpeakerCountBox.Value) ? null : (int)SpeakerCountBox.Value);

        var index = _profiles.IndexOf(_selected);
        var renamedFrom = _selected.Name; // the recordings reference their profile by name
        _profiles[index] = profile;
        _selected = profile;

        // a rename re-points every recording's saved reference in the same write
        AppState.SaveProfiles(_profiles, _baseDir, renamedFrom, profile.Name);
        ErrorText.Visibility = Visibility.Collapsed;
        RefreshList();
        // after the refresh: it re-selects the profile, which reseeds the panel
        // (and clears the confirmation)
        SavedText.Text = $"Saved \"{profile.Name}\".";

        _hub.OnProfilesSaved(new SavedProfiles(
            _profiles,
            renamedFrom == profile.Name ? null : renamedFrom,
            renamedFrom == profile.Name ? null : profile.Name));
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
