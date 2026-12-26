using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using VMax.Services;

namespace VMax.Views;

public enum StudioTab
{
    Graphics,
    VirtualSet,
    Audio,
    Outputs,
    Remote,
    About,
}

/// <summary>
/// Studio panel (non-modal): Graphics (lower-third styles/presets, ticker,
/// title card, clock), Virtual Set + chroma key + LUT per input, Audio DSP
/// (15-band EQ, compressor, ducking, BGM player, devices, monitor),
/// Outputs (record/dual stream/UDP/virtual output), Remote + Tally, and
/// About/themes/updates. Built in code to keep the main window layout lean.
/// </summary>
public sealed class StudioWindow : Window
{
    private readonly MainWindow _main;
    private readonly TabControl _tabs = new();
    private readonly DispatcherTimer _refreshTimer =
        new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _refreshing;

    // Graphics controls
    private ComboBox _ltStyleCombo = null!;
    private TextBox _ltTitleBox = null!;
    private TextBox _ltSubtitleBox = null!;
    private ListBox _presetList = null!;
    private TextBox _presetNameBox = null!;
    private CheckBox _ltToggle = null!;
    private CheckBox _tickerToggle = null!;
    private TextBox _tickerTextBox = null!;
    private CheckBox _titleToggle = null!;
    private TextBox _titleTitleBox = null!;
    private TextBox _titleSubtitleBox = null!;
    private CheckBox _clockToggle = null!;

    // Virtual set controls
    private ComboBox _fxInputCombo = null!;
    private CheckBox _chromaToggle = null!;
    private ComboBox _keyColorCombo = null!;
    private TextBox _keyHexBox = null!;
    private Slider _toleranceSlider = null!;
    private Slider _softnessSlider = null!;
    private ComboBox _virtualSetCombo = null!;
    private TextBlock _customBgText = null!;
    private ComboBox _lookCombo = null!;
    private Slider _lutIntensitySlider = null!;
    private TextBlock _lutPathText = null!;

    // Audio controls
    private ComboBox _dspChannelCombo = null!;
    private CheckBox _eqToggle = null!;
    private ComboBox _eqPresetCombo = null!;
    private readonly List<Slider> _eqSliders = new();
    private CheckBox _compToggle = null!;
    private Slider _compThresholdSlider = null!;
    private Slider _compRatioSlider = null!;
    private Slider _compAttackSlider = null!;
    private Slider _compReleaseSlider = null!;
    private Slider _compMakeupSlider = null!;
    private TextBlock _grText = null!;
    private CheckBox _duckToggle = null!;
    private TextBlock _duckText = null!;
    private TextBlock _bgmStatusText = null!;
    private CheckBox _bgmLoopCheck = null!;
    private ComboBox _micDeviceCombo = null!;
    private ComboBox _monitorDeviceCombo = null!;
    private CheckBox _monitorToggle = null!;
    private List<AudioDeviceInfo> _captureDevices = new();
    private List<AudioDeviceInfo> _renderDevices = new();

    // Outputs / remote controls
    private TextBlock _outputsStatusText = null!;
    private TextBox _udpUrlBox = null!;
    private Button _udpButton = null!;
    private ComboBox _cleanFeedMonitorCombo = null!;
    private CheckBox _remoteToggle = null!;
    private TextBlock _remoteInfoText = null!;
    private TextBox _remotePortBox = null!;
    private CheckBox _tallyToggle = null!;
    private TextBlock _tallyInfoText = null!;
    private TextBox _tallyPortBox = null!;

    private AppSettings Settings => _main.Settings;
    private AudioEngine Audio => _main.Audio;

    public StudioWindow(MainWindow main)
    {
        _main = main;
        Title = "VMax Studio";
        Width = 860;
        Height = 700;
        MinWidth = 720;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        _tabs.Background = (Brush)FindResource("PanelBrush");
        _tabs.BorderBrush = (Brush)FindResource("StudioBorderBrush");
        _tabs.Margin = new Thickness(10);
        _tabs.Items.Add(new TabItem { Header = "Graphics", Content = Scroll(BuildGraphicsTab()) });
        _tabs.Items.Add(new TabItem { Header = "Virtual Set & LUT", Content = Scroll(BuildVirtualSetTab()) });
        _tabs.Items.Add(new TabItem { Header = "Audio DSP", Content = Scroll(BuildAudioTab()) });
        _tabs.Items.Add(new TabItem { Header = "Outputs", Content = Scroll(BuildOutputsTab()) });
        _tabs.Items.Add(new TabItem { Header = "Remote & Tally", Content = Scroll(BuildRemoteTab()) });
        _tabs.Items.Add(new TabItem { Header = "About & Themes", Content = Scroll(BuildAboutTab()) });
        Content = _tabs;

        _refreshTimer.Tick += (_, _) => RefreshMeters();
        _refreshTimer.Start();
        Closed += (_, _) => _refreshTimer.Stop();
        RefreshAll();
    }

    public void SelectTab(StudioTab tab, InputSource? focusInput)
    {
        _tabs.SelectedIndex = (int)tab;
        RefreshAll();
        if (focusInput != null)
        {
            int index = _main.Inputs.ToList().IndexOf(focusInput);
            if (index >= 0)
                _fxInputCombo.SelectedIndex = index;
        }
    }

    // ---------- small UI factories ----------

    private static ScrollViewer Scroll(UIElement content) => new()
    {
        Content = content,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Padding = new Thickness(14),
    };

    private TextBlock Section(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeights.Bold,
        Foreground = (Brush)FindResource("TextBrush"),
        Margin = new Thickness(0, 14, 0, 8),
    };

    private TextBlock Note(string text) => new()
    {
        Text = text,
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)FindResource("MutedTextBrush"),
        Margin = new Thickness(0, 6, 0, 0),
    };

    private TextBlock Label(string text) => new()
    {
        Text = text,
        Style = (Style)FindResource("MicroLabel"),
        Margin = new Thickness(0, 8, 0, 4),
    };

    private Button Btn(string content, Action onClick, string? tooltip = null)
    {
        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("StudioButton"),
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = tooltip,
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private CheckBox Check(string content, bool isChecked, Action<bool> onChanged)
    {
        var check = new CheckBox
        {
            Content = content,
            Style = (Style)FindResource("StudioCheckBox"),
            IsChecked = isChecked,
            Margin = new Thickness(0, 8, 0, 0),
        };
        check.Checked += (_, _) => { if (!_refreshing) onChanged(true); };
        check.Unchecked += (_, _) => { if (!_refreshing) onChanged(false); };
        return check;
    }

    private ComboBox Combo(IEnumerable<string> items, int selectedIndex,
        Action<int> onChanged, double width = 260)
    {
        var combo = new ComboBox
        {
            Style = (Style)FindResource("StudioComboBox"),
            Width = width,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        foreach (var item in items)
            combo.Items.Add(item);
        combo.SelectedIndex = Math.Clamp(selectedIndex, 0, Math.Max(0, combo.Items.Count - 1));
        combo.SelectionChanged += (_, _) =>
        {
            if (!_refreshing && combo.SelectedIndex >= 0)
                onChanged(combo.SelectedIndex);
        };
        return combo;
    }

    private TextBox Text(string initial, Action<string> onChanged)
    {
        var box = new TextBox
        {
            Style = (Style)FindResource("StudioTextBox"),
            Text = initial,
        };
        box.TextChanged += (_, _) => { if (!_refreshing) onChanged(box.Text); };
        return box;
    }

    private Grid SliderRow(string label, double min, double max, double value,
        string format, Action<double> onChanged, out Slider slider)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        var labelText = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = (Brush)FindResource("TextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        slider = new Slider
        {
            Style = (Style)FindResource("StudioSlider"),
            Minimum = min,
            Maximum = max,
            Value = value,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var valueText = new TextBlock
        {
            Style = (Style)FindResource("MonoText"),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Text = string.Format(format, value),
        };
        var captured = slider;
        slider.ValueChanged += (_, e) =>
        {
            valueText.Text = string.Format(format, e.NewValue);
            if (!_refreshing)
                onChanged(e.NewValue);
        };
        Grid.SetColumn(labelText, 0);
        Grid.SetColumn(captured, 1);
        Grid.SetColumn(valueText, 2);
        grid.Children.Add(labelText);
        grid.Children.Add(captured);
        grid.Children.Add(valueText);
        return grid;
    }

    private static StackPanel Row(params UIElement[] children)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0),
        };
        foreach (var child in children)
            row.Children.Add(child);
        return row;
    }

    private void SaveSoon() => _main.SaveSettingsSoonInternal();

    // ---------- Graphics tab ----------

    private UIElement BuildGraphicsTab()
    {
        var panel = new StackPanel();
        panel.Children.Add(Section("LOWER-THIRD (OVERLAY 1)"));
        _ltToggle = Check("Show lower-third on Program", _main.LowerThirdOn,
            on => _main.LowerThirdOn = on);
        panel.Children.Add(_ltToggle);
        panel.Children.Add(Label("STYLE"));
        _ltStyleCombo = Combo(
            new[] { "Classic (obsidian + red)", "Minimal (translucent)", "Gradient Blue", "Amber" },
            Settings.LowerThirdStyle,
            index =>
            {
                Settings.LowerThirdStyle = index;
                _main.MarkGraphicsDirty();
                SaveSoon();
            });
        panel.Children.Add(_ltStyleCombo);
        panel.Children.Add(Label("TITLE"));
        _ltTitleBox = Text(_main.LowerThirdTitle, text => _main.LowerThirdTitle = text);
        panel.Children.Add(_ltTitleBox);
        panel.Children.Add(Label("SUBTITLE"));
        _ltSubtitleBox = Text(_main.LowerThirdSubtitle, text => _main.LowerThirdSubtitle = text);
        panel.Children.Add(_ltSubtitleBox);

        panel.Children.Add(Section("LOWER-THIRD PRESETS (QUICK RECALL)"));
        _presetList = new ListBox
        {
            Style = (Style)FindResource("StudioListBox"),
            Height = 110,
        };
        panel.Children.Add(_presetList);
        panel.Children.Add(Label("PRESET NAME (FOR SAVE)"));
        _presetNameBox = Text("", _ => { });
        panel.Children.Add(_presetNameBox);
        panel.Children.Add(Row(
            Btn("Apply Preset", ApplyPreset),
            Btn("Save Current as Preset", SavePreset),
            Btn("Delete Preset", DeletePreset)));

        panel.Children.Add(Section("RUNNING TEXT (TICKER)"));
        _tickerToggle = Check("Show scrolling ticker at the bottom of Program",
            Settings.TickerEnabled, on => _main.TickerOn = on);
        panel.Children.Add(_tickerToggle);
        panel.Children.Add(Label("TICKER TEXT"));
        _tickerTextBox = Text(Settings.TickerText, text =>
        {
            Settings.TickerText = text;
            _main.MarkGraphicsDirty();
            SaveSoon();
        });
        panel.Children.Add(_tickerTextBox);
        panel.Children.Add(SliderRow("Scroll speed", 20, 600, Settings.TickerSpeed,
            "{0:0} px/s", value =>
            {
                Settings.TickerSpeed = (int)value;
                SaveSoon();
            }, out _));

        panel.Children.Add(Section("TITLE CARD (FULL-SCREEN)"));
        _titleToggle = Check("Show title card (fades in/out over Program)",
            Settings.TitleCardEnabled, on => _main.TitleCardOn = on);
        panel.Children.Add(_titleToggle);
        panel.Children.Add(Label("TITLE"));
        _titleTitleBox = Text(Settings.TitleCardTitle, text =>
        {
            Settings.TitleCardTitle = text;
            _main.MarkGraphicsDirty();
            SaveSoon();
        });
        panel.Children.Add(_titleTitleBox);
        panel.Children.Add(Label("SUBTITLE"));
        _titleSubtitleBox = Text(Settings.TitleCardSubtitle, text =>
        {
            Settings.TitleCardSubtitle = text;
            _main.MarkGraphicsDirty();
            SaveSoon();
        });
        panel.Children.Add(_titleSubtitleBox);

        panel.Children.Add(Section("CLOCK / DATE OVERLAY"));
        _clockToggle = Check("Show clock + date (top-right of Program)",
            Settings.ClockEnabled, on => _main.ClockOn = on);
        panel.Children.Add(_clockToggle);
        panel.Children.Add(Note(
            "All graphics are composited into Program, so they appear in recordings, " +
            "streams, the virtual output and the UDP feed. Shortcuts: F1 lower-third."));
        return panel;
    }

    private void RefreshPresetList()
    {
        _presetList.Items.Clear();
        foreach (var preset in Settings.LowerThirdPresets)
            _presetList.Items.Add($"{preset.Name} — {preset.Title}");
    }

    private void ApplyPreset()
    {
        int index = _presetList.SelectedIndex;
        if (index < 0 || index >= Settings.LowerThirdPresets.Count)
            return;
        var preset = Settings.LowerThirdPresets[index];
        Settings.LowerThirdStyle = Math.Clamp(preset.Style, 0, 3);
        _main.LowerThirdTitle = preset.Title;
        _main.LowerThirdSubtitle = preset.Subtitle;
        _main.LowerThirdOn = true;
        _main.MarkGraphicsDirty();
        RefreshGraphicsStates();
        SaveSoon();
        _main.SetStatusInternal($"Lower-third preset applied: {preset.Name}");
    }

    private void SavePreset()
    {
        var name = _presetNameBox.Text.Trim();
        if (name.Length == 0)
            name = _main.LowerThirdTitle.Trim();
        if (name.Length == 0)
            name = $"Preset {Settings.LowerThirdPresets.Count + 1}";
        Settings.LowerThirdPresets.Add(new LowerThirdPreset
        {
            Name = name,
            Title = _main.LowerThirdTitle,
            Subtitle = _main.LowerThirdSubtitle,
            Style = Settings.LowerThirdStyle,
        });
        RefreshPresetList();
        SaveSoon();
        _main.SetStatusInternal($"Lower-third preset saved: {name}");
    }

    private void DeletePreset()
    {
        int index = _presetList.SelectedIndex;
        if (index < 0 || index >= Settings.LowerThirdPresets.Count)
            return;
        Settings.LowerThirdPresets.RemoveAt(index);
        RefreshPresetList();
        SaveSoon();
    }

    // ---------- Virtual Set & LUT tab ----------

    private InputSource? FxInput =>
        _fxInputCombo.SelectedIndex >= 0 && _fxInputCombo.SelectedIndex < _main.Inputs.Count
            ? _main.Inputs[_fxInputCombo.SelectedIndex]
            : null;

    private UIElement BuildVirtualSetTab()
    {
        var panel = new StackPanel();
        panel.Children.Add(Section("PER-INPUT EFFECTS"));
        panel.Children.Add(Label("INPUT"));
        _fxInputCombo = Combo(Array.Empty<string>(), 0, _ => RefreshFxControls(), 340);
        panel.Children.Add(_fxInputCombo);
        panel.Children.Add(Note(
            "Effects apply to this input in Preview and Program. Put the input in " +
            "Preview to tune chroma key / LUT while Program stays clean."));

        panel.Children.Add(Section("CHROMA KEY + VIRTUAL SET"));
        _chromaToggle = Check("Enable chroma key over a virtual set", false, on =>
        {
            if (FxInput is { } input) { input.ChromaEnabled = on; SaveSoon(); }
        });
        panel.Children.Add(_chromaToggle);
        panel.Children.Add(Label("KEY COLOR"));
        _keyColorCombo = Combo(new[] { "Green screen", "Blue screen", "Custom hex…" }, 0,
            index =>
            {
                if (FxInput is not { } input)
                    return;
                if (index == 0) input.SetKeyColorHex("#00B140");
                else if (index == 1) input.SetKeyColorHex("#0047BB");
                _refreshing = true;
                _keyHexBox.Text = input.KeyColorHex;
                _refreshing = false;
                SaveSoon();
            });
        panel.Children.Add(_keyColorCombo);
        panel.Children.Add(Label("CUSTOM KEY COLOR (HEX, E.G. #00B140)"));
        _keyHexBox = Text("#00B140", text =>
        {
            if (FxInput is { } input)
            {
                input.SetKeyColorHex(text);
                SaveSoon();
            }
        });
        panel.Children.Add(_keyHexBox);
        panel.Children.Add(SliderRow("Tolerance", 0, 1, 0.25, "{0:0.00}", value =>
        {
            if (FxInput is { } input) { input.ChromaTolerance = value; SaveSoon(); }
        }, out _toleranceSlider));
        panel.Children.Add(SliderRow("Edge softness", 0, 1, 0.15, "{0:0.00}", value =>
        {
            if (FxInput is { } input) { input.ChromaSoftness = value; SaveSoon(); }
        }, out _softnessSlider));
        panel.Children.Add(Label("VIRTUAL SET BACKGROUND (12 BUILT-IN + CUSTOM)"));
        var setNames = new List<string> { "None (key over black)" };
        setNames.AddRange(VirtualSets.Names);
        setNames.Add("Custom image…");
        _virtualSetCombo = Combo(setNames, 0, index =>
        {
            if (FxInput is { } input)
            {
                input.VirtualSetIndex = index - 1; // 0=None -> -1, 1..12 sets, 13 custom -> 12
                SaveSoon();
            }
        }, 340);
        panel.Children.Add(_virtualSetCombo);
        _customBgText = Note("Custom background: none chosen.");
        panel.Children.Add(Row(Btn("Choose Custom Background Image…", () =>
        {
            var dialog = new OpenFileDialog
            {
                Title = "Choose a virtual set background image",
                Filter = "Image files (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|All files (*.*)|*.*",
            };
            if (dialog.ShowDialog(this) == true && FxInput is { } input)
            {
                input.CustomBackgroundPath = dialog.FileName;
                input.VirtualSetIndex = 12;
                _customBgText.Text = $"Custom background: {Path.GetFileName(dialog.FileName)}";
                _refreshing = true;
                _virtualSetCombo.SelectedIndex = 13;
                _refreshing = false;
                SaveSoon();
            }
        })));
        panel.Children.Add(_customBgText);

        panel.Children.Add(Section("3D LUT / COLOR LOOK"));
        panel.Children.Add(Label("BUILT-IN LOOK (USED WHEN NO .CUBE FILE IS LOADED)"));
        _lookCombo = Combo(ColorLooks.Names, 0, index =>
        {
            if (FxInput is { } input)
            {
                input.LookName = ColorLooks.Names[index];
                SaveSoon();
            }
        });
        panel.Children.Add(_lookCombo);
        panel.Children.Add(SliderRow("LUT / look intensity", 0, 1, 1, "{0:0.00}", value =>
        {
            if (FxInput is { } input) { input.LutIntensity = value; SaveSoon(); }
        }, out _lutIntensitySlider));
        _lutPathText = Note(".cube LUT: none loaded (built-in look applies).");
        panel.Children.Add(Row(
            Btn("Load .cube LUT…", () =>
            {
                var dialog = new OpenFileDialog
                {
                    Title = "Choose a .cube 3D LUT file",
                    Filter = "Cube LUT (*.cube)|*.cube|All files (*.*)|*.*",
                };
                if (dialog.ShowDialog(this) == true && FxInput is { } input)
                {
                    try
                    {
                        var lut = CubeLut.Load(dialog.FileName); // validate now
                        input.LutPath = dialog.FileName;
                        _lutPathText.Text =
                            $".cube LUT: {Path.GetFileName(dialog.FileName)} ({lut.Size}³)";
                        SaveSoon();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, ex.Message, "VMax — LUT",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }),
            Btn("Clear LUT", () =>
            {
                if (FxInput is { } input)
                {
                    input.LutPath = "";
                    _lutPathText.Text = ".cube LUT: none loaded (built-in look applies).";
                    SaveSoon();
                }
            })));
        panel.Children.Add(_lutPathText);
        panel.Children.Add(Note(
            "LUTs are applied per input with trilinear interpolation, multi-threaded. " +
            "At 1080p with chroma + LUT on several inputs, watch the CPU badge."));
        return panel;
    }

    private void RefreshFxInputList()
    {
        int selected = _fxInputCombo.SelectedIndex;
        _refreshing = true;
        _fxInputCombo.Items.Clear();
        for (int i = 0; i < _main.Inputs.Count; i++)
            _fxInputCombo.Items.Add($"#{i + 1} {_main.Inputs[i].Name} ({_main.Inputs[i].TypeLabel})");
        _fxInputCombo.SelectedIndex = _main.Inputs.Count == 0
            ? -1
            : Math.Clamp(selected, 0, _main.Inputs.Count - 1);
        _refreshing = false;
        RefreshFxControls();
    }

    private void RefreshFxControls()
    {
        var input = FxInput;
        _refreshing = true;
        if (input != null)
        {
            _chromaToggle.IsChecked = input.ChromaEnabled;
            _keyHexBox.Text = input.KeyColorHex;
            _keyColorCombo.SelectedIndex = input.KeyColorHex switch
            {
                "#00B140" => 0,
                "#0047BB" => 1,
                _ => 2,
            };
            _toleranceSlider.Value = input.ChromaTolerance;
            _softnessSlider.Value = input.ChromaSoftness;
            _virtualSetCombo.SelectedIndex = Math.Clamp(input.VirtualSetIndex + 1, 0, 13);
            _customBgText.Text = input.CustomBackgroundPath.Length > 0
                ? $"Custom background: {Path.GetFileName(input.CustomBackgroundPath)}"
                : "Custom background: none chosen.";
            int lookIndex = Array.IndexOf(ColorLooks.Names, input.LookName);
            _lookCombo.SelectedIndex = lookIndex >= 0 ? lookIndex : 0;
            _lutIntensitySlider.Value = input.LutIntensity;
            _lutPathText.Text = input.LutPath.Length > 0
                ? $".cube LUT: {Path.GetFileName(input.LutPath)}"
                : ".cube LUT: none loaded (built-in look applies).";
        }
        _refreshing = false;
    }

    // ---------- Audio DSP tab ----------

    private ChannelDsp SelectedDsp =>
        _dspChannelCombo.SelectedIndex == 1 ? Audio.MasterDsp : Audio.MicDsp;

    private UIElement BuildAudioTab()
    {
        var panel = new StackPanel();
        panel.Children.Add(Section("CHANNEL DSP (15-BAND EQ + COMPRESSOR)"));
        panel.Children.Add(Label("CHANNEL"));
        _dspChannelCombo = Combo(new[] { "MIC channel", "MASTER bus" }, 0,
            _ => RefreshDspControls());
        panel.Children.Add(_dspChannelCombo);
        _eqToggle = Check("EQ enabled", true, on =>
        {
            SelectedDsp.Eq.Enabled = on;
            SaveSoon();
        });
        panel.Children.Add(_eqToggle);
        panel.Children.Add(Label("EQ PRESET"));
        var presetRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 4),
        };
        _eqPresetCombo = Combo(EqChain.PresetNames, 0, _ => { });
        presetRow.Children.Add(_eqPresetCombo);
        var applyPreset = Btn("Apply Preset", () =>
        {
            var name = EqChain.PresetNames[Math.Max(0, _eqPresetCombo.SelectedIndex)];
            SelectedDsp.Eq.ApplyPreset(name);
            RefreshDspControls();
            SaveSoon();
            _main.SetStatusInternal($"EQ preset applied: {name}");
        });
        applyPreset.Margin = new Thickness(8, 0, 0, 0);
        presetRow.Children.Add(applyPreset);
        panel.Children.Add(presetRow);

        // 15 vertical EQ sliders with frequency labels.
        var eqGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        for (int i = 0; i < 15; i++)
            eqGrid.ColumnDefinitions.Add(new ColumnDefinition());
        eqGrid.RowDefinitions.Add(new RowDefinition());
        eqGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        eqGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int band = 0; band < 15; band++)
        {
            int captured = band;
            var slider = new Slider
            {
                Style = (Style)FindResource("StudioSlider"),
                Orientation = Orientation.Vertical,
                Minimum = -15,
                Maximum = 15,
                Value = 0,
                Height = 150,
                HorizontalAlignment = HorizontalAlignment.Center,
                ToolTip = $"{FormatFreq(EqChain.Frequencies[band])} Hz",
            };
            slider.ValueChanged += (_, e) =>
            {
                if (!_refreshing)
                {
                    SelectedDsp.Eq.SetGain(captured, e.NewValue);
                    SaveSoon();
                }
            };
            _eqSliders.Add(slider);
            Grid.SetColumn(slider, band);
            Grid.SetRow(slider, 0);
            eqGrid.Children.Add(slider);
            var freq = new TextBlock
            {
                Text = FormatFreq(EqChain.Frequencies[band]),
                FontSize = 9,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)FindResource("MutedTextBrush"),
            };
            Grid.SetColumn(freq, band);
            Grid.SetRow(freq, 1);
            eqGrid.Children.Add(freq);
        }
        panel.Children.Add(eqGrid);
        panel.Children.Add(Note("Drag bands −15…+15 dB. Changes are heard immediately in the mix."));

        panel.Children.Add(Section("COMPRESSOR"));
        _compToggle = Check("Compressor enabled", false, on =>
        {
            SelectedDsp.Compressor.Enabled = on;
            SaveSoon();
        });
        panel.Children.Add(_compToggle);
        panel.Children.Add(SliderRow("Threshold", -60, 0, -18, "{0:0} dB",
            v => { SelectedDsp.Compressor.ThresholdDb = v; SaveSoon(); }, out _compThresholdSlider));
        panel.Children.Add(SliderRow("Ratio", 1, 20, 3, "{0:0.0}:1",
            v => { SelectedDsp.Compressor.Ratio = v; SaveSoon(); }, out _compRatioSlider));
        panel.Children.Add(SliderRow("Attack", 0.1, 200, 10, "{0:0} ms",
            v => { SelectedDsp.Compressor.AttackMs = v; SaveSoon(); }, out _compAttackSlider));
        panel.Children.Add(SliderRow("Release", 10, 1000, 150, "{0:0} ms",
            v => { SelectedDsp.Compressor.ReleaseMs = v; SaveSoon(); }, out _compReleaseSlider));
        panel.Children.Add(SliderRow("Makeup gain", -12, 24, 0, "{0:0.0} dB",
            v => { SelectedDsp.Compressor.MakeupDb = v; SaveSoon(); }, out _compMakeupSlider));
        _grText = Note("Gain reduction: 0.0 dB");
        panel.Children.Add(_grText);

        panel.Children.Add(Section("AUTO-DUCKING"));
        _duckToggle = Check("Duck SYSTEM + BGM under the microphone",
            Audio.DuckingEnabled, on =>
            {
                Audio.DuckingEnabled = on;
                SaveSoon();
            });
        panel.Children.Add(_duckToggle);
        panel.Children.Add(SliderRow("Duck amount", 0, 30, Audio.DuckAmountDb, "{0:0} dB",
            v => { Audio.DuckAmountDb = v; SaveSoon(); }, out _));
        _duckText = Note("Ducking reduction now: 0.0 dB");
        panel.Children.Add(_duckText);

        panel.Children.Add(Section("BGM PLAYER"));
        _bgmStatusText = Note(Settings.BgmFilePath.Length > 0
            ? $"BGM file: {Path.GetFileName(Settings.BgmFilePath)}"
            : "BGM file: none chosen.");
        panel.Children.Add(Row(
            Btn("Choose BGM File…", () =>
            {
                var dialog = new OpenFileDialog
                {
                    Title = "Choose a background music file",
                    Filter = "Audio files (*.mp3;*.wav;*.m4a;*.aac;*.ogg;*.flac)|*.mp3;*.wav;*.m4a;*.aac;*.ogg;*.flac|All files (*.*)|*.*",
                };
                if (dialog.ShowDialog(this) == true)
                {
                    Settings.BgmFilePath = dialog.FileName;
                    _bgmStatusText.Text = $"BGM file: {Path.GetFileName(dialog.FileName)}";
                    SaveSoon();
                }
            }),
            Btn("Play", () =>
            {
                if (Settings.BgmFilePath.Length == 0 || !File.Exists(Settings.BgmFilePath))
                {
                    _main.SetStatusInternal("Choose a BGM file first.");
                    return;
                }
                Audio.BgmLoop = _bgmLoopCheck.IsChecked == true;
                bool ok = Audio.PlayBgm(Settings.BgmFilePath);
                _main.SetStatusInternal(ok
                    ? $"BGM playing: {Path.GetFileName(Settings.BgmFilePath)}"
                    : "BGM could not start (ffmpeg.exe missing?).");
            }),
            Btn("Pause / Resume", () => Audio.SetBgmPaused(!Audio.BgmPaused)),
            Btn("Stop", () => Audio.StopBgm())));
        _bgmLoopCheck = Check("Loop BGM", Settings.BgmLoop, on =>
        {
            Audio.BgmLoop = on;
            Settings.BgmLoop = on;
            SaveSoon();
        });
        panel.Children.Add(_bgmLoopCheck);
        panel.Children.Add(_bgmStatusText);
        panel.Children.Add(Note("BGM level/mute is the BGM strip in the main mixer."));

        panel.Children.Add(Section("AUDIO DEVICES & MONITOR"));
        panel.Children.Add(Label("MICROPHONE"));
        _micDeviceCombo = Combo(new[] { "Windows default" }, 0, _ => { }, 380);
        panel.Children.Add(_micDeviceCombo);
        panel.Children.Add(Label("OUTPUT DEVICE (SYSTEM LOOPBACK + MONITOR)"));
        _monitorDeviceCombo = Combo(new[] { "Windows default" }, 0, _ => { }, 380);
        panel.Children.Add(_monitorDeviceCombo);
        panel.Children.Add(Row(
            Btn("Refresh Devices", RefreshDeviceLists),
            Btn("Apply Devices", ApplyDevices)));
        _monitorToggle = Check("Monitor master mix on output device (use headphones!)",
            Audio.MonitorEnabled, on =>
            {
                if (!Audio.SetMonitorEnabled(on))
                {
                    _main.SetStatusInternal("Monitor could not start on that output device.");
                    _refreshing = true;
                    _monitorToggle.IsChecked = false;
                    _refreshing = false;
                }
                SaveSoon();
            });
        panel.Children.Add(_monitorToggle);
        panel.Children.Add(Note(
            "Warning: with speakers, the SYSTEM loopback hears the monitor and can " +
            "echo/feed back. Headphones recommended. ASIO drivers and VST3 plugins " +
            "are not hosted in VMax (native hosting is out of scope) — use WASAPI " +
            "devices plus the built-in EQ/compressor/ducking above."));
        return panel;
    }

    private static string FormatFreq(double hz) =>
        hz >= 1000 ? $"{hz / 1000:0.#}k" : $"{hz:0}";

    private void RefreshDspControls()
    {
        var dsp = SelectedDsp;
        _refreshing = true;
        _eqToggle.IsChecked = dsp.Eq.Enabled;
        for (int i = 0; i < 15 && i < _eqSliders.Count; i++)
            _eqSliders[i].Value = dsp.Eq.GainsDb[i];
        _compToggle.IsChecked = dsp.Compressor.Enabled;
        _compThresholdSlider.Value = dsp.Compressor.ThresholdDb;
        _compRatioSlider.Value = dsp.Compressor.Ratio;
        _compAttackSlider.Value = dsp.Compressor.AttackMs;
        _compReleaseSlider.Value = dsp.Compressor.ReleaseMs;
        _compMakeupSlider.Value = dsp.Compressor.MakeupDb;
        _refreshing = false;
    }

    private void RefreshDeviceLists()
    {
        _captureDevices = AudioEngine.GetCaptureDevices();
        _renderDevices = AudioEngine.GetRenderDevices();
        _refreshing = true;
        _micDeviceCombo.Items.Clear();
        _micDeviceCombo.Items.Add("Windows default");
        foreach (var device in _captureDevices)
            _micDeviceCombo.Items.Add(device.Name);
        _micDeviceCombo.SelectedIndex = Math.Max(0,
            _captureDevices.FindIndex(d => d.Id == Settings.MicDeviceId) + 1);
        _monitorDeviceCombo.Items.Clear();
        _monitorDeviceCombo.Items.Add("Windows default");
        foreach (var device in _renderDevices)
            _monitorDeviceCombo.Items.Add(device.Name);
        _monitorDeviceCombo.SelectedIndex = Math.Max(0,
            _renderDevices.FindIndex(d => d.Id == Settings.MonitorDeviceId) + 1);
        _refreshing = false;
    }

    private void ApplyDevices()
    {
        Settings.MicDeviceId = _micDeviceCombo.SelectedIndex > 0
            ? _captureDevices[_micDeviceCombo.SelectedIndex - 1].Id
            : "";
        Settings.MonitorDeviceId = _monitorDeviceCombo.SelectedIndex > 0
            ? _renderDevices[_monitorDeviceCombo.SelectedIndex - 1].Id
            : "";
        Audio.RestartDevices(Settings.MicDeviceId, Settings.MonitorDeviceId);
        SaveSoon();
        _main.SetStatusInternal(
            $"Audio devices applied. Mic: {(Audio.MicAvailable ? "ready" : "not found")}, " +
            $"system loopback: {(Audio.SystemAvailable ? "ready" : "not found")}.");
    }

    // ---------- Outputs tab ----------

    private UIElement BuildOutputsTab()
    {
        var panel = new StackPanel();
        panel.Children.Add(Section("RECORD & STREAM"));
        _outputsStatusText = Note("");
        panel.Children.Add(Row(
            Btn("Record / Stop", async () => await _main.ToggleRecordAsync()),
            Btn("Go Live / Stop", async () => await _main.ToggleStreamAsync(second: false)),
            Btn("Live 2 / Stop", async () => await _main.ToggleStreamAsync(second: true))));
        panel.Children.Add(_outputsStatusText);
        panel.Children.Add(Note(
            "Stream 1 and Stream 2 run simultaneously (multi-stream) with their own " +
            "URL/key/bitrate — set platform presets (YouTube/Facebook/Twitch/TikTok/" +
            "Custom) in Settings. Recording and both streams can run together."));

        panel.Children.Add(Section("VIRTUAL OUTPUT (CLEAN FEED WINDOW)"));
        panel.Children.Add(Label("SHOW FULLSCREEN ON"));
        var monitors = MonitorEnumerator.GetMonitors();
        _cleanFeedMonitorCombo = Combo(
            monitors.Select(m => m.DisplayName), 0, _ => { }, 340);
        panel.Children.Add(_cleanFeedMonitorCombo);
        panel.Children.Add(Row(Btn("Open Virtual Output Window", () =>
        {
            var list = MonitorEnumerator.GetMonitors();
            int index = Math.Clamp(_cleanFeedMonitorCombo.SelectedIndex, 0, list.Count - 1);
            _main.OpenCleanFeed(list[index]);
        })));
        panel.Children.Add(Note(
            "A borderless fullscreen Program window for Zoom/Teams/OBS window capture " +
            "(Esc closes it). VMax does not register a DirectShow virtual camera " +
            "(that needs a native driver) — use this window or the UDP feed below."));

        panel.Children.Add(Section("UDP CLEAN FEED (MPEG-TS)"));
        panel.Children.Add(Label("UDP URL"));
        _udpUrlBox = Text(Settings.UdpOutputUrl, text =>
        {
            Settings.UdpOutputUrl = text;
            SaveSoon();
        });
        panel.Children.Add(_udpUrlBox);
        _udpButton = Btn("Start UDP Feed", async () => await _main.ToggleUdpAsync());
        panel.Children.Add(Row(_udpButton));
        panel.Children.Add(Note(
            "Example: udp://127.0.0.1:1234 — open the same URL as a media/network " +
            "source in VLC or OBS on this PC or the LAN."));

        panel.Children.Add(Section("OUTPUT FORMAT"));
        panel.Children.Add(Note(
            $"Current program format: {VideoFormat.Width}×{VideoFormat.Height} at 30 fps. " +
            "Change 720p/1080p in Settings (applies after restarting VMax). " +
            "Recordings are H.264/AAC MP4; streams are H.264/AAC RTMP."));
        return panel;
    }

    // ---------- Remote & Tally tab ----------

    private UIElement BuildRemoteTab()
    {
        var panel = new StackPanel();
        panel.Children.Add(Section("LAN WEB REMOTE (PHONE / TABLET)"));
        _remoteToggle = Check("Enable web remote", _main.RemoteRunning, on =>
        {
            if (int.TryParse(_remotePortBox.Text.Trim(), out var port))
                Settings.RemotePort = Math.Clamp(port, 1024, 65535);
            _main.SetRemoteEnabled(on);
            RefreshRemoteInfo();
        });
        panel.Children.Add(_remoteToggle);
        panel.Children.Add(Label("PORT"));
        _remotePortBox = Text(Settings.RemotePort.ToString(), _ => { });
        _remotePortBox.Width = 140;
        _remotePortBox.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(_remotePortBox);
        _remoteInfoText = Note("");
        panel.Children.Add(_remoteInfoText);
        panel.Children.Add(Note(
            "Open the URL on a phone/tablet on the same Wi-Fi/LAN, enter the PIN, then " +
            "tap inputs to preview (red = Program, green = Preview), fire Cut/Fade/" +
            "Slide/Stinger, toggle graphics, and start/stop Record/Stream. " +
            "Windows Firewall may ask to allow VMax on private networks the first time."));

        panel.Children.Add(Section("TALLY SERVER (TCP)"));
        _tallyToggle = Check("Enable tally server", _main.TallyRunning, on =>
        {
            if (int.TryParse(_tallyPortBox.Text.Trim(), out var port))
                Settings.TallyPort = Math.Clamp(port, 1024, 65535);
            _main.SetTallyEnabled(on);
            RefreshRemoteInfo();
        });
        panel.Children.Add(_tallyToggle);
        panel.Children.Add(Label("PORT"));
        _tallyPortBox = Text(Settings.TallyPort.ToString(), _ => { });
        _tallyPortBox.Width = 140;
        _tallyPortBox.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(_tallyPortBox);
        _tallyInfoText = Note("");
        panel.Children.Add(_tallyInfoText);
        panel.Children.Add(Note(
            "Protocol: on connect and on every change the server sends one line " +
            "\"TALLY pgm=<index> pvw=<index>\" (0-based input numbers, -1 = none). " +
            "Send \"PING\" to get the current line, or \"TALLY\" for a vMix-style " +
            "tally string (one digit per input: 1 = Program, 2 = Preview, 0 = off) " +
            "for tally-light apps that speak that dialect."));
        return panel;
    }

    private void RefreshRemoteInfo()
    {
        _refreshing = true;
        _remoteToggle.IsChecked = _main.RemoteRunning;
        _tallyToggle.IsChecked = _main.TallyRunning;
        _refreshing = false;
        _remoteInfoText.Text = _main.RemoteRunning
            ? $"Remote URL: {_main.RemoteUrl}    PIN: {Settings.RemotePin}"
            : "Remote is off.";
        _tallyInfoText.Text = _main.TallyRunning
            ? $"Tally listening on TCP {Settings.TallyPort} · {_main.TallyClients} client(s) connected."
            : "Tally server is off.";
    }

    // ---------- About & Themes tab ----------

    private UIElement BuildAboutTab()
    {
        var panel = new StackPanel();
        panel.Children.Add(Section("VMAX 0.3 — LIVE PRODUCTION SWITCHER"));
        panel.Children.Add(Note(
            $"Version {UpdateChecker.CurrentVersion.ToString(3)} · Windows 10/11 64-bit · " +
            $"{VideoFormat.Width}×{VideoFormat.Height}30 program format.\n\n" +
            "Inputs: camera/capture card, video file, screen, image/logo, browser " +
            "(WebView2), slides (image folder/PPTX), window capture, network stream " +
            "(RTSP/RTMP/SRT/UDP via bundled FFmpeg).\n" +
            "Switching: Cut, Fade, Slide, Stinger. Graphics: lower-third styles + " +
            "presets, running-text ticker, title card, clock. Virtual set: chroma key " +
            "over 12 built-in sets or a custom image, per-input .cube LUT / looks.\n" +
            "Audio: 5-channel mixer, 15-band EQ + compressor (Mic & Master), " +
            "auto-ducking, BGM player, device selection, monitor output.\n" +
            "Outputs: MP4 record, dual RTMP multi-stream, virtual output window, " +
            "UDP clean feed. Control: LAN web remote (PIN), TCP tally, shortcuts.\n\n" +
            "Honest limits: no native NDI (bridge to RTSP/SRT), no ASIO/VST3 hosting, " +
            "no registered DirectShow virtual camera (use the virtual output window " +
            "or UDP feed). VMax is free — no trial, no serial key, no PRO lock."));
        panel.Children.Add(Section("STUDIO THEME / SKIN"));
        panel.Children.Add(Combo(ThemeManager.Names,
            Math.Max(0, Array.IndexOf(ThemeManager.Names, Settings.ThemeName)),
            index =>
            {
                Settings.ThemeName = ThemeManager.Names[index];
                ThemeManager.Apply(Settings.ThemeName);
                SaveSoon();
                _main.SetStatusInternal($"Theme applied: {Settings.ThemeName}");
            }));
        panel.Children.Add(Section("UPDATES"));
        panel.Children.Add(Check("Check for updates on startup",
            Settings.CheckUpdatesOnStartup, on =>
            {
                Settings.CheckUpdatesOnStartup = on;
                SaveSoon();
            }));
        panel.Children.Add(Row(Btn("Check for Updates Now",
            async () => await _main.CheckForUpdatesAsync(manual: true))));
        panel.Children.Add(Note(
            "Updates come from GitHub Releases (wina99/VMax). On confirmation VMax " +
            "downloads the new installer and launches it; close VMax to finish."));
        return panel;
    }

    // ---------- refresh plumbing ----------

    private void RefreshAll()
    {
        RefreshGraphicsStates();
        RefreshPresetList();
        RefreshFxInputList();
        RefreshDspControls();
        RefreshDeviceLists();
        RefreshOutputStates();
        RefreshRemoteInfo();
        _refreshing = true;
        _duckToggle.IsChecked = Audio.DuckingEnabled;
        _bgmLoopCheck.IsChecked = Audio.BgmLoop;
        _monitorToggle.IsChecked = Audio.MonitorEnabled;
        _refreshing = false;
    }

    internal void RefreshGraphicsStates()
    {
        _refreshing = true;
        _ltToggle.IsChecked = _main.LowerThirdOn;
        _ltStyleCombo.SelectedIndex = Math.Clamp(Settings.LowerThirdStyle, 0, 3);
        _ltTitleBox.Text = _main.LowerThirdTitle;
        _ltSubtitleBox.Text = _main.LowerThirdSubtitle;
        _tickerToggle.IsChecked = Settings.TickerEnabled;
        _tickerTextBox.Text = Settings.TickerText;
        _titleToggle.IsChecked = Settings.TitleCardEnabled;
        _titleTitleBox.Text = Settings.TitleCardTitle;
        _titleSubtitleBox.Text = Settings.TitleCardSubtitle;
        _clockToggle.IsChecked = Settings.ClockEnabled;
        _refreshing = false;
    }

    internal void RefreshOutputStates()
    {
        if (_outputsStatusText == null)
            return;
        _outputsStatusText.Text =
            $"Record: {(_main.IsRecording ? "ON" : "off")} · " +
            $"Stream 1: {(_main.IsStreaming ? "LIVE" : "off")} · " +
            $"Stream 2: {(_main.IsStreaming2 ? "LIVE" : "off")} · " +
            $"UDP: {(_main.IsUdpActive ? "ON" : "off")}";
        _udpButton.Content = _main.IsUdpActive ? "Stop UDP Feed" : "Start UDP Feed";
    }

    private void RefreshMeters()
    {
        if (!IsVisible)
            return;
        _grText.Text =
            $"Gain reduction ({(_dspChannelCombo.SelectedIndex == 1 ? "MASTER" : "MIC")}): " +
            $"{SelectedDsp.Compressor.GainReductionDb:0.0} dB";
        _duckText.Text = $"Ducking reduction now: {Audio.DuckReductionDb:0.0} dB";
        if (_main.TallyRunning)
            RefreshRemoteInfo();
    }
}
