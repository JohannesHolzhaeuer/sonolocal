using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App;

/// <summary>
/// The profile management: named settings bundles (whisper/llama model,
/// language, recording type, dictionary, speaker attribution, speaker
/// names in diarization order, and the tri-state audio enhancement).
/// Saving persists the list to <c>plaud.json</c> and raises
/// <see cref="ProfilesSaved"/> with the new list. The in-memory list is
/// the single source of truth while the dialog is open.
/// </summary>
public sealed partial class ProfilesDialog : ContentDialog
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

    private readonly string _baseDir;
    private readonly List<Profile> _profiles;
    private Profile? _selected;

    /// <summary>Raised on save with the saved list.</summary>
    public event EventHandler<IReadOnlyList<Profile>>? ProfilesSaved;

    public ProfilesDialog(IReadOnlyList<Profile> profiles, string baseDir)
    {
        InitializeComponent();
        _baseDir = baseDir;
        _profiles = [.. profiles];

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

        LanguageBox.ItemsSource = Models.Languages;
        RecordingTypeBox.ItemsSource = WhisperPrompt.Types;

        // the tri-state: null = follow the workbench's setting for the run
        EnhanceBox.Items.Add(new EnhanceChoice(null, "Follow the default"));
        EnhanceBox.Items.Add(new EnhanceChoice(true, "On (improve the audio)"));
        EnhanceBox.Items.Add(new EnhanceChoice(false, "Off (original audio)"));
        EnhanceBox.SelectedItem = EnhanceBox.Items[0];

        RefreshList();
        if (_profiles.Count > 0)
        {
            ProfileList.SelectedIndex = 0;
        }
    }

    private void RefreshList()
    {
        ProfileList.ItemsSource = null;
        ProfileList.ItemsSource = _profiles;
        ProfileList.SelectedItem = _profiles.Contains(_selected) ? _selected : null;
    }

    private void OnProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        _selected = ProfileList.SelectedItem as Profile;
        DeleteButton.IsEnabled = _selected is not null;
        if (_selected is null)
        {
            return;
        }

        ErrorText.Visibility = Visibility.Collapsed;
        NameBox.Text = _selected.Name;
        Select(WhisperBox, _selected.WhisperModel);
        Select(LlamaBox, _selected.LlamaModel);
        LanguageBox.SelectedItem = Models.Languages.FirstOrDefault(l => l.Code == _selected.Language)
            ?? Models.Languages[0];
        RecordingTypeBox.SelectedItem = WhisperPrompt.Types.FirstOrDefault(t => t.Value == _selected.RecordingType)
            ?? WhisperPrompt.Types[0];
        DictionaryBox.Text = _selected.Dictionary ?? "";
        AttributionSwitch.IsOn = _selected.SpeakerAttribution;
        SpeakersBox.Text = _selected.Speakers is null ? "" : string.Join(", ", _selected.Speakers);
        EnhanceBox.SelectedItem = EnhanceBox.Items
            .OfType<EnhanceChoice>().FirstOrDefault(i => i.Value == _selected.AudioEnhance);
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
        ProfileList.SelectedItem = _selected;
        OnProfileSelected(sender, null!);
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

    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_selected is null)
        {
            Hide();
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
        var speakersText = SpeakersBox.Text.Trim();
        var speakers = speakersText.Length == 0
            ? null
            // the i-th entry is the i-th speaker (blanks keep the position)
            : speakersText.Split(',', StringSplitOptions.TrimEntries).ToList();
        var profile = new Profile(
            name,
            (WhisperBox.SelectedItem as Choice)?.File,
            (LlamaBox.SelectedItem as Choice)?.File,
            (LanguageBox.SelectedItem as Language)?.Code ?? "auto",
            (RecordingTypeBox.SelectedItem as WhisperPrompt.RecordingType)?.Value ?? "general",
            dictionary.Length == 0 ? null : dictionary,
            AttributionSwitch.IsOn,
            speakers,
            (EnhanceBox.SelectedItem as EnhanceChoice)?.Value);

        var index = _profiles.IndexOf(_selected);
        _profiles[index] = profile;
        _selected = profile;

        var settings = PlaudState.Load(_baseDir)
            ?? new PlaudSettings(AppPaths.DefaultRecordingsDir, "ble", null, null, null);
        PlaudState.Save(settings with { Profiles = _profiles }, _baseDir);

        ProfilesSaved?.Invoke(this, _profiles);
        Hide();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
