using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VMax.Services;
using VMax.Views;

namespace VMax;

/// <summary>
/// VMax main studio window: Preview/Program switching with CUT/FADE, a
/// lower-third overlay, multi-input deck, audio mixer, and MP4 recording /
/// RTMP streaming through bundled ffmpeg. Rendering runs at 30 fps onto
/// WriteableBitmap monitors; capture, audio mixing and encoding all happen
/// on background threads/services.
/// </summary>
public partial class MainWindow : Window
{
    private const int MaxInputs = 12;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif" };

    private readonly AppSettings _settings;
    private readonly AudioEngine _audio = new();
    private readonly List<InputSource> _inputs = new();
    private readonly Dictionary<InputSource, InputCard> _cards = new();
    private readonly List<MixerStrip> _mixerStrips = new();
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    private readonly WriteableBitmap _pvwBitmap = new(
        VideoFormat.Width, VideoFormat.Height, 96, 96, PixelFormats.Bgra32, null);
    private readonly WriteableBitmap _pgmBitmap = new(
        VideoFormat.Width, VideoFormat.Height, 96, 96, PixelFormats.Bgra32, null);
    private readonly byte[] _pvwBuffer = new byte[VideoFormat.FrameBytes];
    private readonly byte[] _pgmBuffer = new byte[VideoFormat.FrameBytes];
    private readonly byte[] _fadeFromBuffer = new byte[VideoFormat.FrameBytes];
    private readonly byte[] _fadeToBuffer = new byte[VideoFormat.FrameBytes];
    private readonly byte[] _overlayBuffer = new byte[VideoFormat.FrameBytes];

    private InputSource? _pvw;
    private InputSource? _pgm;
    private bool _fading;
    private InputSource? _fadeFrom;
    private DateTime _fadeStartUtc;
    private int _fadeDurationMs = 500;
    private bool _overlayDirty = true;

    private FfmpegOutput? _recordOutput;
    private FfmpegOutput? _streamOutput;
    private string _lastRecordPath = "";

    private bool _initializing = true;
    private bool _inputsRestored;
    private bool _closeApproved;
    private long _lastFrameTimestamp;
    private int _framesThisSecond;
    private DateTime _fpsWindowStart = DateTime.UtcNow;
    private int _currentFps = VideoFormat.Fps;
    private TimeSpan _lastCpuTime;
    private DateTime _lastCpuStamp = DateTime.UtcNow;
    private int _thumbTick;
    private int _lastTimerSecond = -1;

    public MainWindow()
    {
        InitializeComponent();
        _settings = AppSettings.Load();

        // Apply persisted UI state.
        DurationSlider.Value = _settings.TransitionMs;
        DurationValueText.Text = $"{_settings.TransitionMs} ms";
        OverlayTitleBox.Text = _settings.OverlayTitle;
        OverlaySubtitleBox.Text = _settings.OverlaySubtitle;
        OverlayToggle.IsChecked = _settings.OverlayEnabled;
        OverlayToggle.Content = _settings.OverlayEnabled ? "Overlay On" : "Overlay Off";

        // Audio engine + mixer.
        _audio.Master.Gain = (float)_settings.MasterGain;
        _audio.Master.Muted = _settings.MasterMuted;
        _audio.Mic.Gain = (float)_settings.MicGain;
        _audio.Mic.Muted = _settings.MicMuted;
        _audio.System.Gain = (float)_settings.SystemGain;
        _audio.System.Muted = _settings.SystemMuted;
        _audio.Video.Gain = (float)_settings.VideoGain;
        _audio.Video.Muted = _settings.VideoMuted;
        BuildMixerStrip(_audio.Master, isMaster: true);
        BuildMixerStrip(_audio.Mic, isMaster: false);
        BuildMixerStrip(_audio.System, isMaster: false);
        BuildMixerStrip(_audio.Video, isMaster: false);
        _audio.Start();
        AudioStatusText.Text =
            $"Mic: {(_audio.MicAvailable ? "ready" : "not found")} · " +
            $"System audio: {(_audio.SystemAvailable ? "ready" : "not found")} · " +
            "Video audio plays while a video is on Program.";

        PvwImage.Source = _pvwBitmap;
        PgmImage.Source = _pgmBitmap;

        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveSettings();
        };

        _lastCpuTime = Process.GetCurrentProcess().TotalProcessorTime;
        _initializing = false;
        Loaded += OnLoaded;
        CompositionTarget.Rendering += OnRendering;
        SetStatus("Ready. Add inputs, preview with 1–6, cut with Space.");
    }

    // ================= Startup / input restore =================

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var saved = _settings.Inputs.ToList();
        var restored = new List<InputSource>();
        var failures = new List<string>();

        await Task.Run(() =>
        {
            foreach (var item in saved)
            {
                try
                {
                    var input = CreateFromSaved(item);
                    if (input != null)
                        restored.Add(input);
                    else
                        failures.Add(item.Name);
                }
                catch
                {
                    failures.Add(item.Name);
                }
            }
            if (restored.Count == 0)
            {
                // First run (or nothing could be restored): start with the
                // primary screen so Program shows a picture immediately.
                try
                {
                    var monitors = MonitorEnumerator.GetMonitors();
                    var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
                    restored.Add(new ScreenInput(primary));
                }
                catch
                {
                    // No inputs: monitors show NO SIGNAL until the user adds one.
                }
            }
        });

        foreach (var input in restored)
            AddInput(input, save: false);

        if (_inputs.Count > 0)
        {
            _pgm = _inputs[Math.Clamp(_settings.PgmIndex, 0, _inputs.Count - 1)];
            _pvw = _inputs[Math.Clamp(_settings.PvwIndex, 0, _inputs.Count - 1)];
        }
        _inputsRestored = true;
        UpdateTallyAndNames();
        SyncVideoAudio();
        if (failures.Count > 0)
            SetStatus($"Could not restore: {string.Join(", ", failures)}. Other inputs are ready.");
        else if (saved.Count > 0)
            SetStatus("Inputs restored from your last session.");
    }

    private static InputSource? CreateFromSaved(SavedInput item)
    {
        if (!Enum.TryParse<InputKind>(item.Kind, out var kind))
            return null;
        switch (kind)
        {
            case InputKind.Camera:
                return new CameraInput(item.CameraIndex, item.Name);
            case InputKind.VideoFile:
                return File.Exists(item.Path)
                    ? new VideoFileInput(item.Path, item.Loop, item.Name)
                    : null;
            case InputKind.Image:
                return File.Exists(item.Path)
                    ? new ImageInput(item.Path, item.Name)
                    : null;
            case InputKind.Screen:
                var monitors = MonitorEnumerator.GetMonitors();
                var monitor = monitors.FirstOrDefault(m => m.Index == item.MonitorIndex)
                              ?? monitors.FirstOrDefault(m => m.IsPrimary)
                              ?? monitors[0];
                return new ScreenInput(monitor, item.Name);
            default:
                return null;
        }
    }

    // ================= Input deck =================

    private sealed class InputCard
    {
        public required Border Root;
        public required WriteableBitmap ThumbBitmap;
        public required byte[] ThumbBuffer;
        public required TextBlock TypeText;
        public required Button PvwButton;
        public required Button PgmButton;
        public Button? PlayPauseButton;
    }

    private sealed class MixerStrip
    {
        public required MixerChannel Channel;
        public required VuMeter Vu;
    }

    private bool AddInput(InputSource input, bool save = true)
    {
        if (_inputs.Count >= MaxInputs)
        {
            input.Dispose();
            SetStatus($"Maximum of {MaxInputs} inputs reached. Remove one first.");
            return false;
        }

        _inputs.Add(input);
        if (input is VideoFileInput video)
        {
            video.Looped += OnVideoLooped;
            video.Ended += OnVideoEnded;
        }

        var card = BuildInputCard(input);
        _cards[input] = card;
        InputsPanel.Children.Add(card.Root);

        _pgm ??= input;
        if (_pvw == null && !ReferenceEquals(_pgm, input))
            _pvw = input;
        _pvw ??= input;

        UpdateTallyAndNames();
        if (save)
            SaveSettingsSoon();
        return true;
    }

    private InputCard BuildInputCard(InputSource input)
    {
        var thumbBitmap = new WriteableBitmap(
            VideoFormat.ThumbWidth, VideoFormat.ThumbHeight, 96, 96, PixelFormats.Bgra32, null);
        var thumbBuffer = new byte[VideoFormat.ThumbBytes];

        var thumbBorder = new Border
        {
            Background = Brushes.Black,
            BorderBrush = (Brush)FindResource("StudioBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = new Image { Source = thumbBitmap, Stretch = Stretch.Fill, Height = 99 },
        };

        var nameText = new TextBlock
        {
            Text = input.Name,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 6, 0, 0),
            ToolTip = input.Name,
        };
        var typeText = new TextBlock
        {
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("MutedTextBrush"),
        };

        var pvwButton = new Button
        {
            Content = "PVW",
            Style = (Style)FindResource("SmallButton"),
            Margin = new Thickness(0, 6, 6, 0),
            ToolTip = "Send to Preview",
        };
        pvwButton.Click += (_, _) => SelectPreview(input);

        var pgmButton = new Button
        {
            Content = "PGM",
            Style = (Style)FindResource("SmallButton"),
            Margin = new Thickness(0, 6, 6, 0),
            ToolTip = "Cut straight to Program",
        };
        pgmButton.Click += (_, _) => CutDirectToProgram(input);

        var removeButton = new Button
        {
            Content = "✕",
            Style = (Style)FindResource("SmallButton"),
            Margin = new Thickness(0, 6, 0, 0),
            ToolTip = "Remove input",
        };
        removeButton.Click += (_, _) => RemoveInput(input);

        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal };
        buttonRow.Children.Add(pvwButton);
        buttonRow.Children.Add(pgmButton);
        buttonRow.Children.Add(removeButton);

        var stack = new StackPanel();
        stack.Children.Add(thumbBorder);
        stack.Children.Add(nameText);
        stack.Children.Add(typeText);
        stack.Children.Add(buttonRow);

        Button? playPauseButton = null;
        if (input is VideoFileInput video)
        {
            playPauseButton = new Button
            {
                Content = video.IsPlaying ? "Pause" : "Play",
                Style = (Style)FindResource("SmallButton"),
                Margin = new Thickness(0, 6, 6, 0),
                ToolTip = "Play / pause this video",
            };
            var capturedButton = playPauseButton;
            playPauseButton.Click += (_, _) =>
            {
                video.SetPlaying(!video.IsPlaying);
                capturedButton.Content = video.IsPlaying ? "Pause" : "Play";
                if (ReferenceEquals(_pgm, video))
                    _audio.VideoFeeder.SetPaused(!video.IsPlaying);
                SetStatus(video.IsPlaying ? $"Playing {video.Name}." : $"Paused {video.Name}.");
            };

            var loopToggle = new ToggleButton
            {
                Content = "Loop",
                Style = (Style)FindResource("CardToggle"),
                IsChecked = video.Loop,
                Margin = new Thickness(0, 6, 0, 0),
                ToolTip = "Loop this video",
            };
            loopToggle.Checked += (_, _) => { video.Loop = true; SaveSettingsSoon(); };
            loopToggle.Unchecked += (_, _) => { video.Loop = false; SaveSettingsSoon(); };

            var videoRow = new StackPanel { Orientation = Orientation.Horizontal };
            videoRow.Children.Add(playPauseButton);
            videoRow.Children.Add(loopToggle);
            stack.Children.Add(videoRow);
        }

        var root = new Border
        {
            Width = 196,
            Margin = new Thickness(0, 0, 10, 10),
            Padding = new Thickness(8),
            Background = (Brush)FindResource("PanelAltBrush"),
            BorderBrush = (Brush)FindResource("StudioBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = stack,
            ToolTip = "Double-click to send to Preview",
        };
        root.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
                SelectPreview(input);
        };

        return new InputCard
        {
            Root = root,
            ThumbBitmap = thumbBitmap,
            ThumbBuffer = thumbBuffer,
            TypeText = typeText,
            PvwButton = pvwButton,
            PgmButton = pgmButton,
            PlayPauseButton = playPauseButton,
        };
    }

    private void RemoveInput(InputSource input)
    {
        if (!_inputs.Remove(input))
            return;
        if (_cards.Remove(input, out var card))
            InputsPanel.Children.Remove(card.Root);
        if (input is VideoFileInput video)
        {
            video.Looped -= OnVideoLooped;
            video.Ended -= OnVideoEnded;
        }

        if (_fading && (ReferenceEquals(_fadeFrom, input) || ReferenceEquals(_pvw, input)))
            _fading = false;
        if (ReferenceEquals(_pgm, input))
            _pgm = _inputs.FirstOrDefault();
        if (ReferenceEquals(_pvw, input))
            _pvw = _inputs.FirstOrDefault(i => !ReferenceEquals(i, _pgm)) ?? _inputs.FirstOrDefault();

        input.Dispose();
        UpdateTallyAndNames();
        SyncVideoAudio();
        SaveSettingsSoon();
        SetStatus($"Removed {input.Name}.");
    }

    private async Task CreateAndAddInputAsync(Func<InputSource> factory, string description)
    {
        SetStatus($"Adding {description}…");
        try
        {
            var input = await Task.Run(factory);
            if (AddInput(input))
                SetStatus($"Added {input.Name}. Double-click its card or press PVW to preview it.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not add {description}.");
            MessageBox.Show(this, ex.Message, "VMax — Add Input",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void AddInputButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AddInputDialog { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        switch (dialog.SelectedKind)
        {
            case InputKind.Camera:
                int cameraIndex = dialog.CameraIndex;
                await CreateAndAddInputAsync(
                    () => new CameraInput(cameraIndex), $"Camera {cameraIndex + 1}");
                break;
            case InputKind.VideoFile:
                string videoPath = dialog.FilePath;
                bool loop = dialog.Loop;
                await CreateAndAddInputAsync(
                    () => new VideoFileInput(videoPath, loop), Path.GetFileName(videoPath));
                break;
            case InputKind.Screen:
                var monitor = dialog.SelectedMonitor!;
                await CreateAndAddInputAsync(
                    () => new ScreenInput(monitor), monitor.DisplayName);
                break;
            case InputKind.Image:
                string imagePath = dialog.FilePath;
                await CreateAndAddInputAsync(
                    () => new ImageInput(imagePath), Path.GetFileName(imagePath));
                break;
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        var files = (string[])e.Data.GetData(DataFormats.FileDrop);
        foreach (var file in files)
        {
            var ext = Path.GetExtension(file);
            if (VideoExtensions.Contains(ext))
                await CreateAndAddInputAsync(() => new VideoFileInput(file), Path.GetFileName(file));
            else if (ImageExtensions.Contains(ext))
                await CreateAndAddInputAsync(() => new ImageInput(file), Path.GetFileName(file));
            else
                SetStatus($"Unsupported file type: {Path.GetFileName(file)}");
        }
    }

    // ================= Switching =================

    private void SelectPreview(InputSource input)
    {
        _pvw = input;
        UpdateTallyAndNames();
        SaveSettingsSoon();
    }

    private void CutDirectToProgram(InputSource input)
    {
        if (ReferenceEquals(_pgm, input))
            return;
        _fading = false;
        var old = _pgm;
        _pgm = input;
        if (old != null)
            _pvw = old;
        if (input is VideoFileInput video)
        {
            video.Restart();
            UpdatePlayPauseButton(video);
        }
        UpdateTallyAndNames();
        SyncVideoAudio(input is VideoFileInput ? 0 : null);
        SaveSettingsSoon();
        SetStatus($"Program: {input.Name}.");
    }

    private void CutButton_Click(object sender, RoutedEventArgs e) => DoCut();

    private void DoCut()
    {
        if (_pvw == null || ReferenceEquals(_pvw, _pgm))
            return;
        _fading = false;
        (_pgm, _pvw) = (_pvw, _pgm);
        if (_pgm is VideoFileInput video)
        {
            video.Restart();
            UpdatePlayPauseButton(video);
        }
        UpdateTallyAndNames();
        SyncVideoAudio(_pgm is VideoFileInput ? 0 : null);
        SaveSettingsSoon();
        SetStatus($"Cut to {_pgm?.Name}.");
    }

    private void FadeButton_Click(object sender, RoutedEventArgs e) => DoFade();

    private void DoFade()
    {
        if (_pvw == null || ReferenceEquals(_pvw, _pgm) || _fading)
            return;
        _fadeFrom = _pgm;
        _fadeDurationMs = (int)DurationSlider.Value;
        _fadeStartUtc = DateTime.UtcNow;
        _fading = true;
        if (_pvw is VideoFileInput video)
        {
            video.Restart();
            UpdatePlayPauseButton(video);
        }
        SyncVideoAudio(_pvw is VideoFileInput ? 0 : null);
        SetStatus($"Fading to {_pvw.Name} ({_fadeDurationMs} ms)…");
    }

    private void CompleteFade()
    {
        _fading = false;
        (_pgm, _pvw) = (_pvw, _fadeFrom);
        _fadeFrom = null;
        UpdateTallyAndNames();
        SaveSettingsSoon();
        SetStatus($"Program: {_pgm?.Name}.");
    }

    private void SwapButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pvw == null || ReferenceEquals(_pvw, _pgm))
            return;
        _fading = false;
        (_pgm, _pvw) = (_pvw, _pgm);
        UpdateTallyAndNames();
        SyncVideoAudio();
        SaveSettingsSoon();
        SetStatus($"Swapped monitors. Program: {_pgm?.Name}.");
    }

    private void UpdatePlayPauseButton(VideoFileInput video)
    {
        if (_cards.TryGetValue(video, out var card) && card.PlayPauseButton != null)
            card.PlayPauseButton.Content = video.IsPlaying ? "Pause" : "Play";
    }

    private void UpdateTallyAndNames()
    {
        PvwSourceName.Text = _pvw?.Name ?? "No input";
        PgmSourceName.Text = _pgm?.Name ?? "No input";
        for (int i = 0; i < _inputs.Count; i++)
        {
            var input = _inputs[i];
            if (!_cards.TryGetValue(input, out var card))
                continue;
            card.TypeText.Text = $"#{i + 1} · {input.TypeLabel}";
            bool isPgm = ReferenceEquals(input, _pgm);
            bool isPvw = ReferenceEquals(input, _pvw);
            card.Root.BorderBrush = isPgm
                ? (Brush)FindResource("ProgramBrush")
                : isPvw
                    ? (Brush)FindResource("PreviewBrush")
                    : (Brush)FindResource("StudioBorderBrush");
            card.Root.BorderThickness = new Thickness(isPgm || isPvw ? 2 : 1);
            card.PvwButton.Background = isPvw
                ? (Brush)FindResource("PreviewBrush")
                : (Brush)FindResource("PanelAltBrush");
            card.PvwButton.Foreground = isPvw
                ? Brushes.White
                : (Brush)FindResource("TextBrush");
            card.PgmButton.Background = isPgm
                ? (Brush)FindResource("ProgramBrush")
                : (Brush)FindResource("PanelAltBrush");
            card.PgmButton.Foreground = isPgm
                ? Brushes.White
                : (Brush)FindResource("TextBrush");
        }
    }

    // ================= Video-file audio =================

    /// <summary>
    /// Point the VIDEO mixer channel at the video on Program (or the fade
    /// target). Pass startSeconds = 0 right after a restart, otherwise the
    /// feeder seeks to the video's current position.
    /// </summary>
    private void SyncVideoAudio(double? startSeconds = null)
    {
        var target = _fading ? _pvw : _pgm;
        if (target is VideoFileInput video)
        {
            bool started = _audio.VideoFeeder.Start(
                video.FilePath, startSeconds ?? video.PositionSeconds);
            _audio.VideoFeeder.SetPaused(!video.IsPlaying);
            if (!started)
                SetStatus("Video audio unavailable: ffmpeg.exe not found next to VMax.exe.");
        }
        else
        {
            _audio.VideoFeeder.Stop();
        }
    }

    private void OnVideoLooped(VideoFileInput video)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_pgm, video) && !_fading)
                SyncVideoAudio(0);
        });
    }

    private void OnVideoEnded(VideoFileInput video)
    {
        Dispatcher.BeginInvoke(() =>
        {
            UpdatePlayPauseButton(video);
            if (ReferenceEquals(_pgm, video))
            {
                _audio.VideoFeeder.Stop();
                SetStatus($"Video ended: {video.Name}. Press Play on its card to replay.");
            }
        });
    }

    // ================= Mixer =================

    private void BuildMixerStrip(MixerChannel channel, bool isMaster)
    {
        var vu = new VuMeter
        {
            Orientation = Orientation.Vertical,
            Width = 18,
            Height = 132,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var fader = new Slider
        {
            Style = (Style)FindResource("StudioSlider"),
            Orientation = Orientation.Vertical,
            Minimum = 0,
            Maximum = 1.5,
            Value = channel.Gain,
            Height = 132,
            HorizontalAlignment = HorizontalAlignment.Center,
            ToolTip = $"{channel.Name} level",
        };
        var dbText = new TextBlock
        {
            Style = (Style)FindResource("MonoText"),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 6),
            Text = FormatDb(channel.Gain),
        };
        fader.ValueChanged += (_, e) =>
        {
            channel.Gain = (float)e.NewValue;
            dbText.Text = FormatDb(channel.Gain);
            SaveSettingsSoon();
        };

        var muteToggle = new ToggleButton
        {
            Content = "MUTE",
            Style = (Style)FindResource("MuteToggle"),
            IsChecked = channel.Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            ToolTip = $"Mute {channel.Name}",
        };
        muteToggle.Checked += (_, _) => { channel.Muted = true; SaveSettingsSoon(); };
        muteToggle.Unchecked += (_, _) => { channel.Muted = false; SaveSettingsSoon(); };

        var faderGrid = new Grid();
        faderGrid.ColumnDefinitions.Add(new ColumnDefinition());
        faderGrid.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(vu, 0);
        Grid.SetColumn(fader, 1);
        faderGrid.Children.Add(vu);
        faderGrid.Children.Add(fader);

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = channel.Name,
            Style = (Style)FindResource("MicroLabel"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 8),
        });
        stack.Children.Add(faderGrid);
        stack.Children.Add(dbText);
        stack.Children.Add(muteToggle);

        var strip = new Border
        {
            Width = 100,
            Margin = new Thickness(4, 0, 4, 0),
            Padding = new Thickness(8),
            Background = (Brush)FindResource("PanelAltBrush"),
            BorderBrush = isMaster
                ? (Brush)FindResource("AmberBrush")
                : (Brush)FindResource("StudioBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = stack,
        };
        MixerPanel.Children.Add(strip);
        _mixerStrips.Add(new MixerStrip { Channel = channel, Vu = vu });
    }

    private static string FormatDb(float gain) =>
        gain <= 0.001f ? "-inf dB" : $"{20 * Math.Log10(gain):0.0} dB";

    // ================= Overlay 1 (lower-third) =================

    private void OverlayToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool on = OverlayToggle.IsChecked == true;
        OverlayToggle.Content = on ? "Overlay On" : "Overlay Off";
        _overlayDirty = true;
        if (!_initializing)
        {
            SaveSettingsSoon();
            SetStatus(on ? "Lower-third overlay is ON Program." : "Lower-third overlay off.");
        }
    }

    private void OverlayText_TextChanged(object sender, TextChangedEventArgs e)
    {
        _overlayDirty = true;
        if (!_initializing)
            SaveSettingsSoon();
    }

    private void RenderOverlay()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var barRect = new Rect(56, 548, 800, 104);
            var barBrush = new SolidColorBrush(Color.FromArgb(235, 0x14, 0x18, 0x21));
            var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(0x23, 0x29, 0x38)), 1);
            dc.DrawRoundedRectangle(barBrush, borderPen, barRect, 8, 8);
            dc.DrawRectangle(
                new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
                null, new Rect(56, 548, 8, 104));

            var title = string.IsNullOrWhiteSpace(OverlayTitleBox.Text)
                ? " " : OverlayTitleBox.Text;
            var subtitle = string.IsNullOrWhiteSpace(OverlaySubtitleBox.Text)
                ? " " : OverlaySubtitleBox.Text;

            var titleText = new FormattedText(
                title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                    FontWeights.Bold, FontStretches.Normal),
                36, Brushes.White, 1.0)
            {
                MaxTextWidth = 740,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            dc.DrawText(titleText, new Point(88, 562));

            var subtitleText = new FormattedText(
                subtitle, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                    FontWeights.Normal, FontStretches.Normal),
                20, new SolidColorBrush(Color.FromRgb(0xC7, 0xCE, 0xDD)), 1.0)
            {
                MaxTextWidth = 740,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            dc.DrawText(subtitleText, new Point(88, 610));
        }

        var bitmap = new RenderTargetBitmap(
            VideoFormat.Width, VideoFormat.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.CopyPixels(_overlayBuffer, VideoFormat.Width * 4, 0);
        _overlayDirty = false;
    }

    /// <summary>Alpha-composite the pre-rendered (premultiplied) lower-third over Program.</summary>
    private void CompositeOverlay(byte[] frame)
    {
        const int startRow = 540;
        Parallel.For(startRow, VideoFormat.Height, row =>
        {
            int rowOffset = row * VideoFormat.Width * 4;
            for (int x = 0; x < VideoFormat.Width; x++)
            {
                int i = rowOffset + x * 4;
                int alpha = _overlayBuffer[i + 3];
                if (alpha == 0)
                    continue;
                if (alpha == 255)
                {
                    frame[i] = _overlayBuffer[i];
                    frame[i + 1] = _overlayBuffer[i + 1];
                    frame[i + 2] = _overlayBuffer[i + 2];
                }
                else
                {
                    int inv = 255 - alpha;
                    frame[i] = (byte)(_overlayBuffer[i] + frame[i] * inv / 255);
                    frame[i + 1] = (byte)(_overlayBuffer[i + 1] + frame[i + 1] * inv / 255);
                    frame[i + 2] = (byte)(_overlayBuffer[i + 2] + frame[i + 2] * inv / 255);
                }
                frame[i + 3] = 255;
            }
        });
    }

    private static void BlendFrames(byte[] from, byte[] to, byte[] dest, double alpha)
    {
        int a = (int)Math.Round(Math.Clamp(alpha, 0, 1) * 256);
        int inv = 256 - a;
        Parallel.For(0, VideoFormat.Height, row =>
        {
            int rowOffset = row * VideoFormat.Width * 4;
            for (int i = rowOffset; i < rowOffset + VideoFormat.Width * 4; i++)
                dest[i] = (byte)((from[i] * inv + to[i] * a) >> 8);
        });
    }

    /// <summary>Convert a BGRA frame to I420 (YUV 4:2:0, BT.601 limited) for ffmpeg.</summary>
    private static byte[] ConvertToI420(byte[] bgra)
    {
        int w = VideoFormat.Width;
        int h = VideoFormat.Height;
        var yuv = new byte[w * h * 3 / 2];
        int uOffset = w * h;
        int vOffset = uOffset + w * h / 4;

        Parallel.For(0, h, row =>
        {
            int srcRow = row * w * 4;
            int dstRow = row * w;
            for (int x = 0; x < w; x++)
            {
                int i = srcRow + x * 4;
                int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                yuv[dstRow + x] = (byte)Math.Clamp(
                    ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16, 0, 255);
            }
        });

        Parallel.For(0, h / 2, row =>
        {
            for (int x = 0; x < w / 2; x++)
            {
                int rSum = 0, gSum = 0, bSum = 0;
                for (int dy = 0; dy < 2; dy++)
                {
                    int srcRow = (row * 2 + dy) * w * 4;
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int i = srcRow + (x * 2 + dx) * 4;
                        bSum += bgra[i];
                        gSum += bgra[i + 1];
                        rSum += bgra[i + 2];
                    }
                }
                int r = rSum / 4, g = gSum / 4, b = bSum / 4;
                int dst = row * (w / 2) + x;
                yuv[uOffset + dst] = (byte)Math.Clamp(
                    ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128, 0, 255);
                yuv[vOffset + dst] = (byte)Math.Clamp(
                    ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128, 0, 255);
            }
        });

        return yuv;
    }

    // ================= Render loop (30 fps) =================

    private void OnRendering(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double elapsedMs = (now - _lastFrameTimestamp) * 1000.0 / Stopwatch.Frequency;
        if (_lastFrameTimestamp != 0 && elapsedMs < 32)
            return;
        _lastFrameTimestamp = now;

        // Preview monitor.
        if (_pvw != null)
            _pvw.CopyFrameTo(_pvwBuffer);
        else
            Array.Clear(_pvwBuffer, 0, _pvwBuffer.Length);
        _pvwBitmap.WritePixels(
            new Int32Rect(0, 0, VideoFormat.Width, VideoFormat.Height),
            _pvwBuffer, VideoFormat.Width * 4, 0);
        PvwNoSignal.Visibility = _pvw == null || !_pvw.HasFrame
            ? Visibility.Visible : Visibility.Collapsed;

        // Program monitor (with fade + overlay compositing).
        if (_fading && _fadeFrom != null && _pvw != null)
        {
            double progress = (DateTime.UtcNow - _fadeStartUtc).TotalMilliseconds / _fadeDurationMs;
            if (progress >= 1)
            {
                CompleteFade();
                ComposeProgramFrame();
            }
            else
            {
                _fadeFrom.CopyFrameTo(_fadeFromBuffer);
                _pvw.CopyFrameTo(_fadeToBuffer);
                double smooth = progress * progress * (3 - 2 * progress);
                BlendFrames(_fadeFromBuffer, _fadeToBuffer, _pgmBuffer, smooth);
                ApplyOverlayIfEnabled();
            }
        }
        else
        {
            ComposeProgramFrame();
        }
        _pgmBitmap.WritePixels(
            new Int32Rect(0, 0, VideoFormat.Width, VideoFormat.Height),
            _pgmBuffer, VideoFormat.Width * 4, 0);
        PgmNoSignal.Visibility = _pgm == null || !_pgm.HasFrame
            ? Visibility.Visible : Visibility.Collapsed;

        // Feed active outputs.
        if ((_recordOutput?.IsRunning ?? false) || (_streamOutput?.IsRunning ?? false))
        {
            var i420 = ConvertToI420(_pgmBuffer);
            _recordOutput?.EnqueueVideo(i420);
            _streamOutput?.EnqueueVideo(i420);
        }

        // Meters.
        PgmVuL.Level = _audio.MasterPeakL;
        PgmVuR.Level = _audio.MasterPeakR;
        foreach (var strip in _mixerStrips)
            strip.Vu.Level = strip.Channel.Peak;

        // Input thumbnails at ~6 fps.
        if (++_thumbTick >= 5)
        {
            _thumbTick = 0;
            foreach (var (input, card) in _cards)
            {
                input.CopyThumbnailTo(card.ThumbBuffer);
                card.ThumbBitmap.WritePixels(
                    new Int32Rect(0, 0, VideoFormat.ThumbWidth, VideoFormat.ThumbHeight),
                    card.ThumbBuffer, VideoFormat.ThumbWidth * 4, 0);
            }
        }

        UpdateTimersAndTelemetry();
    }

    private void ComposeProgramFrame()
    {
        if (_pgm != null)
            _pgm.CopyFrameTo(_pgmBuffer);
        else
            Array.Clear(_pgmBuffer, 0, _pgmBuffer.Length);
        ApplyOverlayIfEnabled();
    }

    private void ApplyOverlayIfEnabled()
    {
        if (OverlayToggle.IsChecked != true)
            return;
        if (_overlayDirty)
            RenderOverlay();
        CompositeOverlay(_pgmBuffer);
    }

    private void UpdateTimersAndTelemetry()
    {
        _framesThisSecond++;
        var now = DateTime.UtcNow;
        if ((now - _fpsWindowStart).TotalSeconds >= 1)
        {
            _currentFps = _framesThisSecond;
            _framesThisSecond = 0;
            _fpsWindowStart = now;

            var cpuNow = Process.GetCurrentProcess().TotalProcessorTime;
            double elapsedMs = (now - _lastCpuStamp).TotalMilliseconds;
            double cpuPercent = elapsedMs > 0
                ? (cpuNow - _lastCpuTime).TotalMilliseconds / elapsedMs
                    / Environment.ProcessorCount * 100
                : 0;
            _lastCpuTime = cpuNow;
            _lastCpuStamp = now;
            TelemetryText.Text = $"{_currentFps} FPS · CPU {cpuPercent:0}%";
        }

        int second = now.Second;
        if (second == _lastTimerSecond)
            return;
        _lastTimerSecond = second;
        if (_recordOutput?.IsRunning ?? false)
            RecordButtonText.Text = $"Stop {FormatElapsed(_recordOutput.StartedAt)}";
        if (_streamOutput?.IsRunning ?? false)
            StreamButtonText.Text = $"LIVE {FormatElapsed(_streamOutput.StartedAt)}";
    }

    private static string FormatElapsed(DateTime startedAt)
    {
        var elapsed = DateTime.Now - startedAt;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        return $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    // ================= Record / Stream =================

    private async void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recordOutput != null)
        {
            RecordButton.IsEnabled = false;
            SetStatus("Stopping recording and finalizing the MP4…");
            var output = _recordOutput;
            _recordOutput = null;
            _audio.UnregisterOutput(output);
            await output.StopAsync();
            RecordButton.IsEnabled = true;
            UpdateOutputUi();
            SetStatus($"Recording saved: {_lastRecordPath}");
            return;
        }

        try
        {
            Directory.CreateDirectory(_settings.RecordFolder);
            _lastRecordPath = Path.Combine(_settings.RecordFolder,
                $"VMax_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
            _recordOutput = FfmpegOutput.StartRecord(_lastRecordPath);
            _recordOutput.UnexpectedExit += OnOutputUnexpectedExit;
            _audio.RegisterOutput(_recordOutput);
            UpdateOutputUi();
            SetStatus($"Recording to {_lastRecordPath}");
        }
        catch (Exception ex)
        {
            _recordOutput = null;
            MessageBox.Show(this, ex.Message, "VMax — Record",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void StreamButton_Click(object sender, RoutedEventArgs e)
    {
        if (_streamOutput != null)
        {
            StreamButton.IsEnabled = false;
            SetStatus("Stopping the stream…");
            var output = _streamOutput;
            _streamOutput = null;
            _audio.UnregisterOutput(output);
            await output.StopAsync();
            StreamButton.IsEnabled = true;
            UpdateOutputUi();
            SetStatus("Stream stopped.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.RtmpUrl) ||
            string.IsNullOrWhiteSpace(_settings.RtmpKey))
        {
            SetStatus("Add your RTMP server URL and stream key first.");
            OpenSettings();
            if (string.IsNullOrWhiteSpace(_settings.RtmpUrl) ||
                string.IsNullOrWhiteSpace(_settings.RtmpKey))
                return;
        }

        try
        {
            _streamOutput = FfmpegOutput.StartStream(
                _settings.RtmpUrl, _settings.RtmpKey, _settings.BitrateKbps);
            _streamOutput.UnexpectedExit += OnOutputUnexpectedExit;
            _audio.RegisterOutput(_streamOutput);
            UpdateOutputUi();
            SetStatus($"Live to {_streamOutput.Description} at {_settings.BitrateKbps} kbps.");
        }
        catch (Exception ex)
        {
            _streamOutput = null;
            MessageBox.Show(this, ex.Message, "VMax — Stream",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnOutputUnexpectedExit(FfmpegOutput output, string details)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _audio.UnregisterOutput(output);
            if (ReferenceEquals(_recordOutput, output))
                _recordOutput = null;
            if (ReferenceEquals(_streamOutput, output))
                _streamOutput = null;
            UpdateOutputUi();
            var label = output.Kind == OutputKind.Record ? "Recording" : "Stream";
            SetStatus($"{label} stopped unexpectedly. See the ffmpeg log in %APPDATA%\\VMax.");
            MessageBox.Show(this,
                $"{label} stopped unexpectedly.\n\n{details}\n\n" +
                "Full log: %APPDATA%\\VMax\\ffmpeg-" +
                (output.Kind == OutputKind.Record ? "record" : "stream") + ".log",
                "VMax", MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    }

    private void UpdateOutputUi()
    {
        bool recording = _recordOutput?.IsRunning ?? false;
        bool streaming = _streamOutput?.IsRunning ?? false;

        RecordButtonText.Text = recording ? "Stop 00:00:00" : "Record";
        RecordButton.Background = recording
            ? (Brush)FindResource("AmberBrush")
            : (Brush)FindResource("PanelAltBrush");
        RecordButton.Foreground = recording
            ? new SolidColorBrush(Color.FromRgb(0x1A, 0x12, 0x05))
            : (Brush)FindResource("TextBrush");
        RecordDot.Fill = recording
            ? (Brush)FindResource("ProgramBrush")
            : (Brush)FindResource("AmberBrush");

        StreamButtonText.Text = streaming ? "LIVE 00:00:00" : "Go Live";
        StreamButton.Background = streaming
            ? (Brush)FindResource("ProgramBrush")
            : (Brush)FindResource("PanelAltBrush");
        StreamButton.Foreground = streaming
            ? Brushes.White
            : (Brush)FindResource("TextBrush");
        LiveBadge.Visibility = streaming ? Visibility.Visible : Visibility.Collapsed;

        var parts = new List<string>();
        if (recording)
            parts.Add($"REC {_recordOutput!.Description}");
        if (streaming)
            parts.Add($"LIVE {_streamOutput!.Description} · {_settings.BitrateKbps} kbps");
        OutputInfoText.Text = string.Join("   ", parts);

        PowerManagement.PreventSleep(recording || streaming);
    }

    // ================= Settings / misc UI =================

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings()
    {
        var dialog = new SettingsWindow(_settings) { Owner = this };
        if (dialog.ShowDialog() == true)
            SetStatus("Settings saved.");
    }

    private void DurationSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        DurationValueText.Text = $"{(int)e.NewValue} ms";
        if (!_initializing)
            SaveSettingsSoon();
    }

    private void SetStatus(string message) => StatusText.Text = message;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Never steal keys while the user is typing.
        if (e.OriginalSource is TextBoxBase or PasswordBox)
            return;

        switch (e.Key)
        {
            case Key.Space:
                DoCut();
                e.Handled = true;
                break;
            case Key.Enter:
                DoFade();
                e.Handled = true;
                break;
            case Key.F1:
                OverlayToggle.IsChecked = OverlayToggle.IsChecked != true;
                e.Handled = true;
                break;
            default:
                int index = e.Key switch
                {
                    Key.D1 or Key.NumPad1 => 0,
                    Key.D2 or Key.NumPad2 => 1,
                    Key.D3 or Key.NumPad3 => 2,
                    Key.D4 or Key.NumPad4 => 3,
                    Key.D5 or Key.NumPad5 => 4,
                    Key.D6 or Key.NumPad6 => 5,
                    _ => -1,
                };
                if (index >= 0 && index < _inputs.Count)
                {
                    SelectPreview(_inputs[index]);
                    e.Handled = true;
                }
                break;
        }
    }

    // ================= Persistence / shutdown =================

    private void SaveSettingsSoon()
    {
        if (_initializing)
            return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveSettings()
    {
        _settings.OverlayTitle = OverlayTitleBox.Text;
        _settings.OverlaySubtitle = OverlaySubtitleBox.Text;
        _settings.OverlayEnabled = OverlayToggle.IsChecked == true;
        _settings.TransitionMs = (int)DurationSlider.Value;
        _settings.MasterGain = _audio.Master.Gain;
        _settings.MasterMuted = _audio.Master.Muted;
        _settings.MicGain = _audio.Mic.Gain;
        _settings.MicMuted = _audio.Mic.Muted;
        _settings.SystemGain = _audio.System.Gain;
        _settings.SystemMuted = _audio.System.Muted;
        _settings.VideoGain = _audio.Video.Gain;
        _settings.VideoMuted = _audio.Video.Muted;
        if (_inputsRestored)
        {
            _settings.Inputs = _inputs.Select(i => i.ToSavedInput()).ToList();
            _settings.PgmIndex = _pgm != null ? _inputs.IndexOf(_pgm) : 0;
            _settings.PvwIndex = _pvw != null ? _inputs.IndexOf(_pvw) : 0;
        }
        _settings.Save();
    }

    private async void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_closeApproved)
            return;

        bool outputActive = (_recordOutput?.IsRunning ?? false) ||
                            (_streamOutput?.IsRunning ?? false);
        if (outputActive)
        {
            var result = MessageBox.Show(this,
                "Recording and/or streaming is active. Stop output and exit VMax?",
                "VMax", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        e.Cancel = true;
        CompositionTarget.Rendering -= OnRendering;
        SaveSettings();
        SetStatus("Shutting down…");

        if (_recordOutput != null)
        {
            _audio.UnregisterOutput(_recordOutput);
            await _recordOutput.StopAsync();
            _recordOutput = null;
        }
        if (_streamOutput != null)
        {
            _audio.UnregisterOutput(_streamOutput);
            await _streamOutput.StopAsync();
            _streamOutput = null;
        }
        PowerManagement.PreventSleep(false);
        _audio.Dispose();
        foreach (var input in _inputs.ToList())
            input.Dispose();
        _inputs.Clear();

        _closeApproved = true;
        Close();
    }
}
