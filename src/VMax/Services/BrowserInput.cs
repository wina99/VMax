using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using OpenCvSharp;

namespace VMax.Services;

/// <summary>
/// Browser input powered by WebView2 (evergreen runtime, preinstalled on
/// Windows 11 and most Windows 10). The WebView2 control lives in a hidden
/// off-screen host in the main window at program-format size; frames are
/// captured with CapturePreviewAsync ~8 times per second (web content such
/// as lower-third generators, dashboards and scoreboards is mostly static;
/// video in the page will look steppy — use a Video/Network input for that).
/// Must be constructed on the UI thread.
/// </summary>
public sealed class BrowserInput : InputSource
{
    private readonly DispatcherTimer _captureTimer;
    private readonly byte[] _scratch = new byte[VideoFormat.FrameBytes];
    private bool _capturing;
    private bool _initialized;

    public WebView2 Control { get; }
    public string Url { get; private set; }
    public string Status { get; private set; } = "Starting browser…";

    /// <summary>Raised on the UI thread when the browser reports an error.</summary>
    public event Action<string>? ErrorOccurred;

    public BrowserInput(string url, string? name = null)
        : base(name ?? DefaultName(url), InputKind.Browser)
    {
        Url = NormalizeUrl(url);
        Control = new WebView2
        {
            Width = VideoFormat.Width,
            Height = VideoFormat.Height,
            DefaultBackgroundColor = System.Drawing.Color.Black,
        };
        _captureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(125) };
        _captureTimer.Tick += async (_, _) => await CaptureFrameAsync();
        _ = InitializeAsync();
    }

    private static string DefaultName(string url) =>
        Uri.TryCreate(NormalizeUrl(url), UriKind.Absolute, out var uri)
            ? uri.Host
            : "Browser";

    public static string NormalizeUrl(string url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0)
            return "about:blank";
        if (!url.Contains("://", StringComparison.Ordinal) &&
            !url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;
        return url;
    }

    private async Task InitializeAsync()
    {
        try
        {
            var userDataFolder = Path.Combine(AppSettings.ConfigDirectory, "WebView2");
            Directory.CreateDirectory(userDataFolder);
            var environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await Control.EnsureCoreWebView2Async(environment);
            Control.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Control.CoreWebView2.Settings.IsStatusBarEnabled = false;
            Control.CoreWebView2.NavigationCompleted += (_, e) =>
            {
                Status = e.IsSuccess ? "Loaded" : $"Load failed ({e.WebErrorStatus})";
                Url = Control.Source?.ToString() ?? Url;
            };
            _initialized = true;
            Control.CoreWebView2.Navigate(Url);
            Status = "Loading…";
            _captureTimer.Start();
        }
        catch (Exception ex)
        {
            Status = "WebView2 runtime unavailable";
            ErrorOccurred?.Invoke(
                "The browser input needs the Microsoft Edge WebView2 runtime, " +
                "which could not be started on this PC.\n\n" + ex.Message +
                "\n\nInstall it free from Microsoft (search \"WebView2 runtime download\"), then re-add the browser input.");
        }
    }

    public void Navigate(string url)
    {
        Url = NormalizeUrl(url);
        Name = DefaultName(url);
        if (_initialized && Control.CoreWebView2 != null)
        {
            Status = "Loading…";
            Control.CoreWebView2.Navigate(Url);
        }
    }

    public void Reload()
    {
        if (_initialized && Control.CoreWebView2 != null)
        {
            Status = "Reloading…";
            Control.CoreWebView2.Reload();
        }
    }

    private async Task CaptureFrameAsync()
    {
        if (_capturing || Stopped || !_initialized || Control.CoreWebView2 == null)
            return;
        _capturing = true;
        try
        {
            using var stream = new MemoryStream();
            await Control.CoreWebView2.CapturePreviewAsync(
                CoreWebView2CapturePreviewImageFormat.Png, stream);
            if (stream.Length == 0)
                return;
            using var mat = Cv2.ImDecode(stream.ToArray(), ImreadModes.Color);
            if (!mat.Empty())
                PublishMat(mat, _scratch);
        }
        catch
        {
            // Navigation in progress / control tearing down: skip this frame.
        }
        finally
        {
            _capturing = false;
        }
    }

    public override SavedInput ToSavedInput() => WithEffects(new()
    {
        Kind = nameof(InputKind.Browser),
        Name = Name,
        Url = Url,
    });

    public override void Dispose()
    {
        Stopped = true;
        _captureTimer.Stop();
        try
        {
            if (Control.Parent is Panel panel)
                panel.Children.Remove(Control);
            Control.Dispose();
        }
        catch
        {
            // Already disposed with the window.
        }
    }
}
