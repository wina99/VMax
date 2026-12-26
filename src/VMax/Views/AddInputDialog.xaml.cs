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

    public AddInputDialog()
    {
        InitializeComponent();

        _monitors = MonitorEnumerator.GetMonitors();
        foreach (var monitor in _monitors)
            MonitorList.Items.Add(monitor.DisplayName);
        int primary = _monitors.FindIndex(m => m.IsPrimary);
        MonitorList.SelectedIndex = primary >= 0 ? primary : 0;

        SelectTab(InputKind.Camera);
        _ = RefreshCamerasAsync();
    }

    public InputKind SelectedKind { get; private set; } = InputKind.Camera;
    public int CameraIndex { get; private set; }
    public string FilePath { get; private set; } = "";
    public MonitorInfo? SelectedMonitor { get; private set; }
    public bool Loop => LoopCheck.IsChecked == true;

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
        VideoPanel.Visibility = kind == InputKind.VideoFile ? Visibility.Visible : Visibility.Collapsed;
        ScreenPanel.Visibility = kind == InputKind.Screen ? Visibility.Visible : Visibility.Collapsed;
        ImagePanel.Visibility = kind == InputKind.Image ? Visibility.Visible : Visibility.Collapsed;

        var active = (Brush)FindResource("PreviewBrush");
        var inactive = (Brush)FindResource("PanelAltBrush");
        CameraTab.Background = kind == InputKind.Camera ? active : inactive;
        VideoTab.Background = kind == InputKind.VideoFile ? active : inactive;
        ScreenTab.Background = kind == InputKind.Screen ? active : inactive;
        ImageTab.Background = kind == InputKind.Image ? active : inactive;
        CameraTab.Foreground = kind == InputKind.Camera ? Brushes.White : (Brush)FindResource("TextBrush");
        VideoTab.Foreground = kind == InputKind.VideoFile ? Brushes.White : (Brush)FindResource("TextBrush");
        ScreenTab.Foreground = kind == InputKind.Screen ? Brushes.White : (Brush)FindResource("TextBrush");
        ImageTab.Foreground = kind == InputKind.Image ? Brushes.White : (Brush)FindResource("TextBrush");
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
