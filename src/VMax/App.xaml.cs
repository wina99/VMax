using System.Windows;
using VMax.Services;

namespace VMax;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Output format + theme must be set before the main window (and its
        // frame buffers / inputs) are created.
        var settings = AppSettings.Load();
        VideoFormat.SetOutputHeight(settings.OutputHeight);
        ThemeManager.Apply(settings.ThemeName);
        new MainWindow().Show();
    }
}
