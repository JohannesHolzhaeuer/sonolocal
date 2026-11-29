using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.App.Workbench;
using Transcribe.Core;

namespace Transcribe.App.Settings;

/// <summary>
/// The profile management: named settings bundles (whisper/llama model,
/// language, recording type, dictionary, the VAD settings, speaker
/// attribution, the pool of speaker names (the suggestions the naming
/// dialog offers), the tri-state audio enhancement, and the optional
/// spelling correction with its model).
/// A page in the main window (not a modal dialog): the page the user came
/// from stays alive underneath. "Save" persists the list to
/// <c>plaud.json</c> and raises <see cref="ProfilesSaved"/> with the new
/// list (the host then returns to the page below); "Back" in the nav bar
/// discards the changes. The in-memory list is the single source of truth
/// while the page is shown.
/// </summary>
public sealed partial class ProfilesPage : SettingsPage
{
    private sealed record Choice(string? File, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>One option of the tri-state audio-enhance box (null = follow the run).</summary>
    private sealed record EnhanceChoice(bool? Value, string Name)
    {
        public override string ToString() => Name;
    }

    private string _baseDir = AppPaths.BaseDir;
    private readonly List<Profile> _profiles = [];
    private Profile? _selected;

    /// <summary>Raised on save with the saved list.</summary>
    public event EventHandler<IReadOnlyList<Profile>>? ProfilesSaved;

    public ProfilesPage()
    {
        InitializeComponent();

        // the model boxes lead with "(inherit)" = the workbench's choice for the run
        WhisperBox.Items.Add(new Choice(null, "(inherit)"));
        foreach (var model in Models.WhisperModels)
        {
            WhisperBox.Items.Add(new Choice(model.File, model.Name));
        }

        LlamaBox.Items.Add(new Choice(null, "(inherit)"));
        foreach (var model in Models.LlamaModels)
        {
            LlamaBox.Items.Add(new Choice(model.File, model.Name));
        }

        // the correction model box mirrors the llama box; "(the summarization
        // model)" = whatever model summarizes the recording
        CorrectBox.Items.Add(new Choice(null, "(the summarization model)"));
        foreach (var model in Models.LlamaModels)
        {
            CorrectBox.Items.Add(new Choice(model.File, model.Name));
        }

        CorrectBox.SelectedItem = CorrectBox.Items[0];

        LanguageBox.ItemsSource = Models.Languages;
        RecordingTypeBox.ItemsSource = WhisperPrompt.Types;

        // the tri-state: null = follow the workbench's setting for the run
        EnhanceBox.Items.Add(new EnhanceChoice(null, "Follow the default"));
        EnhanceBox.Items.Add(new EnhanceChoice(true, "On (improve the audio)"));
        EnhanceBox.Items.Add(new EnhanceChoice(false, "Off (original audio)"));
        EnhanceBox.SelectedItem = EnhanceBox.Items[0];
    }

    public override string Title => "Profiles";

    /// <summary>The nav bar's action button is the save (pinned at the window's bottom).</summary>
    public override string ActionLabel => "Save";

    public override Task InvokeActionAsync()
    {
        SaveChanges();
        return Task.CompletedTask;
    }

    public override Task LoadAsync(WorkbenchContext context)
    {
        // every open starts from the saved list; "Back" discards the changes
        _baseDir = context.BaseDir;
        _profiles.Clear();
        _profiles.AddRange(context.Profiles);
        _selected = null;
        ErrorText.Visibility = Visibility.Collapsed;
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
        NameBox.Text = profile.Name;
        Select(WhisperBox, profile.WhisperModel);
        Select(LlamaBox, profile.LlamaModel);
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
        EnhanceBox.SelectedItem = EnhanceBox.Items
            .OfType<EnhanceChoice>().FirstOrDefault(i => i.Value == profile.AudioEnhance);
        SpellingSwitch.IsOn = profile.SpellingCorrection;
        Select(CorrectBox, profile.CorrectModel);
        CorrectBox.IsEnabled = profile.SpellingCorrection;
        CorrectModelPanel.Visibility = profile.SpellingCorrection ? Visibility.Visible : Visibility.Collapsed;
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

    // the correction model only applies while the switch is on; hiding it
    // keeps the panel short enough to fit the window height
    private void OnSpellingToggled(object sender, RoutedEventArgs e)
    {
        CorrectModelPanel.Visibility = SpellingSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        CorrectBox.IsEnabled = SpellingSwitch.IsOn;
    }

    // -- the speaker name pool --------------------------------------------------------

    /// <summary>Fills the name list with the profile's pool (the page's add/remove edit it).</summary>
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

    private static void Select(ComboBox box, string? file)
    {
        var item = box.Items.OfType<Choice>().FirstOrDefault(i => i.File == file);
        if (item is not null)
        {
            box.SelectedItem = item;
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
        ProfileList.SelectedItem = _profiles.Contains(_selected) ? _selected : null;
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

    // the nav bar's "Save": validates the edit panel, persists the list and
    // raises ProfilesSaved (the host returns to the page below)
    private void SaveChanges()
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
        // the pool of speaker names (the suggestions of the naming dialog)
        var speakers = SpeakersList.Items.Count > 0
            ? SpeakersList.Items.OfType<string>().ToList()
            : null;
        var profile = new Profile(
            name,
            (WhisperBox.SelectedItem as Choice)?.File,
            (LlamaBox.SelectedItem as Choice)?.File,
            (LanguageBox.SelectedItem as Language)?.Code ?? "auto",
            (RecordingTypeBox.SelectedItem as WhisperPrompt.RecordingType)?.Value ?? "general",
            dictionary.Length == 0 ? null : dictionary,
            AttributionSwitch.IsOn,
            speakers,
            (EnhanceBox.SelectedItem as EnhanceChoice)?.Value,
            SpellingSwitch.IsOn ? (CorrectBox.SelectedItem as Choice)?.File : null,
            SpellingSwitch.IsOn,
            VadSwitch.IsOn,
            VadThresholdBox.Value,
            (int)VadMinSpeechBox.Value,
            (int)VadMinSilenceBox.Value,
            (int)VadSpeechPadBox.Value,
            VadOverlapBox.Value);

        var index = _profiles.IndexOf(_selected);
        _profiles[index] = profile;
        _selected = profile;

        var settings = PlaudState.Load(_baseDir)
            ?? new PlaudSettings(AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        PlaudState.Save(settings with { Profiles = _profiles }, _baseDir);

        ProfilesSaved?.Invoke(this, _profiles);
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
