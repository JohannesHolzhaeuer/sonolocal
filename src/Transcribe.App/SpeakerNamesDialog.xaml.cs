using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Transcribe.Core;

namespace Transcribe.App;

/// <summary>
/// One recording of the naming dialog: its speakers (label, speaking time and
/// sample lines), the name options each name box offers (the profile's pool
/// plus the names the recording already has), and the names saved so far
/// (pre-filled into the boxes).
/// </summary>
public sealed record SpeakerNamesSection(
    string RecordingId,
    IReadOnlyList<Diarization.SpeakerProfile> Profiles,
    IReadOnlyDictionary<string, string> CurrentNames,
    IReadOnlyList<string> Options);

/// <summary>
/// The speaker naming dialog: per recording and per speaker the default label,
/// the total speaking time and up to three of the speaker's lines (so the user
/// can recognize who is who), each with a name box: the dropdown offers the
/// pool of speaker names (the profile's suggestions plus the names the
/// recording already has), and a new name can be typed as well. Saving raises
/// <see cref="NamesSaved"/> with the non-blank names, keyed by the raw
/// diarization speaker id.
/// </summary>
public sealed partial class SpeakerNamesDialog : ContentDialog
{
    private sealed record SpeakerBox(string RecordingId, string SpeakerId, ComboBox Box);

    private readonly List<SpeakerBox> _boxes = [];

    /// <summary>Raised on save: recording id → (speaker id → name).</summary>
    public event EventHandler<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>>? NamesSaved;

    public SpeakerNamesDialog(IReadOnlyList<SpeakerNamesSection> sections)
    {
        InitializeComponent();
        // raise the hardcoded ContentDialogMaxWidth cap (548,
        // microsoft-ui-xaml#424); the MinWidth keeps the card at its classic
        // width (the content is only ~280 wide)
        Resources["ContentDialogMaxWidth"] = 820.0;
        Resources["ContentDialogMinWidth"] = 548.0;
        foreach (var section in sections)
        {
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock
            {
                Text = section.RecordingId,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
            });

            foreach (var profile in section.Profiles)
            {
                var speakerPanel = new StackPanel { Spacing = 4 };
                speakerPanel.Children.Add(new TextBlock
                {
                    Text = $"{profile.Label} - {FormatDuration(profile.TotalSeconds)}",
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                });

                if (profile.SampleLines.Count > 0)
                {
                    speakerPanel.Children.Add(new TextBlock
                    {
                        Text = string.Join("\n", profile.SampleLines.Select(s => "- " + s)),
                        FontSize = 12,
                        Opacity = 0.75,
                        TextWrapping = TextWrapping.Wrap,
                    });
                }

                speakerPanel.Children.Add(new TextBlock
                {
                    Text = "name (pick from the list, or type a new one, e.g. Dr. Weber)",
                    FontSize = 11,
                    Opacity = 0.6,
                });

                // editable: the dropdown offers the pool (the profile's
                // suggestions + the names the recording already has), and a
                // new name can be typed instead
                var box = new ComboBox
                {
                    IsEditable = true,
                    FontSize = 13,
                    Width = 280,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                foreach (var option in section.Options)
                {
                    box.Items.Add(option);
                }

                section.CurrentNames.TryGetValue(profile.SpeakerId, out var saved);
                box.Text = saved ?? "";
                speakerPanel.Children.Add(box);

                _boxes.Add(new SpeakerBox(section.RecordingId, profile.SpeakerId, box));
                panel.Children.Add(speakerPanel);
            }

            SectionsPanel.Children.Add(panel);
        }
    }

    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var names = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var box in _boxes)
        {
            var name = box.Box.Text.Trim();
            if (name.Length == 0)
            {
                continue;
            }

            if (!names.TryGetValue(box.RecordingId, out var perRecording))
            {
                perRecording = new Dictionary<string, string>(StringComparer.Ordinal);
                names[box.RecordingId] = perRecording;
            }

            perRecording[box.SpeakerId] = name;
        }

        NamesSaved?.Invoke(this, names.ToDictionary(n => n.Key, n => (IReadOnlyDictionary<string, string>)n.Value));
        Hide();
    }

    /// <summary>A human duration: seconds, minutes, or hours + minutes.</summary>
    private static string FormatDuration(double seconds)
    {
        if (seconds < 90)
        {
            return $"{(int)Math.Round(seconds)} s";
        }

        var minutes = Math.Round(seconds / 60.0);
        if (minutes < 90)
        {
            return $"{(int)minutes} min";
        }

        return $"{(int)(minutes / 60)} h {(int)(minutes % 60):00} min";
    }
}
