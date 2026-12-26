using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VMax.Services;

namespace VMax.Views;

public partial class SettingsWindow : Window
{
    private static readonly int[] BitrateOptions = { 2500, 3000, 3500, 4000, 4500, 5000, 6000 };

    /// <summary>Platform presets: name -> RTMP ingest URL ("" = custom, keep typed URL).</summary>
    internal static readonly (string Name, string Url)[] PlatformPresets =
    {
        ("YouTube", "rtmp://a.rtmp.youtube.com/live2"),
        ("Facebook", "rtmps://live-api-s.facebook.com:443/rtmp"),
        ("Twitch", "rtmp://live.twitch.tv/app"),
        ("TikTok", "rtmp://push.tiktokcdn.com/third"),
        ("Custom", ""),
    };

    private readonly AppSettings _settings;
    private readonly MainWindow? _main;
    private bool _initializing = true;

    public SettingsWindow(AppSettings settings, MainWindow? main = null)
    {
        InitializeComponent();
        _settings = settings;
        _main = main;

        foreach (var (name, _) in PlatformPresets)
        {
            PlatformCombo.Items.Add(name);
            Platform2Combo.Items.Add(name);
        }
        PlatformCombo.SelectedIndex = PresetIndex(settings.PlatformPreset);
        Platform2Combo.SelectedIndex = PresetIndex(settings.Platform2Preset);

        RtmpUrlBox.Text = settings.RtmpUrl;
        RtmpKeyBox.Password = settings.RtmpKey;
        RtmpKeyVisibleBox.Text = settings.RtmpKey;
        Rtmp2UrlBox.Text = settings.Rtmp2Url;
        Rtmp2KeyBox.Password = settings.Rtmp2Key;
        Rtmp2KeyVisibleBox.Text = settings.Rtmp2Key;
        RecordFolderBox.Text = settings.RecordFolder;

        foreach (var bitrate in BitrateOptions)
        {
            BitrateCombo.Items.Add($"{bitrate} kbps");
            Bitrate2Combo.Items.Add($"{bitrate} kbps");
        }
        BitrateCombo.SelectedIndex = BitrateIndex(settings.BitrateKbps);
        Bitrate2Combo.SelectedIndex = BitrateIndex(settings.Bitrate2Kbps);

        ResolutionCombo.Items.Add("1280 × 720 (720p, recommended)");
        ResolutionCombo.Items.Add("1920 × 1080 (1080p)");
        ResolutionCombo.SelectedIndex = settings.OutputHeight >= 1080 ? 1 : 0;

        foreach (var theme in ThemeManager.Names)
            ThemeCombo.Items.Add(theme);
        ThemeCombo.SelectedIndex = Math.Max(0, Array.IndexOf(ThemeManager.Names, settings.ThemeName));

        CheckUpdatesCheck.IsChecked = settings.CheckUpdatesOnStartup;
        _initializing = false;
    }

    private static int PresetIndex(string name)
    {
        for (int i = 0; i < PlatformPresets.Length; i++)
            if (PlatformPresets[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return i;
        return PlatformPresets.Length - 1;
    }

    private static int BitrateIndex(int kbps)
    {
        int index = Array.IndexOf(BitrateOptions, kbps);
        return index >= 0 ? index : 4; // 4500 kbps default
    }

    private void PlatformCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || PlatformCombo.SelectedIndex < 0)
            return;
        var url = PlatformPresets[PlatformCombo.SelectedIndex].Url;
        if (url.Length > 0)
            RtmpUrlBox.Text = url;
    }

    private void Platform2Combo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || Platform2Combo.SelectedIndex < 0)
            return;
        var url = PlatformPresets[Platform2Combo.SelectedIndex].Url;
        if (url.Length > 0)
            Rtmp2UrlBox.Text = url;
    }

    private void ShowKeyCheck_Changed(object sender, RoutedEventArgs e) =>
        ToggleKeyVisibility(ShowKeyCheck, RtmpKeyBox, RtmpKeyVisibleBox);

    private void ShowKey2Check_Changed(object sender, RoutedEventArgs e) =>
        ToggleKeyVisibility(ShowKey2Check, Rtmp2KeyBox, Rtmp2KeyVisibleBox);

    private static void ToggleKeyVisibility(CheckBox check, PasswordBox password, TextBox visible)
    {
        if (check.IsChecked == true)
        {
            visible.Text = password.Password;
            visible.Visibility = Visibility.Visible;
            password.Visibility = Visibility.Collapsed;
        }
        else
        {
            password.Password = visible.Text;
            password.Visibility = Visibility.Visible;
            visible.Visibility = Visibility.Collapsed;
        }
    }

    private string CurrentKey => ShowKeyCheck.IsChecked == true
        ? RtmpKeyVisibleBox.Text : RtmpKeyBox.Password;
    private string CurrentKey2 => ShowKey2Check.IsChecked == true
        ? Rtmp2KeyVisibleBox.Text : Rtmp2KeyBox.Password;

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the folder for MP4 recordings",
            Multiselect = false,
        };
        if (Directory.Exists(RecordFolderBox.Text))
            dialog.InitialDirectory = RecordFolderBox.Text;
        if (dialog.ShowDialog(this) == true)
            RecordFolderBox.Text = dialog.FolderName;
    }

    private async void CheckFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        FfmpegStatusText.Text = "Checking…";
        var version = await Task.Run(FfmpegLocator.GetVersion);
        FfmpegStatusText.Text = version ?? "ffmpeg.exe not found next to VMax.exe or on PATH.";
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_main != null)
            await _main.CheckForUpdatesAsync(manual: true);
    }

    private static bool ValidRtmpUrl(string url) =>
        url.Length == 0 ||
        url.StartsWith("rtmp://", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("rtmps://", StringComparison.OrdinalIgnoreCase);

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var url = RtmpUrlBox.Text.Trim();
        var url2 = Rtmp2UrlBox.Text.Trim();
        if (!ValidRtmpUrl(url) || !ValidRtmpUrl(url2))
        {
            ErrorText.Text = "Server URLs must start with rtmp:// or rtmps:// (or be left empty).";
            return;
        }

        var folder = RecordFolderBox.Text.Trim();
        if (folder.Length == 0)
        {
            ErrorText.Text = "Choose a folder for MP4 recordings.";
            return;
        }
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            ErrorText.Text = $"Could not create the record folder: {ex.Message}";
            return;
        }

        int previousHeight = _settings.OutputHeight;
        _settings.RtmpUrl = url;
        _settings.RtmpKey = CurrentKey.Trim();
        _settings.Rtmp2Url = url2;
        _settings.Rtmp2Key = CurrentKey2.Trim();
        _settings.PlatformPreset = PlatformPresets[Math.Max(0, PlatformCombo.SelectedIndex)].Name;
        _settings.Platform2Preset = PlatformPresets[Math.Max(0, Platform2Combo.SelectedIndex)].Name;
        _settings.RecordFolder = folder;
        if (BitrateCombo.SelectedIndex >= 0)
            _settings.BitrateKbps = BitrateOptions[BitrateCombo.SelectedIndex];
        if (Bitrate2Combo.SelectedIndex >= 0)
            _settings.Bitrate2Kbps = BitrateOptions[Bitrate2Combo.SelectedIndex];
        _settings.OutputHeight = ResolutionCombo.SelectedIndex == 1 ? 1080 : 720;
        if (ThemeCombo.SelectedIndex >= 0)
            _settings.ThemeName = ThemeManager.Names[ThemeCombo.SelectedIndex];
        _settings.CheckUpdatesOnStartup = CheckUpdatesCheck.IsChecked == true;
        _settings.Save();

        if (_settings.OutputHeight != previousHeight)
        {
            MessageBox.Show(this,
                $"Program resolution set to {_settings.OutputHeight}p. " +
                "Restart VMax to apply it (inputs and settings are preserved).",
                "VMax — Resolution", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
