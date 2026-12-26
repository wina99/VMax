using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VMax.Services;

namespace VMax.Views;

/// <summary>
/// Virtual Output: a borderless fullscreen window showing only the Program
/// feed, so Zoom/Teams/OBS can capture it as a window/screen source. This
/// is deliberately not a registered DirectShow virtual camera (that needs a
/// native driver); the UDP clean feed covers network capture instead.
/// Esc or double-click exits fullscreen/closes.
/// </summary>
public sealed class CleanFeedWindow : Window
{
    public CleanFeedWindow(WriteableBitmap programBitmap, MonitorInfo? monitor)
    {
        Title = "VMax Virtual Output";
        Background = Brushes.Black;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = true;
        Content = new Image { Source = programBitmap, Stretch = Stretch.Uniform };
        if (monitor != null)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = monitor.X;
            Top = monitor.Y;
            Width = monitor.Width;
            Height = monitor.Height;
        }
        else
        {
            WindowState = WindowState.Maximized;
        }
        Topmost = false;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
        MouseDoubleClick += (_, _) => Close();
    }
}
