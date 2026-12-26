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
/// VMax main studio window (v0.2): Preview/Program switching with
/// Cut/Fade/Slide/Stinger, multi-input deck (camera, video, screen, image,
/// browser, slides, window, network), per-input chroma key/virtual set/LUT,
/// graphics (lower-third styles, ticker, title card, clock), audio mixer
/// with DSP/BGM/ducking, record + dual RTMP stream + UDP clean feed,
/// LAN remote control and TCP tally. Rendering runs at 30 fps onto
/// WriteableBitmap monitors; capture/audio/encoding run on background
/// threads/services. The Studio window hosts the deeper controls.
/// </summary>
public partial class MainWindow : Window
{
    private const int MaxInputs = 12;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif" };

    private enum TransitionKind { None, Fade, Slide, Stinger }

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
    private readonly byte[] _fromBuffer = new byte[VideoFormat.FrameBytes];
    private readonly byte[] _toBuffer = new byte[VideoFormat.FrameBytes];

    // Graphics overlays (premultiplied BGRA, rendered on demand)
    private readonly byte[] _overlayBuffer = new byte[VideoFormat.FrameBytes];
    private readonly byte[] _titleCardBuffer = new byte[VideoFormat.FrameBytes];
    private readonly byte[] _clockBuffer = new byte[VideoFormat.FrameBytes];
    private readonly byte[] _stingerBuffer = new byte[VideoFormat.FrameBytes];
    private byte[] _tickerStrip = Array.Empty<byte>();
    private int _tickerStripWidth;
    private int _tickerStripHeight;
    private bool _overlayDirty = true;
    private bool _titleCardDirty = true;
    private bool _tickerDirty = true;
    private bool _stingerDirty = true;
    private int _clockRenderedSecond = -1;
    private double _titleAlpha;
    private readonly Stopwatch _tickerClock = Stopwatch.StartNew();

    private InputSource? _pvw;
    private InputSource? _pgm;
    private bool _transitioning;
    private TransitionKind _transitionKind = TransitionKind.None;
    private InputSource? _transitionFrom;
    private DateTime _transitionStartUtc;
    private int _transitionMs = 500;
    private bool _stingerSwapped;

    private FfmpegOutput? _recordOutput;
    private FfmpegOutput? _streamOutput;
    private FfmpegOutput? _stream2Output;
    private FfmpegOutput? _udpOutput;
    private string _lastRecordPath = "";
    private CleanFeedWindow? _cleanFeed;
    private StudioWindow? _studio;

    private RemoteControlServer? _remote;
    private TallyServer? _tally;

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

    // ---- Internal surface used by StudioWindow ----
    internal AppSettings Settings => _settings;
    internal AudioEngine Audio => _audio;
    internal IReadOnlyList<InputSource> Inputs => _inputs;
    internal InputSource? PreviewInput => _pvw;
    internal InputSource? ProgramInput => _pgm;
    internal bool IsRecording => _recordOutput?.IsRunning ?? false;
    internal bool IsStreaming => _streamOutput?.IsRunning ?? false;
    internal bool IsStreaming2 => _stream2Output?.IsRunning ?? false;
    internal bool IsUdpActive => _udpOutput?.IsRunning ?? false;
    internal bool RemoteRunning => _remote?.IsRunning ?? false;
    internal string RemoteUrl => _remote?.Url ?? "";
    internal bool TallyRunning => _tally?.IsRunning ?? false;
    internal int TallyClients => _tally?.ClientCount ?? 0;
    internal void SetStatusInternal(string message) => SetStatus(message);
    internal void SaveSettingsSoonInternal() => SaveSettingsSoon();
    internal void MarkGraphicsDirty()
    {
        _overlayDirty = true;
        _titleCardDirty = true;
        _tickerDirty = true;
        _clockRenderedSecond = -1;
    }

    internal string LowerThirdTitle
    {
        get => OverlayTitleBox.Text;
        set => OverlayTitleBox.Text = value;
    }
    internal string LowerThirdSubtitle
    {
        get => OverlaySubtitleBox.Text;
        set => OverlaySubtitleBox.Text = value;
    }
    internal bool LowerThirdOn
    {
        get => OverlayToggle.IsChecked == true;
        set => OverlayToggle.IsChecked = value;
    }
    internal bool TickerOn
    {
        get => _settings.TickerEnabled;
        set { _settings.TickerEnabled = value; _tickerDirty = true; _tickerClock.Restart(); SaveSettingsSoon(); }
    }
    internal bool TitleCardOn
    {
        get => _settings.TitleCardEnabled;
        set { _settings.TitleCardEnabled = value; _titleCardDirty = true; SaveSettingsSoon(); }
    }
    internal bool ClockOn
    {
        get => _settings.ClockEnabled;
        set { _settings.ClockEnabled = value; _clockRenderedSecond = -1; SaveSettingsSoon(); }
    }

    public MainWindow()
    {
        InitializeComponent();
        _settings = AppSettings.Load();
        FormatBadgeText.Text = $"{VideoFormat.Width}×{VideoFormat.Height} · 30";

        // Hidden browser host sits off-screen left at program-format size.
        BrowserHost.Width = VideoFormat.Width;
        BrowserHost.Height = VideoFormat.Height;
        BrowserHost.Margin = new Thickness(-(VideoFormat.Width + 100), 0, 0, 0);

        DurationSlider.Value = _settings.TransitionMs;
        DurationValueText.Text = $"{_settings.TransitionMs} ms";
        OverlayTitleBox.Text = _settings.OverlayTitle;
        OverlaySubtitleBox.Text = _settings.OverlaySubtitle;
        OverlayToggle.IsChecked = _settings.OverlayEnabled;
        OverlayToggle.Content = _settings.OverlayEnabled ? "Overlay On" : "Overlay Off";

        // Audio engine + mixer (6 strips incl. BGM and MOBILE).
        _audio.Master.Gain = (float)_settings.MasterGain;
        _audio.Master.Muted = _settings.MasterMuted;
        _audio.Mic.Gain = (float)_settings.MicGain;
        _audio.Mic.Muted = _settings.MicMuted;
        _audio.System.Gain = (float)_settings.SystemGain;
        _audio.System.Muted = _settings.SystemMuted;
        _audio.Video.Gain = (float)_settings.VideoGain;
        _audio.Video.Muted = _settings.VideoMuted;
        _audio.Bgm.Gain = (float)_settings.BgmGain;
        _audio.Bgm.Muted = _settings.BgmMuted;
        _audio.Mobile.Gain = (float)_settings.MobileGain;
        _audio.Mobile.Muted = _settings.MobileMuted;
        _audio.BgmLoop = _settings.BgmLoop;
        ApplyDspSettings(_audio.MicDsp, _settings.MicEqGains, _settings.MicEqEnabled,
            _settings.MicCompEnabled, _settings.MicCompThresholdDb, _settings.MicCompRatio,
            _settings.MicCompAttackMs, _settings.MicCompReleaseMs, _settings.MicCompMakeupDb);
        ApplyDspSettings(_audio.MasterDsp, _settings.MasterEqGains, _settings.MasterEqEnabled,
            _settings.MasterCompEnabled, _settings.MasterCompThresholdDb, _settings.MasterCompRatio,
            _settings.MasterCompAttackMs, _settings.MasterCompReleaseMs, _settings.MasterCompMakeupDb);
        _audio.DuckingEnabled = _settings.DuckingEnabled;
        _audio.DuckAmountDb = _settings.DuckAmountDb;

        BuildMixerStrip(_audio.Master, isMaster: true);
        BuildMixerStrip(_audio.Mic, isMaster: false);
        BuildMixerStrip(_audio.System, isMaster: false);
        BuildMixerStrip(_audio.Video, isMaster: false);
        BuildMixerStrip(_audio.Bgm, isMaster: false);
        BuildMixerStrip(_audio.Mobile, isMaster: false);
        _audio.Start(_settings.MicDeviceId, _settings.MonitorDeviceId);
        if (_settings.MonitorEnabled)
            _audio.SetMonitorEnabled(true);
        UpdateAudioStatus();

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
        SetStatus("Ready. Add inputs, preview with 1–6, cut with Space, Studio for graphics/DSP/remote.");
    }

    private static void ApplyDspSettings(ChannelDsp dsp, double[] eqGains, bool eqEnabled,
        bool compEnabled, double threshold, double ratio, double attack, double release, double makeup)
    {
        dsp.Eq.Enabled = eqEnabled;
        dsp.Eq.SetAllGains(eqGains);
        dsp.Compressor.Enabled = compEnabled;
        dsp.Compressor.ThresholdDb = threshold;
        dsp.Compressor.Ratio = ratio;
        dsp.Compressor.AttackMs = attack;
        dsp.Compressor.ReleaseMs = release;
        dsp.Compressor.MakeupDb = makeup;
    }

    private void UpdateAudioStatus()
    {
        AudioStatusText.Text =
            $"Mic: {(_audio.MicAvailable ? "ready" : "not found")} · " +
            $"System: {(_audio.SystemAvailable ? "ready" : "not found")} · " +
            "DSP, BGM, ducking & devices in Studio → Audio.";
    }

    // ================= Startup / input restore =================

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var saved = _settings.Inputs.ToList();
        var restored = new List<InputSource>();
        var browserItems = new List<SavedInput>();
        var failures = new List<string>();

        await Task.Run(() =>
        {
            foreach (var item in saved)
            {
                if (item.Kind == nameof(InputKind.Browser))
                {
                    browserItems.Add(item); // WebView2 must be created on the UI thread
                    continue;
                }
                try
                {
                    var input = CreateFromSaved(item);
                    if (input != null)
                    {
                        input.ApplySavedEffects(item);
                        restored.Add(input);
                    }
                    else
                    {
                        failures.Add(item.Name);
                    }
                }
                catch
                {
                    failures.Add(item.Name);
                }
            }
            if (restored.Count == 0 && browserItems.Count == 0)
            {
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
        foreach (var item in browserItems)
        {
            try
            {
                var browser = new BrowserInput(item.Url, item.Name);
                browser.ApplySavedEffects(item);
                AddInput(browser, save: false);
            }
            catch
            {
                failures.Add(item.Name);
            }
        }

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

        if (_settings.RemoteEnabled)
            SetRemoteEnabled(true, quiet: true);
        if (_settings.TallyEnabled)
            SetTallyEnabled(true, quiet: true);
        if (_settings.CheckUpdatesOnStartup)
            _ = CheckForUpdatesAsync(manual: false);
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
            case InputKind.Slides:
                return Directory.Exists(item.Path) || File.Exists(item.Path)
                    ? new SlidesInput(item.Path, item.SlideIntervalSeconds, item.Name)
                    : null;
            case InputKind.Window:
                var window = WindowEnumerator.FindByTitle(item.WindowTitle);
                return window != null ? new WindowInput(window, item.Name) : null;
            case InputKind.Network:
                return string.IsNullOrWhiteSpace(item.Url)
                    ? null
                    : new NetworkInput(item.Url, item.Name);
            case InputKind.Mobile:
                // PIN is restored so the same phone can reconnect as-is.
                return new MobileInput(item.Name, item.Pin);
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
        public required TextBlock InfoText;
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
        if (input is MobileInput mobile)
            mobile.AudioChannel = _audio.Mobile;
        if (input is BrowserInput browser)
        {
            BrowserHost.Children.Add(browser.Control);
            browser.ErrorOccurred += message => Dispatcher.BeginInvoke(() =>
                MessageBox.Show(this, message, "VMax — Browser Input",
                    MessageBoxButton.OK, MessageBoxImage.Warning));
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

    private Button CardButton(string content, string tooltip, Action onClick)
    {
        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("SmallButton"),
            Margin = new Thickness(0, 6, 5, 0),
            ToolTip = tooltip,
        };
        button.Click += (_, _) => onClick();
        return button;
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
        var infoText = new TextBlock
        {
            FontSize = 10,
            Foreground = (Brush)FindResource("MutedTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var pvwButton = CardButton("PVW", "Send to Preview", () => SelectPreview(input));
        var pgmButton = CardButton("PGM", "Cut straight to Program", () => CutDirectToProgram(input));
        var fxButton = CardButton("FX", "Chroma key / virtual set / LUT for this input",
            () => OpenStudio(StudioTab.VirtualSet, input));
        var removeButton = CardButton("✕", "Remove input", () => RemoveInput(input));
        removeButton.Margin = new Thickness(0, 6, 0, 0);

        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal };
        buttonRow.Children.Add(pvwButton);
        buttonRow.Children.Add(pgmButton);
        buttonRow.Children.Add(fxButton);
        buttonRow.Children.Add(removeButton);

        var stack = new StackPanel();
        stack.Children.Add(thumbBorder);
        stack.Children.Add(nameText);
        stack.Children.Add(typeText);
        stack.Children.Add(infoText);
        stack.Children.Add(buttonRow);

        Button? playPauseButton = null;
        if (input is VideoFileInput video)
        {
            playPauseButton = CardButton(video.IsPlaying ? "Pause" : "Play",
                "Play / pause this video", () => { });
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
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(playPauseButton);
            row.Children.Add(loopToggle);
            stack.Children.Add(row);
        }
        else if (input is SlidesInput slides)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(CardButton("◀ Prev", "Previous slide", slides.Previous));
            row.Children.Add(CardButton("Next ▶", "Next slide", slides.Next));
            stack.Children.Add(row);
            infoText.Text = $"Slide {slides.CurrentSlide}/{slides.SlideCount}";
        }
        else if (input is BrowserInput browser)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(CardButton("Reload", "Reload the page", browser.Reload));
            row.Children.Add(CardButton("URL…", "Change the page URL", () =>
            {
                var dialog = new TextPromptDialog("Browser Input", "WEB PAGE URL", browser.Url)
                { Owner = this };
                if (dialog.ShowDialog() == true && dialog.Value.Length > 0)
                {
                    browser.Navigate(dialog.Value);
                    nameText.Text = browser.Name;
                    SaveSettingsSoon();
                    SetStatus($"Browser navigating to {browser.Url}");
                }
            }));
            stack.Children.Add(row);
            infoText.Text = browser.Url;
        }
        else if (input is NetworkInput network)
        {
            infoText.Text = network.Status;
        }
        else if (input is MobileInput mobile)
        {
            // Two lines: connection state, then PIN + PC address for pairing.
            infoText.TextWrapping = TextWrapping.Wrap;
            infoText.Text = mobile.StatusText;
            infoText.ToolTip = mobile.StatusText;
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
            InfoText = infoText,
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

        if (_transitioning && (ReferenceEquals(_transitionFrom, input) || ReferenceEquals(_pvw, input)))
            _transitioning = false;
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
            case InputKind.Browser:
                try
                {
                    var browser = new BrowserInput(dialog.Url); // UI thread
                    if (AddInput(browser))
                        SetStatus($"Added browser input {browser.Name}.");
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "VMax — Browser Input",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                break;
            case InputKind.Slides:
                string slidesPath = dialog.FilePath;
                int interval = dialog.SlideIntervalSeconds;
                await CreateAndAddInputAsync(
                    () => new SlidesInput(slidesPath, interval), "slides");
                break;
            case InputKind.Window:
                var window = dialog.SelectedWindow!;
                await CreateAndAddInputAsync(
                    () => new WindowInput(window), window.Title);
                break;
            case InputKind.Network:
                string url = dialog.Url;
                await CreateAndAddInputAsync(
                    () => new NetworkInput(url), "network stream");
                break;
            case InputKind.Mobile:
                string mobileName = dialog.MobileName;
                if (mobileName.Length == 0)
                {
                    int existing = _inputs.Count(i => i is MobileInput);
                    mobileName = existing == 0
                        ? "Mobile Camera"
                        : $"Mobile Camera {existing + 1}";
                }
                await CreateAndAddInputAsync(
                    () => new MobileInput(mobileName), "mobile camera");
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
            if (Directory.Exists(file))
            {
                await CreateAndAddInputAsync(() => new SlidesInput(file), "slides folder");
                continue;
            }
            var ext = Path.GetExtension(file);
            if (VideoExtensions.Contains(ext))
                await CreateAndAddInputAsync(() => new VideoFileInput(file), Path.GetFileName(file));
            else if (ImageExtensions.Contains(ext))
                await CreateAndAddInputAsync(() => new ImageInput(file), Path.GetFileName(file));
            else if (ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase))
                await CreateAndAddInputAsync(() => new SlidesInput(file), Path.GetFileName(file));
            else
                SetStatus($"Unsupported file type: {Path.GetFileName(file)}");
        }
    }

    // ================= Switching & transitions =================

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
        _transitioning = false;
        var old = _pgm;
        _pgm = input;
        if (old != null)
            _pvw = old;
        RestartIfVideo(input);
        UpdateTallyAndNames();
        SyncVideoAudio(input is VideoFileInput ? 0 : null);
        SaveSettingsSoon();
        SetStatus($"Program: {input.Name}.");
    }

    private void RestartIfVideo(InputSource? input)
    {
        if (input is VideoFileInput video)
        {
            video.Restart();
            UpdatePlayPauseButton(video);
        }
    }

    private void CutButton_Click(object sender, RoutedEventArgs e) => DoCut();

    internal void DoCut()
    {
        if (_pvw == null || ReferenceEquals(_pvw, _pgm))
            return;
        _transitioning = false;
        (_pgm, _pvw) = (_pvw, _pgm);
        RestartIfVideo(_pgm);
        UpdateTallyAndNames();
        SyncVideoAudio(_pgm is VideoFileInput ? 0 : null);
        SaveSettingsSoon();
        SetStatus($"Cut to {_pgm?.Name}.");
    }

    private void FadeButton_Click(object sender, RoutedEventArgs e) => DoTransition(TransitionKind.Fade);
    private void SlideButton_Click(object sender, RoutedEventArgs e) => DoTransition(TransitionKind.Slide);
    private void StingerButton_Click(object sender, RoutedEventArgs e) => DoTransition(TransitionKind.Stinger);

    private void DoTransition(TransitionKind kind)
    {
        if (_pvw == null || ReferenceEquals(_pvw, _pgm) || _transitioning)
            return;
        _transitionKind = kind;
        _transitionFrom = _pgm;
        _transitionMs = (int)DurationSlider.Value;
        _transitionStartUtc = DateTime.UtcNow;
        _stingerSwapped = false;
        _transitioning = true;
        RestartIfVideo(_pvw);
        SyncVideoAudio(_pvw is VideoFileInput ? 0 : null);
        SetStatus($"{kind} transition to {_pvw.Name} ({_transitionMs} ms)…");
    }

    // Remote-friendly wrappers (kind passed as string from the web remote).
    internal void DoTransitionByName(string name) => DoTransition(name switch
    {
        "slide" => TransitionKind.Slide,
        "stinger" => TransitionKind.Stinger,
        _ => TransitionKind.Fade,
    });

    private void CompleteTransition()
    {
        _transitioning = false;
        if (_transitionKind != TransitionKind.Stinger || !_stingerSwapped)
            (_pgm, _pvw) = (_pvw, _transitionFrom);
        _transitionFrom = null;
        _transitionKind = TransitionKind.None;
        UpdateTallyAndNames();
        SaveSettingsSoon();
        SetStatus($"Program: {_pgm?.Name}.");
    }

    private void SwapButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pvw == null || ReferenceEquals(_pvw, _pgm))
            return;
        _transitioning = false;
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
        if (_tally != null)
            _tally.InputCount = _inputs.Count;
        _tally?.Broadcast(
            _pgm != null ? _inputs.IndexOf(_pgm) : -1,
            _pvw != null ? _inputs.IndexOf(_pvw) : -1);
        SyncMobileInputs();
    }

    /// <summary>
    /// Push tally state to every connected phone (sent only on change) and
    /// gate phone-microphone audio to the MOBILE channel: live only while
    /// that input is on Program — during a transition the incoming input
    /// counts, matching SyncVideoAudio. Called from UpdateTallyAndNames
    /// and SyncVideoAudio (every switching path), plus periodically from
    /// the render loop as a safety net.
    /// </summary>
    private void SyncMobileInputs()
    {
        var audioTarget = _transitioning ? _pvw : _pgm;
        foreach (var input in _inputs)
        {
            if (input is not MobileInput mobile)
                continue;
            mobile.SetTallyState(
                ReferenceEquals(mobile, _pgm) ? 2 :
                ReferenceEquals(mobile, _pvw) ? 1 : 0);
            mobile.AudioEnabled = ReferenceEquals(mobile, audioTarget);
        }
    }

    // ================= Video / network audio =================

    private void SyncVideoAudio(double? startSeconds = null)
    {
        var target = _transitioning ? _pvw : _pgm;
        if (target is VideoFileInput video)
        {
            bool started = _audio.VideoFeeder.Start(
                video.FilePath, startSeconds ?? video.PositionSeconds);
            _audio.VideoFeeder.SetPaused(!video.IsPlaying);
            if (!started)
                SetStatus("Video audio unavailable: ffmpeg.exe not found next to VMax.exe.");
        }
        else if (target is NetworkInput network)
        {
            bool started = _audio.VideoFeeder.Start(network.Url, 0);
            if (!started)
                SetStatus("Network audio unavailable: ffmpeg.exe not found next to VMax.exe.");
        }
        else
        {
            _audio.VideoFeeder.Stop();
        }
        // Transition start changes the effective Program for phone audio
        // before _pgm/_pvw swap; keep mobile tally/audio in step.
        SyncMobileInputs();
    }

    private void OnVideoLooped(VideoFileInput video)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_pgm, video) && !_transitioning)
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
            Width = 16,
            Height = 128,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var fader = new Slider
        {
            Style = (Style)FindResource("StudioSlider"),
            Orientation = Orientation.Vertical,
            Minimum = 0,
            Maximum = 1.5,
            Value = channel.Gain,
            Height = 128,
            HorizontalAlignment = HorizontalAlignment.Center,
            ToolTip = $"{channel.Name} level",
        };
        var dbText = new TextBlock
        {
            Style = (Style)FindResource("MonoText"),
            FontSize = 10,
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
            Width = 88,
            Margin = new Thickness(3, 0, 3, 0),
            Padding = new Thickness(6),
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

    // ================= Graphics (lower-third / ticker / title / clock) =================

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

    private static FormattedText MakeText(string text, double size, bool bold, Brush brush,
        double maxWidth = 0)
    {
        var formatted = new FormattedText(
            string.IsNullOrWhiteSpace(text) ? " " : text,
            CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            size, brush, 1.0);
        if (maxWidth > 0)
        {
            formatted.MaxTextWidth = maxWidth;
            formatted.MaxLineCount = 1;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
        }
        return formatted;
    }

    private void RenderToBuffer(DrawingVisual visual, byte[] buffer)
    {
        var bitmap = new RenderTargetBitmap(
            VideoFormat.Width, VideoFormat.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.CopyPixels(buffer, VideoFormat.Width * 4, 0);
    }

    /// <summary>Lower-third with 4 style presets (Classic/Minimal/Gradient/Amber).</summary>
    private void RenderOverlay()
    {
        double s = VideoFormat.Scale;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            string title = OverlayTitleBox.Text;
            string subtitle = OverlaySubtitleBox.Text;
            switch (_settings.LowerThirdStyle)
            {
                case 1: // Minimal: slim translucent bar, accent underline
                {
                    var rect = new Rect(56 * s, 596 * s, 720 * s, 76 * s);
                    dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), null, rect);
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)),
                        null, new Rect(56 * s, 668 * s, 720 * s, 4 * s));
                    dc.DrawText(MakeText(title, 30 * s, true, Brushes.White, 680 * s),
                        new Point(76 * s, 604 * s));
                    dc.DrawText(MakeText(subtitle, 17 * s, false,
                        new SolidColorBrush(Color.FromRgb(0xD5, 0xDB, 0xE8)), 680 * s),
                        new Point(76 * s, 642 * s));
                    break;
                }
                case 2: // Gradient blue broadcast bar
                {
                    var rect = new Rect(48 * s, 540 * s, 860 * s, 112 * s);
                    var gradient = new LinearGradientBrush(
                        Color.FromRgb(0x1D, 0x4E, 0xD8), Color.FromRgb(0x0B, 0x1E, 0x4B),
                        new Point(0, 0), new Point(1, 0));
                    dc.DrawRoundedRectangle(gradient, null, rect, 10 * s, 10 * s);
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
                        null, new Rect(48 * s, 540 * s, 10 * s, 112 * s));
                    dc.DrawText(MakeText(title, 38 * s, true, Brushes.White, 790 * s),
                        new Point(82 * s, 556 * s));
                    dc.DrawText(MakeText(subtitle, 21 * s, false,
                        new SolidColorBrush(Color.FromRgb(0xBF, 0xDB, 0xFE)), 790 * s),
                        new Point(82 * s, 608 * s));
                    break;
                }
                case 3: // Amber bar, dark text
                {
                    var rect = new Rect(56 * s, 548 * s, 800 * s, 104 * s);
                    dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(242, 0xF5, 0x9E, 0x0B)),
                        null, rect, 8 * s, 8 * s);
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1A, 0x12, 0x05)),
                        null, new Rect(56 * s, 548 * s, 8 * s, 104 * s));
                    dc.DrawText(MakeText(title, 36 * s, true,
                        new SolidColorBrush(Color.FromRgb(0x1A, 0x12, 0x05)), 740 * s),
                        new Point(88 * s, 562 * s));
                    dc.DrawText(MakeText(subtitle, 20 * s, false,
                        new SolidColorBrush(Color.FromRgb(0x44, 0x2E, 0x05)), 740 * s),
                        new Point(88 * s, 610 * s));
                    break;
                }
                default: // 0 Classic obsidian + red accent
                {
                    var rect = new Rect(56 * s, 548 * s, 800 * s, 104 * s);
                    dc.DrawRoundedRectangle(
                        new SolidColorBrush(Color.FromArgb(235, 0x14, 0x18, 0x21)),
                        new Pen(new SolidColorBrush(Color.FromRgb(0x23, 0x29, 0x38)), 1),
                        rect, 8 * s, 8 * s);
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
                        null, new Rect(56 * s, 548 * s, 8 * s, 104 * s));
                    dc.DrawText(MakeText(title, 36 * s, true, Brushes.White, 740 * s),
                        new Point(88 * s, 562 * s));
                    dc.DrawText(MakeText(subtitle, 20 * s, false,
                        new SolidColorBrush(Color.FromRgb(0xC7, 0xCE, 0xDD)), 740 * s),
                        new Point(88 * s, 610 * s));
                    break;
                }
            }
        }
        RenderToBuffer(visual, _overlayBuffer);
        _overlayDirty = false;
    }

    private void RenderTitleCard()
    {
        double s = VideoFormat.Scale;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var gradient = new LinearGradientBrush(
                Color.FromRgb(0x0B, 0x0D, 0x12), Color.FromRgb(0x1B, 0x24, 0x3D),
                new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(gradient, null,
                new Rect(0, 0, VideoFormat.Width, VideoFormat.Height));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), null,
                new Rect(0, 452 * s, VideoFormat.Width, 4 * s));
            var title = MakeText(_settings.TitleCardTitle, 72 * s, true, Brushes.White,
                VideoFormat.Width - 160 * s);
            title.TextAlignment = TextAlignment.Center;
            dc.DrawText(title, new Point(80 * s, 300 * s));
            var subtitle = MakeText(_settings.TitleCardSubtitle, 32 * s, false,
                new SolidColorBrush(Color.FromRgb(0xC7, 0xCE, 0xDD)),
                VideoFormat.Width - 160 * s);
            subtitle.TextAlignment = TextAlignment.Center;
            dc.DrawText(subtitle, new Point(80 * s, 470 * s));
        }
        RenderToBuffer(visual, _titleCardBuffer);
        _titleCardDirty = false;
    }

    private void RenderClock()
    {
        double s = VideoFormat.Scale;
        var now = DateTime.Now;
        _clockRenderedSecond = now.Second;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var rect = new Rect(VideoFormat.Width - 236 * s, 28 * s, 208 * s, 84 * s);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(200, 0x0B, 0x0D, 0x12)),
                new Pen(new SolidColorBrush(Color.FromRgb(0x23, 0x29, 0x38)), 1),
                rect, 8 * s, 8 * s);
            var time = MakeText(now.ToString("HH:mm:ss"), 36 * s, true, Brushes.White);
            time.TextAlignment = TextAlignment.Center;
            dc.DrawText(time, new Point(rect.X, rect.Y + 8 * s));
            var date = MakeText(now.ToString("ddd, dd MMM yyyy", CultureInfo.InvariantCulture),
                16 * s, false, new SolidColorBrush(Color.FromRgb(0xC7, 0xCE, 0xDD)));
            date.TextAlignment = TextAlignment.Center;
            dc.DrawText(date, new Point(rect.X, rect.Y + 52 * s));
        }
        RenderToBuffer(visual, _clockBuffer);
    }

    private void RenderTickerStrip()
    {
        double s = VideoFormat.Scale;
        _tickerStripHeight = (int)Math.Round(48 * s);
        var text = string.IsNullOrWhiteSpace(_settings.TickerText)
            ? "VMax live  •  " : _settings.TickerText;
        var formatted = MakeText(text, 27 * s, true, Brushes.White);
        int textWidth = (int)Math.Ceiling(formatted.Width);
        _tickerStripWidth = Math.Max(320, textWidth + (int)(120 * s));

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(235, 0x7F, 0x1D, 0x1D)), null,
                new Rect(0, 0, _tickerStripWidth, _tickerStripHeight));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), null,
                new Rect(0, 0, _tickerStripWidth, 3 * s));
            dc.DrawText(formatted, new Point(10 * s, 7 * s));
        }
        var bitmap = new RenderTargetBitmap(
            _tickerStripWidth, _tickerStripHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        _tickerStrip = new byte[_tickerStripWidth * _tickerStripHeight * 4];
        bitmap.CopyPixels(_tickerStrip, _tickerStripWidth * 4, 0);
        _tickerDirty = false;
    }

    private void RenderStinger()
    {
        double s = VideoFormat.Scale;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // Angled accent bands + central VMax wordmark panel.
            var red = new SolidColorBrush(Color.FromArgb(245, 0xEF, 0x44, 0x44));
            var dark = new SolidColorBrush(Color.FromArgb(250, 0x0B, 0x0D, 0x12));
            var amber = new SolidColorBrush(Color.FromArgb(245, 0xF5, 0x9E, 0x0B));
            double w = VideoFormat.Width, h = VideoFormat.Height;
            DrawPolygon(dc, dark, new[] {
                new Point(0, h * 0.30), new Point(w, h * 0.18),
                new Point(w, h * 0.82), new Point(0, h * 0.94),
            });
            DrawPolygon(dc, red, new[] {
                new Point(0, h * 0.30), new Point(w, h * 0.18),
                new Point(w, h * 0.24), new Point(0, h * 0.36),
            });
            DrawPolygon(dc, amber, new[] {
                new Point(0, h * 0.88), new Point(w, h * 0.76),
                new Point(w, h * 0.82), new Point(0, h * 0.94),
            });
            var wordmark = MakeText("VMax", 150 * s, true, Brushes.White);
            wordmark.TextAlignment = TextAlignment.Center;
            dc.DrawText(wordmark, new Point(0, h * 0.36));
            var tagline = MakeText("LIVE PRODUCTION", 30 * s, true,
                new SolidColorBrush(Color.FromRgb(0xC7, 0xCE, 0xDD)));
            tagline.TextAlignment = TextAlignment.Center;
            dc.DrawText(tagline, new Point(0, h * 0.36 + 170 * s));
        }
        RenderToBuffer(visual, _stingerBuffer);
        _stingerDirty = false;
    }

    /// <summary>Alpha-composite a premultiplied overlay buffer over Program rows.</summary>
    private static void CompositeAlpha(byte[] overlay, byte[] frame, double alphaScale,
        int rowStart, int rowEnd)
    {
        if (alphaScale <= 0)
            return;
        int scale = (int)Math.Round(Math.Clamp(alphaScale, 0, 1) * 256);
        Parallel.For(rowStart, rowEnd, row =>
        {
            int rowOffset = row * VideoFormat.Width * 4;
            for (int x = 0; x < VideoFormat.Width; x++)
            {
                int i = rowOffset + x * 4;
                int alpha = overlay[i + 3] * scale >> 8;
                if (alpha == 0)
                    continue;
                if (alpha >= 255)
                {
                    frame[i] = overlay[i];
                    frame[i + 1] = overlay[i + 1];
                    frame[i + 2] = overlay[i + 2];
                }
                else
                {
                    int inv = 255 - alpha;
                    frame[i] = (byte)((overlay[i] * scale >> 8) + frame[i] * inv / 255);
                    frame[i + 1] = (byte)((overlay[i + 1] * scale >> 8) + frame[i + 1] * inv / 255);
                    frame[i + 2] = (byte)((overlay[i + 2] * scale >> 8) + frame[i + 2] * inv / 255);
                }
                frame[i + 3] = 255;
            }
        });
    }

    private void CompositeTicker(byte[] frame)
    {
        if (_tickerDirty)
            RenderTickerStrip();
        if (_tickerStripWidth <= 0)
            return;
        double speed = _settings.TickerSpeed * VideoFormat.Scale;
        int offset = (int)(_tickerClock.Elapsed.TotalSeconds * speed) % _tickerStripWidth;
        int y0 = VideoFormat.Height - _tickerStripHeight;
        Parallel.For(0, _tickerStripHeight, row =>
        {
            int dstRow = (y0 + row) * VideoFormat.Width * 4;
            int srcRow = row * _tickerStripWidth * 4;
            int x = 0;
            int srcX = offset;
            while (x < VideoFormat.Width)
            {
                int chunk = Math.Min(_tickerStripWidth - srcX, VideoFormat.Width - x);
                // Premultiplied strip is (near-)opaque: direct copy with alpha fix.
                for (int i = 0; i < chunk; i++)
                {
                    int si = srcRow + (srcX + i) * 4;
                    int di = dstRow + (x + i) * 4;
                    frame[di] = _tickerStrip[si];
                    frame[di + 1] = _tickerStrip[si + 1];
                    frame[di + 2] = _tickerStrip[si + 2];
                    frame[di + 3] = 255;
                }
                x += chunk;
                srcX = 0;
            }
        });
    }

    private void ApplyGraphics()
    {
        if (OverlayToggle.IsChecked == true)
        {
            if (_overlayDirty)
                RenderOverlay();
            CompositeAlpha(_overlayBuffer, _pgmBuffer, 1.0,
                (int)(520 * VideoFormat.Scale), VideoFormat.Height);
        }
        if (_settings.TickerEnabled)
            CompositeTicker(_pgmBuffer);
        if (_settings.ClockEnabled)
        {
            if (_clockRenderedSecond != DateTime.Now.Second)
                RenderClock();
            CompositeAlpha(_clockBuffer, _pgmBuffer, 1.0, 0,
                (int)(130 * VideoFormat.Scale));
        }
        // Title card fades in/out over everything.
        double target = _settings.TitleCardEnabled ? 1.0 : 0.0;
        if (Math.Abs(_titleAlpha - target) > 0.001)
            _titleAlpha += Math.Sign(target - _titleAlpha) * 0.08;
        _titleAlpha = Math.Clamp(_titleAlpha, 0, 1);
        if (_titleAlpha > 0)
        {
            if (_titleCardDirty)
                RenderTitleCard();
            CompositeAlpha(_titleCardBuffer, _pgmBuffer, _titleAlpha,
                0, VideoFormat.Height);
        }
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

    private static void SlideFrames(byte[] from, byte[] to, byte[] dest, double progress)
    {
        int w = VideoFormat.Width;
        int offset = (int)Math.Round(Math.Clamp(progress, 0, 1) * w);
        Parallel.For(0, VideoFormat.Height, row =>
        {
            int rowOffset = row * w * 4;
            if (offset < w)
                Buffer.BlockCopy(from, rowOffset + offset * 4, dest, rowOffset, (w - offset) * 4);
            if (offset > 0)
                Buffer.BlockCopy(to, rowOffset, dest, rowOffset + (w - offset) * 4, offset * 4);
        });
    }


    private static void DrawPolygon(DrawingContext dc, Brush brush, Point[] points)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(points[0], isFilled: true, isClosed: true);
            for (int i = 1; i < points.Length; i++)
                ctx.LineTo(points[i], isStroked: false, isSmoothJoin: false);
        }
        geometry.Freeze();
        dc.DrawGeometry(brush, null, geometry);
    }

    private void CompositeStinger(double progress)
    {
        if (_stingerDirty)
            RenderStinger();
        double coverage = Math.Sin(Math.PI * Math.Clamp(progress, 0, 1));
        int w = VideoFormat.Width;
        int half = (int)(coverage * w * 0.62);
        int center = w / 2;
        int x0 = Math.Max(0, center - half);
        int x1 = Math.Min(w, center + half);
        int edge = Math.Max(8, w / 16);
        Parallel.For(0, VideoFormat.Height, row =>
        {
            int rowOffset = row * w * 4;
            for (int x = x0; x < x1; x++)
            {
                int distFromEdge = Math.Min(x - x0, x1 - x);
                double mask = Math.Clamp((double)distFromEdge / edge, 0, 1);
                int i = rowOffset + x * 4;
                int alpha = (int)(_stingerBuffer[i + 3] * mask);
                if (alpha == 0)
                    continue;
                int inv = 255 - alpha;
                _pgmBuffer[i] = (byte)(_stingerBuffer[i] * mask + _pgmBuffer[i] * inv / 255);
                _pgmBuffer[i + 1] = (byte)(_stingerBuffer[i + 1] * mask + _pgmBuffer[i + 1] * inv / 255);
                _pgmBuffer[i + 2] = (byte)(_stingerBuffer[i + 2] * mask + _pgmBuffer[i + 2] * inv / 255);
                _pgmBuffer[i + 3] = 255;
            }
        });
    }

    /// <summary>Copy an input frame and apply its chroma/virtual-set/LUT effects.</summary>
    private static void CopyProcessed(InputSource? input, byte[] dest)
    {
        if (input == null)
        {
            Array.Clear(dest, 0, dest.Length);
            return;
        }
        input.CopyFrameTo(dest);
        FrameEffects.Apply(input, dest, VideoFormat.Width, VideoFormat.Height);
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

        // Preview monitor (with per-input effects).
        CopyProcessed(_pvw, _pvwBuffer);
        _pvwBitmap.WritePixels(
            new Int32Rect(0, 0, VideoFormat.Width, VideoFormat.Height),
            _pvwBuffer, VideoFormat.Width * 4, 0);
        PvwNoSignal.Visibility = _pvw == null || !_pvw.HasFrame
            ? Visibility.Visible : Visibility.Collapsed;

        // Program monitor (transition + graphics compositing).
        ComposeProgram();
        _pgmBitmap.WritePixels(
            new Int32Rect(0, 0, VideoFormat.Width, VideoFormat.Height),
            _pgmBuffer, VideoFormat.Width * 4, 0);
        PgmNoSignal.Visibility = _pgm == null || !_pgm.HasFrame
            ? Visibility.Visible : Visibility.Collapsed;

        // Feed active outputs.
        if (IsRecording || IsStreaming || IsStreaming2 || IsUdpActive)
        {
            var i420 = ConvertToI420(_pgmBuffer);
            _recordOutput?.EnqueueVideo(i420);
            _streamOutput?.EnqueueVideo(i420);
            _stream2Output?.EnqueueVideo(i420);
            _udpOutput?.EnqueueVideo(i420);
        }

        // Meters.
        PgmVuL.Level = _audio.MasterPeakL;
        PgmVuR.Level = _audio.MasterPeakR;
        foreach (var strip in _mixerStrips)
            strip.Vu.Level = strip.Channel.Peak;

        // Input thumbnails + card info at ~6 fps.
        if (++_thumbTick >= 5)
        {
            _thumbTick = 0;
            foreach (var (input, card) in _cards)
            {
                input.CopyThumbnailTo(card.ThumbBuffer);
                card.ThumbBitmap.WritePixels(
                    new Int32Rect(0, 0, VideoFormat.ThumbWidth, VideoFormat.ThumbHeight),
                    card.ThumbBuffer, VideoFormat.ThumbWidth * 4, 0);
                card.InfoText.Text = input switch
                {
                    SlidesInput slides => $"Slide {slides.CurrentSlide}/{slides.SlideCount}",
                    NetworkInput network => network.Status,
                    BrowserInput browser => browser.Status,
                    MobileInput mobile => mobile.StatusText,
                    _ => card.InfoText.Text,
                };
                if (input is MobileInput mobileInput)
                    card.InfoText.ToolTip = mobileInput.StatusText;
            }
            // Safety net: tally/audio routing stays correct even if some
            // switching path missed SyncMobileInputs (sends only on change).
            SyncMobileInputs();
        }

        UpdateTimersAndTelemetry();
    }

    private void ComposeProgram()
    {
        if (_transitioning && _pvw != null)
        {
            double progress = (DateTime.UtcNow - _transitionStartUtc).TotalMilliseconds / _transitionMs;
            if (progress >= 1)
            {
                CompleteTransition();
                CopyProcessed(_pgm, _pgmBuffer);
            }
            else
            {
                double smooth = progress * progress * (3 - 2 * progress);
                switch (_transitionKind)
                {
                    case TransitionKind.Slide:
                        CopyProcessed(_transitionFrom, _fromBuffer);
                        CopyProcessed(_pvw, _toBuffer);
                        SlideFrames(_fromBuffer, _toBuffer, _pgmBuffer, smooth);
                        break;
                    case TransitionKind.Stinger:
                        if (progress >= 0.5 && !_stingerSwapped)
                        {
                            _stingerSwapped = true;
                            (_pgm, _pvw) = (_pvw, _transitionFrom);
                            UpdateTallyAndNames();
                        }
                        CopyProcessed(_stingerSwapped ? _pgm : _transitionFrom, _pgmBuffer);
                        ApplyGraphics();
                        CompositeStinger(progress);
                        return; // graphics already applied under the stinger
                    default: // Fade
                        CopyProcessed(_transitionFrom, _fromBuffer);
                        CopyProcessed(_pvw, _toBuffer);
                        BlendFrames(_fromBuffer, _toBuffer, _pgmBuffer, smooth);
                        break;
                }
            }
        }
        else
        {
            CopyProcessed(_pgm, _pgmBuffer);
        }
        ApplyGraphics();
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
        if (_stream2Output?.IsRunning ?? false)
            Stream2ButtonText.Text = $"LIVE {FormatElapsed(_stream2Output.StartedAt)}";
    }

    private static string FormatElapsed(DateTime startedAt)
    {
        var elapsed = DateTime.Now - startedAt;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        return $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    // ================= Record / Stream / Stream 2 / UDP =================

    private async void RecordButton_Click(object sender, RoutedEventArgs e) =>
        await ToggleRecordAsync();
    private async void StreamButton_Click(object sender, RoutedEventArgs e) =>
        await ToggleStreamAsync(second: false);
    private async void Stream2Button_Click(object sender, RoutedEventArgs e) =>
        await ToggleStreamAsync(second: true);

    internal async Task ToggleRecordAsync()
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

    internal async Task ToggleStreamAsync(bool second)
    {
        var existing = second ? _stream2Output : _streamOutput;
        var button = second ? Stream2Button : StreamButton;
        string label = second ? "Stream 2" : "Stream";
        if (existing != null)
        {
            button.IsEnabled = false;
            SetStatus($"Stopping {label}…");
            if (second) _stream2Output = null; else _streamOutput = null;
            _audio.UnregisterOutput(existing);
            await existing.StopAsync();
            button.IsEnabled = true;
            UpdateOutputUi();
            SetStatus($"{label} stopped.");
            return;
        }

        string url = second ? _settings.Rtmp2Url : _settings.RtmpUrl;
        string key = second ? _settings.Rtmp2Key : _settings.RtmpKey;
        int bitrate = second ? _settings.Bitrate2Kbps : _settings.BitrateKbps;
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
        {
            SetStatus($"Add the {label} RTMP server URL and stream key first.");
            OpenSettings();
            url = second ? _settings.Rtmp2Url : _settings.RtmpUrl;
            key = second ? _settings.Rtmp2Key : _settings.RtmpKey;
            bitrate = second ? _settings.Bitrate2Kbps : _settings.BitrateKbps;
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
                return;
        }

        try
        {
            var output = FfmpegOutput.StartStream(url, key, bitrate, secondDestination: second);
            output.UnexpectedExit += OnOutputUnexpectedExit;
            if (second) _stream2Output = output; else _streamOutput = output;
            _audio.RegisterOutput(output);
            UpdateOutputUi();
            SetStatus($"Live ({label}) to {output.Description} at {bitrate} kbps.");
        }
        catch (Exception ex)
        {
            if (second) _stream2Output = null; else _streamOutput = null;
            MessageBox.Show(this, ex.Message, $"VMax — {label}",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal async Task ToggleUdpAsync()
    {
        if (_udpOutput != null)
        {
            var output = _udpOutput;
            _udpOutput = null;
            _audio.UnregisterOutput(output);
            await output.StopAsync();
            UpdateOutputUi();
            SetStatus("UDP clean feed stopped.");
            return;
        }
        try
        {
            _udpOutput = FfmpegOutput.StartUdp(_settings.UdpOutputUrl);
            _udpOutput.UnexpectedExit += OnOutputUnexpectedExit;
            _audio.RegisterOutput(_udpOutput);
            UpdateOutputUi();
            SetStatus($"UDP clean feed live at {_settings.UdpOutputUrl} (open it in VLC/OBS).");
        }
        catch (Exception ex)
        {
            _udpOutput = null;
            MessageBox.Show(this, ex.Message, "VMax — UDP Output",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal void OpenCleanFeed(MonitorInfo? monitor)
    {
        _cleanFeed?.Close();
        _cleanFeed = new CleanFeedWindow(_pgmBitmap, monitor) { Owner = this };
        _cleanFeed.Closed += (_, _) => _cleanFeed = null;
        _cleanFeed.Show();
        SetStatus("Virtual Output window open — capture it from Zoom/OBS. Esc closes it.");
    }

    private void OnOutputUnexpectedExit(FfmpegOutput output, string details)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _audio.UnregisterOutput(output);
            if (ReferenceEquals(_recordOutput, output)) _recordOutput = null;
            if (ReferenceEquals(_streamOutput, output)) _streamOutput = null;
            if (ReferenceEquals(_stream2Output, output)) _stream2Output = null;
            if (ReferenceEquals(_udpOutput, output)) _udpOutput = null;
            UpdateOutputUi();
            var label = output.Kind switch
            {
                OutputKind.Record => "Recording",
                OutputKind.Stream2 => "Stream 2",
                OutputKind.Udp => "UDP feed",
                _ => "Stream",
            };
            SetStatus($"{label} stopped unexpectedly. See the ffmpeg log in %APPDATA%\\VMax.");
            MessageBox.Show(this,
                $"{label} stopped unexpectedly.\n\n{details}\n\n" +
                "Full logs: %APPDATA%\\VMax\\ffmpeg-*.log",
                "VMax", MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    }

    private void UpdateOutputUi()
    {
        bool recording = IsRecording;
        bool streaming = IsStreaming;
        bool streaming2 = IsStreaming2;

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

        Stream2ButtonText.Text = streaming2 ? "LIVE 00:00:00" : "Live 2";
        Stream2Button.Background = streaming2
            ? (Brush)FindResource("ProgramBrush")
            : (Brush)FindResource("PanelAltBrush");
        Stream2Button.Foreground = streaming2
            ? Brushes.White
            : (Brush)FindResource("TextBrush");

        LiveBadge.Visibility = streaming || streaming2
            ? Visibility.Visible : Visibility.Collapsed;

        var parts = new List<string>();
        if (recording)
            parts.Add($"REC {_recordOutput!.Description}");
        if (streaming)
            parts.Add($"LIVE {_streamOutput!.Description} · {_settings.BitrateKbps} kbps");
        if (streaming2)
            parts.Add($"LIVE2 {_stream2Output!.Description} · {_settings.Bitrate2Kbps} kbps");
        if (IsUdpActive)
            parts.Add($"UDP {_settings.UdpOutputUrl}");
        OutputInfoText.Text = string.Join("   ", parts);

        PowerManagement.PreventSleep(recording || streaming || streaming2 || IsUdpActive);
        _studio?.RefreshOutputStates();
    }

    // ================= Remote control + tally =================

    internal void SetRemoteEnabled(bool enabled, bool quiet = false)
    {
        if (enabled && _remote == null)
        {
            if (string.IsNullOrWhiteSpace(_settings.RemotePin))
                _settings.RemotePin = Random.Shared.Next(1000, 10000).ToString();
            try
            {
                _remote = new RemoteControlServer(
                    _settings.RemotePort, _settings.RemotePin,
                    BuildRemoteState, OnRemoteAction);
                _remote.Start();
                _settings.RemoteEnabled = true;
                if (!quiet)
                    SetStatus($"Web remote on: {_remote.Url}  PIN {_settings.RemotePin}");
            }
            catch (Exception ex)
            {
                _remote = null;
                _settings.RemoteEnabled = false;
                if (!quiet)
                    MessageBox.Show(this,
                        $"Could not start the web remote on port {_settings.RemotePort}.\n\n{ex.Message}",
                        "VMax — Remote", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        else if (!enabled && _remote != null)
        {
            _remote.Dispose();
            _remote = null;
            _settings.RemoteEnabled = false;
            if (!quiet)
                SetStatus("Web remote off.");
        }
        SaveSettingsSoon();
    }

    internal void SetTallyEnabled(bool enabled, bool quiet = false)
    {
        if (enabled && _tally == null)
        {
            try
            {
                _tally = new TallyServer(_settings.TallyPort);
                _tally.Start();
                _settings.TallyEnabled = true;
                UpdateTallyAndNames();
                if (!quiet)
                    SetStatus($"Tally server on TCP {_settings.TallyPort} " +
                              "(lines: TALLY pgm=<i> pvw=<i>; vMix-style TALLY query also answered).");
            }
            catch (Exception ex)
            {
                _tally = null;
                _settings.TallyEnabled = false;
                if (!quiet)
                    MessageBox.Show(this,
                        $"Could not start the tally server on port {_settings.TallyPort}.\n\n{ex.Message}",
                        "VMax — Tally", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        else if (!enabled && _tally != null)
        {
            _tally.Dispose();
            _tally = null;
            _settings.TallyEnabled = false;
            if (!quiet)
                SetStatus("Tally server off.");
        }
        SaveSettingsSoon();
    }

    private RemoteState BuildRemoteState()
    {
        // Called from the remote server thread: marshal to the UI thread.
        return Dispatcher.Invoke(() => new RemoteState
        {
            Inputs = _inputs.Select(i => i.Name).ToList(),
            PgmIndex = _pgm != null ? _inputs.IndexOf(_pgm) : -1,
            PvwIndex = _pvw != null ? _inputs.IndexOf(_pvw) : -1,
            ProgramName = _pgm?.Name ?? "",
            PreviewName = _pvw?.Name ?? "",
            Recording = IsRecording,
            Streaming = IsStreaming,
            Streaming2 = IsStreaming2,
            OverlayOn = LowerThirdOn,
            TickerOn = _settings.TickerEnabled,
            TitleCardOn = _settings.TitleCardEnabled,
            ClockOn = _settings.ClockEnabled,
        });
    }

    private void OnRemoteAction(string command, int index)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            switch (command)
            {
                case "pvw":
                    if (index >= 0 && index < _inputs.Count)
                        SelectPreview(_inputs[index]);
                    break;
                case "cut": DoCut(); break;
                case "fade": DoTransition(TransitionKind.Fade); break;
                case "slide": DoTransition(TransitionKind.Slide); break;
                case "stinger": DoTransition(TransitionKind.Stinger); break;
                case "overlay": LowerThirdOn = !LowerThirdOn; break;
                case "ticker": TickerOn = !TickerOn; break;
                case "title": TitleCardOn = !TitleCardOn; break;
                case "clock": ClockOn = !ClockOn; break;
                case "record": await ToggleRecordAsync(); break;
                case "stream": await ToggleStreamAsync(second: false); break;
                case "stream2": await ToggleStreamAsync(second: true); break;
            }
            _studio?.RefreshGraphicsStates();
        });
    }

    // ================= Studio / Settings / updates =================

    private void StudioButton_Click(object sender, RoutedEventArgs e) =>
        OpenStudio(StudioTab.Graphics, null);

    internal void OpenStudio(StudioTab tab, InputSource? focusInput)
    {
        if (_studio == null)
        {
            _studio = new StudioWindow(this) { Owner = this };
            _studio.Closed += (_, _) => _studio = null;
            _studio.Show();
        }
        else
        {
            _studio.Activate();
        }
        _studio.SelectTab(tab, focusInput);
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

    internal void OpenSettings()
    {
        var dialog = new SettingsWindow(_settings, this) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            ThemeManager.Apply(_settings.ThemeName);
            UpdateTallyAndNames();
            SetStatus("Settings saved.");
        }
    }

    internal async Task CheckForUpdatesAsync(bool manual)
    {
        try
        {
            var info = await UpdateChecker.CheckAsync();
            if (info == null)
            {
                if (manual)
                    SetStatus("Update check: could not read the latest release.");
                return;
            }
            if (!UpdateChecker.IsNewer(info))
            {
                if (manual)
                    SetStatus($"VMax {UpdateChecker.CurrentVersion.ToString(3)} is up to date.");
                return;
            }
            SetStatus($"Update available: VMax {info.TagName}.");
            var result = MessageBox.Show(this,
                $"VMax {info.TagName} is available (you have {UpdateChecker.CurrentVersion.ToString(3)}).\n\n" +
                "Download the installer and launch it now? Close VMax before installing over it.",
                "VMax — Update Available", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result != MessageBoxResult.Yes)
                return;
            if (info.InstallerUrl == null)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = info.ReleaseUrl,
                    UseShellExecute = true,
                });
                return;
            }
            SetStatus($"Downloading VMax {info.TagName} installer…");
            await UpdateChecker.DownloadAndLaunchInstallerAsync(info,
                new Progress<int>(pct => SetStatus($"Downloading update… {pct}%")));
            SetStatus("Installer launched. Close VMax to finish updating.");
        }
        catch (Exception ex)
        {
            if (manual)
                MessageBox.Show(this, $"Update check failed.\n\n{ex.Message}",
                    "VMax — Update", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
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
        if (e.OriginalSource is TextBoxBase or PasswordBox)
            return;

        switch (e.Key)
        {
            case Key.Space:
                DoCut();
                e.Handled = true;
                break;
            case Key.Enter:
                DoTransition(TransitionKind.Fade);
                e.Handled = true;
                break;
            case Key.F1:
                OverlayToggle.IsChecked = OverlayToggle.IsChecked != true;
                e.Handled = true;
                break;
            case Key.F2:
                DoTransition(TransitionKind.Slide);
                e.Handled = true;
                break;
            case Key.F3:
                DoTransition(TransitionKind.Stinger);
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
        _settings.BgmGain = _audio.Bgm.Gain;
        _settings.BgmMuted = _audio.Bgm.Muted;
        _settings.MobileGain = _audio.Mobile.Gain;
        _settings.MobileMuted = _audio.Mobile.Muted;
        _settings.BgmLoop = _audio.BgmLoop;
        if (_audio.BgmPath.Length > 0)
            _settings.BgmFilePath = _audio.BgmPath;
        _settings.DuckingEnabled = _audio.DuckingEnabled;
        _settings.DuckAmountDb = _audio.DuckAmountDb;
        _settings.MonitorEnabled = _audio.MonitorEnabled;
        SaveDsp(_audio.MicDsp, gains => _settings.MicEqGains = gains,
            v => _settings.MicEqEnabled = v, v => _settings.MicCompEnabled = v,
            v => _settings.MicCompThresholdDb = v, v => _settings.MicCompRatio = v,
            v => _settings.MicCompAttackMs = v, v => _settings.MicCompReleaseMs = v,
            v => _settings.MicCompMakeupDb = v);
        SaveDsp(_audio.MasterDsp, gains => _settings.MasterEqGains = gains,
            v => _settings.MasterEqEnabled = v, v => _settings.MasterCompEnabled = v,
            v => _settings.MasterCompThresholdDb = v, v => _settings.MasterCompRatio = v,
            v => _settings.MasterCompAttackMs = v, v => _settings.MasterCompReleaseMs = v,
            v => _settings.MasterCompMakeupDb = v);
        if (_inputsRestored)
        {
            _settings.Inputs = _inputs.Select(i => i.ToSavedInput()).ToList();
            _settings.PgmIndex = _pgm != null ? _inputs.IndexOf(_pgm) : 0;
            _settings.PvwIndex = _pvw != null ? _inputs.IndexOf(_pvw) : 0;
        }
        _settings.Save();
    }

    private static void SaveDsp(ChannelDsp dsp, Action<double[]> setGains,
        Action<bool> setEqEnabled, Action<bool> setCompEnabled,
        Action<double> setThreshold, Action<double> setRatio,
        Action<double> setAttack, Action<double> setRelease, Action<double> setMakeup)
    {
        setGains(dsp.Eq.GainsDb.Select(g => (double)g).ToArray());
        setEqEnabled(dsp.Eq.Enabled);
        setCompEnabled(dsp.Compressor.Enabled);
        setThreshold(dsp.Compressor.ThresholdDb);
        setRatio(dsp.Compressor.Ratio);
        setAttack(dsp.Compressor.AttackMs);
        setRelease(dsp.Compressor.ReleaseMs);
        setMakeup(dsp.Compressor.MakeupDb);
    }

    private async void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_closeApproved)
            return;

        bool outputActive = IsRecording || IsStreaming || IsStreaming2 || IsUdpActive;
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

        foreach (var output in new[] { _recordOutput, _streamOutput, _stream2Output, _udpOutput })
        {
            if (output == null)
                continue;
            _audio.UnregisterOutput(output);
            await output.StopAsync();
        }
        _recordOutput = _streamOutput = _stream2Output = _udpOutput = null;
        PowerManagement.PreventSleep(false);
        _remote?.Dispose();
        _tally?.Dispose();
        _cleanFeed?.Close();
        _studio?.Close();
        _audio.Dispose();
        foreach (var input in _inputs.ToList())
            input.Dispose();
        _inputs.Clear();

        _closeApproved = true;
        Close();
    }
}
