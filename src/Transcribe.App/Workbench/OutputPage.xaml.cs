using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Transcribe.Core;

namespace Transcribe.App.Workbench;

/// <summary>
/// Step 3: the models (with estimates for the selected recordings) and the
/// optional whisper hints. The Next button ("Transcribe") starts the run.
/// </summary>
public sealed partial class OutputPage : WorkbenchPage
{
    private sealed record Choice(ModelInfo Model, string Name)
    {
        public override string ToString() => Name;
    }

    private WorkbenchContext? _context;
    private bool _loaded;
    private bool _pyannoteBusy;
    private bool _suppressFileEvents;

    public OutputPage()
    {
        InitializeComponent();
    }

    public override string Title => "Output";

    public override Task LoadAsync(WorkbenchContext context)
    {
        _context = context;
        WhisperBox.ItemsSource = Models.WhisperModels.Select(m => new Choice(m, m.Name)).ToList();
        LlamaBox.ItemsSource = Models.LlamaModels.Select(m => new Choice(m, m.Name)).ToList();
        Select(WhisperBox, context.WhisperModel);
        Select(LlamaBox, context.LlamaModel);
        LanguageBox.ItemsSource = Models.Languages;
        LanguageBox.SelectedItem = Models.Languages.FirstOrDefault(l => l.Code == context.Language)
            ?? Models.Languages[0];
        RecordingTypeBox.ItemsSource = WhisperPrompt.Types;
        RecordingTypeBox.SelectedItem = WhisperPrompt.Types.FirstOrDefault(t => t.Value == context.RecordingType)
            ?? WhisperPrompt.Types[0];
        DictionaryBox.Text = context.Dictionary ?? "";
        AudioSwitch.IsOn = context.AudioEnhance;
        SpeakerSwitch.IsOn = context.SpeakerAttribution;
        HfTokenBox.Text = context.HfToken ?? "";
        _loaded = true;
        UpdateSpeakerVisibility();
        _ = UpdatePyannoteStatusAsync();
        ShowItems();
        ShowEstimates();
        DestinationText.Text = $"Transcript and summary are written into {context.RecordingsDir} (one subdirectory per recording).";
        RaiseStateChanged();
        return Task.CompletedTask;
    }

    public override bool CanGoForward(WorkbenchContext context) => context.Items.Count > 0;

    // -- models + hints --------------------------------------------------------

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded)
        {
            return;
        }

        SaveSettings();
        ShowEstimates();
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loaded)
        {
            SaveSettings();
        }
    }

    private void OnHintChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loaded)
        {
            SaveSettings();
        }
    }

    private void OnHintTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loaded)
        {
            SaveSettings();
        }
    }

    private void OnAudioToggled(object sender, RoutedEventArgs e)
    {
        if (_loaded)
        {
            SaveSettings();
        }
    }

    private void OnSpeakerToggled(object sender, RoutedEventArgs e)
    {
        UpdateSpeakerVisibility();
        if (_loaded)
        {
            SaveSettings();
        }
    }

    private void OnHfTokenChanged(object sender, TextChangedEventArgs e)
    {
        if (_loaded)
        {
            SaveSettings();
        }
    }

    private void SaveSettings()
    {
        if (_context is not { } context)
        {
            return;
        }

        context.WhisperModel = (WhisperBox.SelectedItem as Choice)?.Model.File ?? context.WhisperModel;
        context.LlamaModel = (LlamaBox.SelectedItem as Choice)?.Model.File ?? context.LlamaModel;
        context.Language = (LanguageBox.SelectedItem as Language)?.Code ?? "auto";
        context.RecordingType = (RecordingTypeBox.SelectedItem as WhisperPrompt.RecordingType)?.Value ?? "general";
        var dictionary = DictionaryBox.Text.Trim();
        context.Dictionary = dictionary.Length == 0 ? null : dictionary;
        context.AudioEnhance = AudioSwitch.IsOn;
        context.SpeakerAttribution = SpeakerSwitch.IsOn;
        var token = HfTokenBox.Text.Trim();
        context.HfToken = token.Length == 0 ? null : token;

        var settings = PlaudState.Load(context.BaseDir)
            ?? new PlaudSettings(context.RecordingsDir, context.DeviceBackend, context.Mount, null, null);
        PlaudState.Save(settings with
        {
            WhisperModel = context.WhisperModel,
            LlamaModel = context.LlamaModel,
            WhisperRecordingType = context.RecordingType,
            WhisperDictionary = context.Dictionary,
            SpeakerAttribution = context.SpeakerAttribution,
            HfToken = context.HfToken,
            Language = context.Language,
            AudioEnhance = context.AudioEnhance,
        }, context.BaseDir);
    }

    private void UpdateSpeakerVisibility()
    {
        SpeakerPanel.Visibility = SpeakerSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task UpdatePyannoteStatusAsync()
    {
        if (_context is not { } context)
        {
            return;
        }

        var status = await Task.Run(() => new PyannoteToolchain(context.BaseDir).Check());
        if (status.Ok)
        {
            PyannoteStatus.Text = $"pyannote {status.Version} installed.";
            PyannoteSetupButton.Visibility = Visibility.Collapsed;
            PyannoteLogScroll.Visibility = Visibility.Collapsed;
            return;
        }

        PyannoteStatus.Text = "pyannote is not installed yet - it is downloaded on first use "
            + "(about 600 MB, a few minutes), or you can set it up now.";
        PyannoteSetupButton.Visibility = Visibility.Visible;
    }

    private async void OnPyannoteSetup(object sender, RoutedEventArgs e)
    {
        if (_context is null || _pyannoteBusy)
        {
            return;
        }

        _pyannoteBusy = true;
        PyannoteSetupButton.IsEnabled = false;
        PyannoteSetupButton.Content = "Setting up pyannote ...";
        PyannoteLogText.Text = "";
        PyannoteLogScroll.Visibility = Visibility.Visible;
        var baseDir = _context.BaseDir;

        try
        {
            await Task.Run(() =>
            {
                var toolchain = new PyannoteToolchain(
                    baseDir,
                    milestone: line => DispatcherQueue.TryEnqueue(() =>
                    {
                        PyannoteLogText.Text += line + Environment.NewLine;
                        PyannoteLogScroll.ScrollToVerticalOffset(double.PositiveInfinity);
                    }));
                return toolchain.EnsureAsync();
            });
            await UpdatePyannoteStatusAsync();
        }
        finally
        {
            _pyannoteBusy = false;
            PyannoteSetupButton.IsEnabled = true;
            PyannoteSetupButton.Content = "Set up pyannote (Python + models, about 600 MB)";
        }
    }

    private static void Select(ComboBox box, string? file)
    {
        var item = box.Items.OfType<Choice>().FirstOrDefault(i => i.Model.File == file);
        if (item is not null)
        {
            box.SelectedItem = item;
        }
    }

    private ModelInfo WhisperModel() =>
        (WhisperBox.SelectedItem as Choice)?.Model ?? Models.WhisperModels[0];

    private ModelInfo LlamaModel() =>
        (LlamaBox.SelectedItem as Choice)?.Model ?? Models.LlamaModels[0];

    // -- display ----------------------------------------------------------------

    private void ShowItems()
    {
        if (_context is null)
        {
            return;
        }

        // the per-file settings bind into the (mutable) items' Settings:
        // suppress the events the initial bindings fire
        _suppressFileEvents = true;
        ItemList.ItemsSource = _context.Items
            .Select(i => i with
            {
                Detail = i.Detail + (i.Imported ? "   ✓ imported" : ""),
                ProfileChoices = ProfileChoicesFor(),
            })
            .ToList();
        _suppressFileEvents = false;
    }

    private List<WorkbenchItem.ProfileChoice> ProfileChoicesFor() =>
    [
        new WorkbenchItem.ProfileChoice(null, "No profile (use the settings above)"),
        .. _context!.Profiles.Select(p => new WorkbenchItem.ProfileChoice(p.Name, p.Name)),
    ];

    // -- profiles -------------------------------------------------------------------

    private async void OnManageProfiles(object sender, RoutedEventArgs e)
    {
        if (_context is not { } context)
        {
            return;
        }

        var dialog = new ProfilesDialog(context.Profiles, context.BaseDir)
        {
            XamlRoot = XamlRoot,
        };
        dialog.ProfilesSaved += (_, profiles) =>
        {
            context.Profiles = profiles;
            ShowItems(); // the per-file profile boxes show the new list
        };
        await dialog.ShowAsync();
    }

    private void OnFileProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFileEvents || _context is not { } context)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: WorkbenchItem item })
        {
            // the binding already wrote the name into item.Settings.Profile;
            // pick the profile's values into the per-file settings (the
            // saved speaker names of the file win over the profile's)
            var profile = context.Profiles.FirstOrDefault(p => p.Name == item.Settings.Profile);
            if (profile is not null)
            {
                item.Settings.Language = profile.Language;
                if (item.Settings.Speakers is not { Count: > 0 })
                {
                    item.Settings.Speakers = profile.SpeakerNames;
                }
            }

            PlaudState.SaveFileSettings(item.Item.Id, item.Settings, context.BaseDir);
            ShowItems(); // the seeded language + the other boxes reflect the profile
        }
    }

    // -- per-file settings (language + VAD) ------------------------------------

    private void OnFileLanguageChanged(object sender, SelectionChangedEventArgs e) => PersistFileSettings(sender);

    private void OnFileVadToggled(object sender, RoutedEventArgs e) => PersistFileSettings(sender);

    private void OnFileVadValueChanged(object sender, NumberBoxValueChangedEventArgs e) => PersistFileSettings(sender);

    private void PersistFileSettings(object sender)
    {
        if (_suppressFileEvents || _context is not { } context)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: WorkbenchItem item })
        {
            // the bindings already wrote the new value into item.Settings
            PlaudState.SaveFileSettings(item.Item.Id, item.Settings, context.BaseDir);
        }
    }

    private void ShowEstimates()
    {
        if (_context is not { } context)
        {
            return;
        }

        var totalSeconds = context.Items.Count > 0
            && context.Items.All(i => i.DurationSeconds is { } d && d > 0)
            ? context.Items.Sum(i => i.DurationSeconds!.Value)
            : 0;

        SummaryText.Text = totalSeconds > 0
            ? $"{context.Items.Count} recording(s), {Models.FormatMinutes(totalSeconds / 60.0)} of audio"
            : $"{context.Items.Count} recording(s)";
        WhisperEstimate.Text = "estimated: " + Estimate(WhisperModel(), context.WhisperBackend, totalSeconds);
        LlamaEstimate.Text = "estimated: " + Estimate(LlamaModel(), context.LlamaBackend, totalSeconds);
    }

    private static string Estimate(ModelInfo model, string backend, double totalSeconds)
    {
        double? minutes = totalSeconds > 0 ? totalSeconds / 60.0 : null;
        var estimate = Models.EstimateRun(model, minutes, backend) ?? model.Estimate(backend);
        return minutes is null ? estimate : $"{estimate} for {Models.FormatMinutes(minutes.Value)} of audio";
    }
}
