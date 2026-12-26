using System.IO;
using System.Windows;
using Microsoft.Win32;
using VMax.Services;

namespace VMax.Views;

public partial class SettingsWindow : Window
{
    private static readonly int[] BitrateOptions = { 2500, 3000, 3500, 4000, 4500, 5000, 6000 };

    private readonly AppSettings _settings;

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        RtmpUrlBox.Text = settings.RtmpUrl;
        RtmpKeyBox.Password = settings.RtmpKey;
        RtmpKeyVisibleBox.Text = settings.RtmpKey;
        RecordFolderBox.Text = settings.RecordFolder;

        foreach (var bitrate in BitrateOptions)
            BitrateCombo.Items.Add($"{bitrate} kbps");
        int index = Array.IndexOf(BitrateOptions, settings.BitrateKbps);
        BitrateCombo.SelectedIndex = index >= 0 ? index : 4; // 4500 kbps default
    }

    private void ShowKeyCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (ShowKeyCheck.IsChecked == true)
        {
            RtmpKeyVisibleBox.Text = RtmpKeyBox.Password;
            RtmpKeyVisibleBox.Visibility = Visibility.Visible;
            RtmpKeyBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            RtmpKeyBox.Password = RtmpKeyVisibleBox.Text;
            RtmpKeyBox.Visibility = Visibility.Visible;
            RtmpKeyVisibleBox.Visibility = Visibility.Collapsed;
        }
    }

    private string CurrentKey =>
        ShowKeyCheck.IsChecked == true ? RtmpKeyVisibleBox.Text : RtmpKeyBox.Password;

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

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var url = RtmpUrlBox.Text.Trim();
        if (url.Length > 0 &&
            !url.StartsWith("rtmp://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("rtmps://", StringComparison.OrdinalIgnoreCase))
        {
            ErrorText.Text = "The server URL must start with rtmp:// or rtmps:// (or be left empty).";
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

        _settings.RtmpUrl = url;
        _settings.RtmpKey = CurrentKey.Trim();
        _settings.RecordFolder = folder;
        if (BitrateCombo.SelectedIndex >= 0)
            _settings.BitrateKbps = BitrateOptions[BitrateCombo.SelectedIndex];
        _settings.Save();

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
