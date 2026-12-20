using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sonolocal.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Sonolocal.App;

/// <summary>
/// One recording of the naming dialog: its speakers (label, speaking time and
/// sample lines), the audio used to hear those lines, the name options each
/// name box offers (the profile's pool plus the names the recording already
/// has), and the names saved so far (pre-filled into the boxes).
/// </summary>
public sealed record SpeakerNamesSection(
    string RecordingId,
    IReadOnlyList<Diarization.SpeakerProfile> Profiles,
    IReadOnlyDictionary<string, string> CurrentNames,
    IReadOnlyList<string> Options,
    string? AudioPath = null);

/// <summary>
/// The speaker naming dialog: per recording and per speaker the default label,
/// the total speaking time and up to three of the speaker's lines (so the user
/// can recognize who is who). Every sample has a Listen/Stop button for exactly
/// that audio range. Each speaker has a name box: the dropdown offers the
/// pool of speaker names (the profile's suggestions plus the names the
/// recording already has), and a new name can be typed as well. Saving raises
/// <see cref="NamesSaved"/> with the non-blank names, keyed by the raw
/// diarization speaker id.
/// </summary>
public sealed partial class SpeakerNamesDialog : ContentDialog, IDisposable
{
    private sealed record SpeakerBox(string RecordingId, string SpeakerId, ComboBox Box);
    private sealed record AudioOutput(MMDevice Device)
    {
        public override string ToString() => Device.FriendlyName;
    }

    private readonly ComboBox _outputBox = new()
    {
        MinWidth = 190,
        MaxWidth = 260,
    };

    private static double _lastVolume = 0.5;

    private readonly ComboBox _deviceScope = new()
    {
        Items =
        {
            new ComboBoxItem { Content = "Standard device" },
            new ComboBoxItem { Content = "All available devices" },
        },
        SelectedIndex = 0,
    };

    private readonly List<SpeakerBox> _boxes = [];
    private readonly TextBlock _playbackStatus = new()
    {
        FontSize = 12,
        Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 43, 28)),
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
    };

    private readonly DispatcherTimer _clipTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(200),
    };

    private readonly Slider _volumeSlider = new()
    {
        Minimum = 0,
        Maximum = 100,
        Value = _lastVolume * 100.0,
        SmallChange = 1,
        Width = 100,
    };
    private readonly TextBlock _volumeLabel = new() { FontSize = 12, Opacity = 0.75 };
    private readonly Slider _clipProgress = new();
    private readonly TextBlock _clipPosition = new()
    {
        MinWidth = 100,
        FontFamily = new("Cascadia Mono"),
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly StackPanel _playbackPanel = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 10,
        Visibility = Visibility.Visible,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Button _pauseButton = PlaybackButton("Pause", Symbol.Pause, isEnabled: false);
    private bool _isPaused;
    private bool _isSeeking;

    private WasapiOut? _waveOut;
    private WaveStream? _reader;
    private string? _clipFile;
    private Button? _playingButton;
    private double _clipStart;
    private double _clipEnd;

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

                var samples = profile.Samples
                    ?? profile.SampleLines.Select(text => new Diarization.SpeakerSample(text, 0, double.MaxValue)).ToList();
                foreach (var sample in samples)
                {
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var listen = PlaybackButton("Listen", Symbol.Play, section.AudioPath is not null);
                    listen.Tag = (section.AudioPath, sample);
                    ToolTipService.SetToolTip(listen, section.AudioPath is null ? "No audio file available" : "Listen to this sentence");
                    AutomationProperties.SetName(listen, "Listen to: " + sample.Text);
                    listen.Click += OnListen;
                    row.Children.Add(listen);
                    var text = new TextBlock
                    {
                        Text = "- " + sample.Text,
                        FontSize = 12,
                        Opacity = 0.75,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetColumn(text, 2);
                    row.Children.Add(text);
                    speakerPanel.Children.Add(row);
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

        _deviceScope.SelectionChanged += (_, _) => RefreshDeviceChoices();
        RefreshDeviceChoices();
        PlaybackSidePanel.Children.Add(_deviceScope);
        PlaybackSidePanel.Children.Add(_outputBox);
        PlaybackSidePanel.Children.Add(_volumeLabel);
        UpdateVolumeLabel();
        PlaybackSidePanel.Children.Add(_volumeSlider);
        PlaybackSidePanel.Children.Add(new TextBlock { Text = "Progress", FontSize = 12, Opacity = 0.75 });
        PlaybackSidePanel.Children.Add(_clipProgress);
        PlaybackSidePanel.Children.Add(_clipPosition);
        PlaybackSidePanel.Children.Add(_pauseButton);
        PlaybackSidePanel.Children.Add(_playbackPanel);
        ToolTipService.SetToolTip(_outputBox, "Audio output device (choose your Bluetooth headset here)");
        AutomationProperties.SetName(_outputBox, "Audio output device");
        AutomationProperties.SetName(_deviceScope, "Device selection mode");
        AutomationProperties.SetName(_clipProgress, "Playback position");
        _outputBox.SelectionChanged += OnOutputChanged;
        _pauseButton.Click += (_, _) => TogglePause();
        _clipProgress.PointerPressed += (_, _) =>
        {
            _isSeeking = true;
            _clipTimer.Stop();
        };
        _clipProgress.PointerReleased += (_, _) =>
        {
            if (_reader is not null)
            {
                _reader.CurrentTime = TimeSpan.FromSeconds(_clipProgress.Value);
                _clipPosition.Text = $"{FormatPlaybackTime(_clipProgress.Value)} / {FormatPlaybackTime(_clipEnd)}";
            }

            _isSeeking = false;
            if (!_isPaused)
            {
                _clipTimer.Start();
            }
        };
        _volumeSlider.ValueChanged += (_, args) =>
        {
            UpdateVolumeLabel();
            _lastVolume = args.NewValue / 100.0;
            if (_waveOut is not null)
            {
                _waveOut.Volume = (float)(_volumeSlider.Value / 100.0);
            }
        };
        ToolTipService.SetToolTip(_volumeSlider, "Playback volume");
        AutomationProperties.SetName(_volumeSlider, "Playback volume");
        SectionsPanel.Children.Add(_playbackStatus);
        _clipTimer.Tick += OnClipTimerTick;
        Closed += (_, _) => StopPlayback();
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

    public void Dispose() => StopPlayback();

    private void RefreshDeviceChoices()
    {
        using var endpoints = new MMDeviceEnumerator();
        var active = endpoints.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Select(d => new AudioOutput(d))
            .ToList();
        var devices = _deviceScope.SelectedIndex == 0
            ? new List<AudioOutput>
            {
                new(endpoints.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)),
            }
            : active;
        _outputBox.ItemsSource = devices;
        if (devices.Count > 0)
        {
            _outputBox.SelectedItem = devices[0];
        }
    }

    /// <summary>
    /// A button of the playback panel showing a glyph and its text. The text
    /// is the button's UI Automation name too: an icon plus a text block
    /// give a button no name of their own.
    /// </summary>
    private static Button PlaybackButton(string text, Symbol symbol, bool isEnabled = true)
    {
        var button = new Button { Content = PlaybackContent(text, symbol), IsEnabled = isEnabled };
        AutomationProperties.SetName(button, text);
        return button;
    }

    /// <summary>Changes the glyph and the text of a playback button, and with them its UI Automation name.</summary>
    private static void SetPlaybackContent(Button button, string text, Symbol symbol)
    {
        button.Content = PlaybackContent(text, symbol);
        AutomationProperties.SetName(button, text);
    }

    /// <summary>The glyph and the text of a playback button.</summary>
    private static StackPanel PlaybackContent(string text, Symbol symbol) =>
        new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Children =
            {
                new SymbolIcon(symbol),
                new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
            },
        };

    private async void OnListen(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var (audioPath, sample) = ((string? Path, Diarization.SpeakerSample Sample))button.Tag;
        if (button == _playingButton)
        {
            TogglePause();
            return;
        }

        if (audioPath is null)
        {
            return;
        }

        StopPlayback();
        _playbackStatus.Visibility = Visibility.Collapsed;
        try
        {
            _clipStart = sample.Start;
            _clipEnd = sample.End;
            _clipProgress.Minimum = _clipStart;
            _clipProgress.Maximum = _clipEnd;
            _clipProgress.Value = _clipStart;
            _clipPosition.Text = $"Opening ... / {FormatPlaybackTime(_clipEnd)}";
            _isPaused = false;
            _pauseButton.IsEnabled = true;
            _playingButton = button;
            SetPlaybackContent(_playingButton, "Pause", Symbol.Pause);
            var setup = await new FfmpegToolchain(AppPaths.BaseDir).EnsureAsync();
            if (!setup.Ok)
            {
                throw new ProcessingException("ffmpeg is required for playback", setup.Detail);
            }

            _clipFile = Path.Combine(AppPaths.BuildArea, "clips", $"{Guid.NewGuid():N}.wav");
            _clipFile = await Task.Run(() => Ffmpeg.ExtractClip(
                FfmpegToolchain.FindInstalled(AppPaths.BaseDir)!,
                audioPath,
                _clipFile,
                sample.Start,
                sample.End,
                SystemDetector.DefaultRunner,
                _ => { }));
            _reader = new WaveFileReader(_clipFile);
            _reader.CurrentTime = TimeSpan.Zero;
            StartOutput();
        }
        catch (Exception exc)
        {
            PlaybackFailed(exc.Message);
        }
    }

    private void StartOutput()
    {
        StopDevice();
        if (_reader is null)
        {
            return;
        }

        var output = (_outputBox.SelectedItem as AudioOutput)?.Device;
        if (output is null)
        {
            using var endpoints = new MMDeviceEnumerator();
            output = endpoints.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }

        var player = new WasapiOut(output, AudioClientShareMode.Shared, false, 100);
        _waveOut = player;
        player.Volume = (float)(_volumeSlider.Value / 100.0);
        player.PlaybackStopped += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(player, _waveOut))
            {
                StopPlayback();
            }
        });
        player.Init(_reader);
        if (!_isPaused)
        {
            player.Play();
            _clipTimer.Start();
        }
    }

    private void OnOutputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_reader is not null)
        {
            StartOutput();
        }
    }

    private void TogglePause()
    {
        if (_waveOut is null || _reader is null || _playingButton is null)
        {
            return;
        }

        _isPaused = !_isPaused;
        if (_isPaused)
        {
            _waveOut.Stop();
            _clipTimer.Stop();
        }
        else
        {
            _waveOut.Play();
            _clipTimer.Start();
        }

        SetPlaybackContent(_playingButton, _isPaused ? "Resume" : "Pause", _isPaused ? Symbol.Play : Symbol.Pause);
        SetPlaybackContent(_pauseButton, _isPaused ? "Resume" : "Pause", _isPaused ? Symbol.Play : Symbol.Pause);
    }

    private void StopDevice()
    {
        _clipTimer.Stop();
        if (_waveOut is not null)
        {
            try
            {
                _waveOut.Stop();
                _waveOut.Dispose();
            }
            catch (Exception)
            {
                // Closing the dialog or switching devices still has to work.
            }
        }

        _waveOut = null;
    }

    private void PlaybackFailed(string detail)
    {
        StopPlayback();
        _playbackStatus.Text = "Could not play the audio: " + detail;
        _playbackStatus.Visibility = Visibility.Visible;
    }

    private void StopPlayback()
    {
        StopDevice();
        _reader?.Dispose();
        _reader = null;
        _isPaused = false;
        _isSeeking = false;
        _pauseButton.IsEnabled = false;
        SetPlaybackContent(_pauseButton, "Pause", Symbol.Pause);
        if (_clipFile is not null)
        {
            Provisioner.TryDelete(_clipFile);
            _clipFile = null;
        }

        if (_playingButton is not null)
        {
            SetPlaybackContent(_playingButton, "Listen", Symbol.Play);
        }

        _playingButton = null;
    }

    private void UpdateVolumeLabel() =>
        _volumeLabel.Text = $"Volume ({_volumeSlider.Value:0}%)";

    private void OnClipTimerTick(object? sender, object e)
    {
        if (_reader is null || _isSeeking)
        {
            return;
        }

        var position = _reader.CurrentTime.TotalSeconds;
        _clipProgress.Value = Math.Clamp(position, _clipProgress.Minimum, _clipProgress.Maximum);
        _clipPosition.Text = $"{FormatPlaybackTime(position)} / {FormatPlaybackTime(_clipEnd)}";
        if (position >= _clipEnd)
        {
            StopPlayback();
        }
    }

    private static string FormatPlaybackTime(double seconds) =>
        TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(
            seconds >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss", System.Globalization.CultureInfo.InvariantCulture);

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
