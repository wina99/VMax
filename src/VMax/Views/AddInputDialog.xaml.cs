using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using VMax.Services;

namespace VMax.Views;

public partial class AddInputDialog : Window
{
    private List<MonitorInfo> _monitors = new();
    private List<int> _cameraIndices = new();
    private List<WindowInfo> _windows = new();

    public AddInputDialog()
    {
        InitializeComponent();

        _monitors = MonitorEnumerator.GetMonitors();
        foreach (var monitor in _monitors)
            MonitorList.Items.Add(monitor.DisplayName);
        int primary = _monitors.FindIndex(m => m.IsPrimary);
        MonitorList.SelectedIndex = primary >= 0 ? primary : 0;

        RefreshWindows();
        SelectTab(InputKind.Camera);
        _ = RefreshCamerasAsync();
    }

    public InputKind SelectedKind { get; private set; } = InputKind.Camera;
    public int CameraIndex { get; private set; }
    public string FilePath { get; private set; } = "";
    public string Url { get; private set; } = "";
    public MonitorInfo? SelectedMonitor { get; private set; }
    public WindowInfo? SelectedWindow { get; private set; }
    public bool Loop => LoopCheck.IsChecked == true;
    public int SlideIntervalSeconds { get; private set; }
    public string MobileName { get; private set; } = "";

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } &&
            Enum.TryParse<InputKind>(tag, out var kind))
        {
            SelectTab(kind);
        }
    }

    private void SelectTab(InputKind kind)
    {
        SelectedKind = kind;
        CameraPanel.Visibility = kind == InputKind.Camera ? Visibility.Visible : Visibility.Collapsed;
        MobilePanel.Visibility = kind == InputKind.Mobile ? Visibility.Visible : Visibility.Collapsed;
        VideoPanel.Visibility = kind == InputKind.VideoFile ? Visibility.Visible : Visibility.Collapsed;
        ScreenPanel.Visibility = kind == InputKind.Screen ? Visibility.Visible : Visibility.Collapsed;
        ImagePanel.Visibility = kind == InputKind.Image ? Visibility.Visible : Visibility.Collapsed;
        BrowserPanel.Visibility = kind == InputKind.Browser ? Visibility.Visible : Visibility.Collapsed;
        SlidesPanel.Visibility = kind == InputKind.Slides ? Visibility.Visible : Visibility.Collapsed;
        WindowPanel.Visibility = kind == InputKind.Window ? Visibility.Visible : Visibility.Collapsed;
        NetworkPanel.Visibility = kind == InputKind.Network ? Visibility.Visible : Visibility.Collapsed;

        var tabs = new (Button Button, InputKind Kind)[]
        {
            (CameraTab, InputKind.Camera), (MobileTab, InputKind.Mobile),
            (VideoTab, InputKind.VideoFile),
            (ScreenTab, InputKind.Screen), (ImageTab, InputKind.Image),
            (BrowserTab, InputKind.Browser), (SlidesTab, InputKind.Slides),
            (WindowTab, InputKind.Window), (NetworkTab, InputKind.Network),
        };
        foreach (var (button, tabKind) in tabs)
        {
            bool active = tabKind == kind;
            button.Background = active
                ? (Brush)FindResource("PreviewBrush")
                : (Brush)FindResource("PanelAltBrush");
            button.Foreground = active
                ? Brushes.White
                : (Brush)FindResource("TextBrush");
        }
        ErrorText.Text = "";
    }

    private async void RefreshCameras_Click(object sender, RoutedEventArgs e) =>
        await RefreshCamerasAsync();

    private async Task RefreshCamerasAsync()
    {
        CameraStatusText.Text = "Scanning for cameras…";
        CameraList.Items.Clear();
        _cameraIndices = await Task.Run(CameraInput.ProbeCameraIndices);
        foreach (var index in _cameraIndices)
            CameraList.Items.Add($"Camera {index + 1}");
        if (_cameraIndices.Count > 0)
        {
            CameraList.SelectedIndex = 0;
            CameraStatusText.Text = $"{_cameraIndices.Count} device(s) found.";
        }
        else
        {
            CameraStatusText.Text = "No camera found. Connect a webcam or capture card, then Refresh.";
        }
    }

    private void RefreshWindows_Click(object sender, RoutedEventArgs e) => RefreshWindows();

    private void RefreshWindows()
    {
        _windows = WindowEnumerator.GetWindows();
        WindowList.Items.Clear();
        foreach (var window in _windows)
            WindowList.Items.Add(window.Title);
        if (_windows.Count > 0)
            WindowList.SelectedIndex = 0;
        WindowStatusText.Text = $"{_windows.Count} window(s) found.";
    }

    private void BrowseVideo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a video file",
            Filter = "Video files (*.mp4;*.mkv;*.mov;*.avi;*.webm;*.m4v)|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.m4v|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true)
            VideoPathBox.Text = dialog.FileName;
    }

    private void BrowseImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose an image / logo file",
            Filter = "Image files (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true)
            ImagePathBox.Text = dialog.FileName;
    }

    private void BrowseSlidesFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the folder of slide images",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true)
            SlidesPathBox.Text = dialog.FolderName;
    }

    private void BrowsePptx_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a PowerPoint file",
            Filter = "PowerPoint (*.pptx)|*.pptx|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true)
            SlidesPathBox.Text = dialog.FileName;
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        switch (SelectedKind)
        {
            case InputKind.Camera:
                if (CameraList.SelectedIndex < 0)
                {
                    ErrorText.Text = "Select a camera first (or connect one and click Refresh).";
                    return;
                }
                CameraIndex = _cameraIndices[CameraList.SelectedIndex];
                break;
            case InputKind.Mobile:
                MobileName = MobileNameBox.Text.Trim();
                break;
            case InputKind.VideoFile:
                if (string.IsNullOrWhiteSpace(VideoPathBox.Text))
                {
                    ErrorText.Text = "Choose a video file first.";
                    return;
                }
                FilePath = VideoPathBox.Text;
                break;
            case InputKind.Screen:
                if (MonitorList.SelectedIndex < 0)
                {
                    ErrorText.Text = "Select a monitor first.";
                    return;
                }
                SelectedMonitor = _monitors[MonitorList.SelectedIndex];
                break;
            case InputKind.Image:
                if (string.IsNullOrWhiteSpace(ImagePathBox.Text))
                {
                    ErrorText.Text = "Choose an image file first.";
                    return;
                }
                FilePath = ImagePathBox.Text;
                break;
            case InputKind.Browser:
                if (string.IsNullOrWhiteSpace(BrowserUrlBox.Text))
                {
                    ErrorText.Text = "Enter a web page URL first.";
                    return;
                }
                Url = BrowserInput.NormalizeUrl(BrowserUrlBox.Text);
                break;
            case InputKind.Slides:
                if (string.IsNullOrWhiteSpace(SlidesPathBox.Text) ||
                    (!Directory.Exists(SlidesPathBox.Text) && !File.Exists(SlidesPathBox.Text)))
                {
                    ErrorText.Text = "Choose a slides folder or .pptx file first.";
                    return;
                }
                FilePath = SlidesPathBox.Text;
                SlideIntervalSeconds = int.TryParse(SlideIntervalBox.Text.Trim(), out var secs)
                    ? Math.Clamp(secs, 0, 3600)
                    : 0;
                break;
            case InputKind.Window:
                if (WindowList.SelectedIndex < 0)
                {
                    ErrorText.Text = "Select a window first (or click Refresh).";
                    return;
                }
                SelectedWindow = _windows[WindowList.SelectedIndex];
                break;
            case InputKind.Network:
                var url = NetworkUrlBox.Text.Trim();
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("rtsp" or "rtmp" or "rtmps" or "srt" or "udp" or "http" or "https"))
                {
                    ErrorText.Text = "Enter a stream URL starting with rtsp://, rtmp://, srt:// or udp://.";
                    return;
                }
                Url = url;
                break;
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
