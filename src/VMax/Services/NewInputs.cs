using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using OpenCvSharp;
using GdiBitmap = System.Drawing.Bitmap;
using GdiColor = System.Drawing.Color;
using GdiGraphics = System.Drawing.Graphics;
using GdiRectangle = System.Drawing.Rectangle;

namespace VMax.Services;

/// <summary>
/// Presentation / slides input: a folder of images (PNG/JPG/BMP) or a .pptx
/// file (its embedded slide media images are extracted in filename order).
/// Prev/Next navigation plus optional auto-advance. Note: .pptx extraction
/// yields the images embedded in the deck, not rendered slide layouts —
/// exporting slides as images from PowerPoint gives exact slides.
/// </summary>
public sealed class SlidesInput : InputSource
{
    private static readonly string[] ImageExtensions =
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };

    private readonly Thread _thread;
    private readonly byte[] _scratch = new byte[VideoFormat.FrameBytes];
    private readonly List<string> _slides;
    private volatile int _index;
    private volatile bool _dirty = true;
    private DateTime _lastAdvanceUtc = DateTime.UtcNow;

    public string SourcePath { get; }
    public int SlideCount => _slides.Count;
    public int CurrentSlide => _index + 1;
    public int AutoAdvanceSeconds { get; set; }

    public SlidesInput(string path, int autoAdvanceSeconds = 0, string? name = null)
        : base(name ?? DefaultName(path), InputKind.Slides)
    {
        SourcePath = path;
        AutoAdvanceSeconds = Math.Clamp(autoAdvanceSeconds, 0, 3600);
        _slides = LoadSlidePaths(path);
        if (_slides.Count == 0)
            throw new InvalidOperationException(
                $"No slide images found in:\n{path}\n\nUse a folder of PNG/JPG images or a .pptx file with embedded images.");
        _thread = new Thread(Loop) { IsBackground = true, Name = "VMax-Slides" };
        _thread.Start();
    }

    private static string DefaultName(string path) =>
        Directory.Exists(path)
            ? new DirectoryInfo(path).Name
            : Path.GetFileNameWithoutExtension(path);

    private static List<string> LoadSlidePaths(string path)
    {
        if (Directory.Exists(path))
        {
            return Directory.EnumerateFiles(path)
                .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        if (File.Exists(path) &&
            Path.GetExtension(path).Equals(".pptx", StringComparison.OrdinalIgnoreCase))
        {
            // Extract ppt/media/* images to a temp folder (filename order).
            var dir = Path.Combine(Path.GetTempPath(), "VMaxSlides",
                Math.Abs(path.GetHashCode()).ToString("X8"));
            Directory.CreateDirectory(dir);
            var result = new List<string>();
            using var zip = ZipFile.OpenRead(path);
            foreach (var entry in zip.Entries
                         .Where(e => e.FullName.StartsWith("ppt/media/", StringComparison.OrdinalIgnoreCase) &&
                                     ImageExtensions.Contains(Path.GetExtension(e.Name).ToLowerInvariant()))
                         .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                var dest = Path.Combine(dir, entry.Name);
                entry.ExtractToFile(dest, overwrite: true);
                result.Add(dest);
            }
            return result;
        }
        return new List<string>();
    }

    public void Next()
    {
        _index = (_index + 1) % _slides.Count;
        _dirty = true;
        _lastAdvanceUtc = DateTime.UtcNow;
    }

    public void Previous()
    {
        _index = (_index - 1 + _slides.Count) % _slides.Count;
        _dirty = true;
        _lastAdvanceUtc = DateTime.UtcNow;
    }

    private void Loop()
    {
        while (!Stopped)
        {
            try
            {
                if (AutoAdvanceSeconds > 0 && _slides.Count > 1 &&
                    (DateTime.UtcNow - _lastAdvanceUtc).TotalSeconds >= AutoAdvanceSeconds)
                {
                    _index = (_index + 1) % _slides.Count;
                    _dirty = true;
                    _lastAdvanceUtc = DateTime.UtcNow;
                }
                if (_dirty)
                {
                    _dirty = false;
                    using var mat = Cv2.ImRead(_slides[_index], ImreadModes.Color);
                    if (!mat.Empty())
                        PublishMat(mat, _scratch);
                }
            }
            catch
            {
                // Unreadable slide: keep the previous frame.
            }
            Thread.Sleep(50);
        }
    }

    public override SavedInput ToSavedInput() => WithEffects(new()
    {
        Kind = nameof(InputKind.Slides),
        Name = Name,
        Path = SourcePath,
        SlideIntervalSeconds = AutoAdvanceSeconds,
    });

    public override void Dispose() => Stopped = true;
}

/// <summary>One top-level window that can be captured.</summary>
public sealed record WindowInfo(IntPtr Handle, string Title)
{
    public string DisplayName => Title;
}

public static class WindowEnumerator
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    public static List<WindowInfo> GetWindows()
    {
        var windows = new List<WindowInfo>();
        uint ownPid = (uint)Environment.ProcessId;
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd))
                return true;
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == ownPid)
                return true; // never capture VMax itself (feedback loop)
            var sb = new StringBuilder(256);
            if (GetWindowText(hWnd, sb, sb.Capacity) <= 0)
                return true;
            var title = sb.ToString().Trim();
            if (title.Length == 0)
                return true;
            windows.Add(new WindowInfo(hWnd, title));
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    public static WindowInfo? FindByTitle(string title) =>
        GetWindows().FirstOrDefault(w =>
            w.Title.Equals(title, StringComparison.OrdinalIgnoreCase)) ??
        GetWindows().FirstOrDefault(w =>
            w.Title.Contains(title, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Window capture via PrintWindow (PW_RENDERFULLCONTENT), letterboxed to the
/// program format at ~30 fps. Works even when the window is partly covered;
/// minimized windows keep their last frame.
/// </summary>
public sealed class WindowInput : InputSource
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RectStruct rect);
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint flags);
    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    private const uint PwRenderFullContent = 0x00000002;

    private readonly Thread _thread;
    private readonly byte[] _scratch = new byte[VideoFormat.FrameBytes];

    public IntPtr Handle { get; }
    public string WindowTitle { get; }

    public WindowInput(WindowInfo window, string? name = null)
        : base(name ?? Truncate(window.Title, 32), InputKind.Window)
    {
        Handle = window.Handle;
        WindowTitle = window.Title;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "VMax-Window" };
        _thread.Start();
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "…";

    private void CaptureLoop()
    {
        using var canvas = new GdiBitmap(VideoFormat.Width, VideoFormat.Height,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var canvasGraphics = GdiGraphics.FromImage(canvas);
        canvasGraphics.InterpolationMode =
            System.Drawing.Drawing2D.InterpolationMode.Bilinear;
        var clock = Stopwatch.StartNew();

        while (!Stopped)
        {
            long frameStart = clock.ElapsedMilliseconds;
            try
            {
                if (IsWindow(Handle) && GetWindowRect(Handle, out var rect))
                {
                    int w = rect.Right - rect.Left;
                    int h = rect.Bottom - rect.Top;
                    if (w > 16 && h > 16)
                    {
                        using var source = new GdiBitmap(w, h,
                            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        using (var g = GdiGraphics.FromImage(source))
                        {
                            var hdc = g.GetHdc();
                            try { PrintWindow(Handle, hdc, PwRenderFullContent); }
                            finally { g.ReleaseHdc(hdc); }
                        }
                        double scale = Math.Min(
                            (double)VideoFormat.Width / w,
                            (double)VideoFormat.Height / h);
                        int dw = (int)Math.Round(w * scale);
                        int dh = (int)Math.Round(h * scale);
                        canvasGraphics.Clear(GdiColor.Black);
                        canvasGraphics.DrawImage(source, new GdiRectangle(
                            (VideoFormat.Width - dw) / 2, (VideoFormat.Height - dh) / 2, dw, dh));
                        var data = canvas.LockBits(
                            new GdiRectangle(0, 0, VideoFormat.Width, VideoFormat.Height),
                            System.Drawing.Imaging.ImageLockMode.ReadOnly,
                            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        try
                        {
                            int rowBytes = VideoFormat.Width * 4;
                            if (data.Stride == rowBytes)
                                Marshal.Copy(data.Scan0, _scratch, 0, VideoFormat.FrameBytes);
                            else
                                for (int row = 0; row < VideoFormat.Height; row++)
                                    Marshal.Copy(data.Scan0 + row * data.Stride, _scratch,
                                        row * rowBytes, rowBytes);
                        }
                        finally { canvas.UnlockBits(data); }
                        PublishBytes(_scratch);
                    }
                }
            }
            catch
            {
                Thread.Sleep(100);
            }
            long elapsed = clock.ElapsedMilliseconds - frameStart;
            int wait = (int)(33 - elapsed);
            if (wait > 0)
                Thread.Sleep(wait);
        }
    }

    public override SavedInput ToSavedInput() => WithEffects(new()
    {
        Kind = nameof(InputKind.Window),
        Name = Name,
        WindowTitle = WindowTitle,
    });

    public override void Dispose()
    {
        Stopped = true;
        _thread.Join(1000);
    }
}

/// <summary>
/// Network stream input (RTSP / RTMP / SRT / UDP / HTTP) decoded by the
/// bundled ffmpeg into raw BGRA frames. This is the practical IP-camera and
/// bridge path (e.g. an NDI source bridged to RTSP/SRT by another tool);
/// VMax does not claim native NDI. Reconnects automatically on drop.
/// Audio is handled separately by the VIDEO mixer channel feeder.
/// </summary>
public sealed class NetworkInput : InputSource
{
    private readonly Thread _thread;
    private Process? _process;
    private readonly object _processLock = new();

    public string Url { get; }
    public string Status { get; private set; } = "Connecting…";

    public NetworkInput(string url, string? name = null)
        : base(name ?? DefaultName(url), InputKind.Network)
    {
        Url = url.Trim();
        if (FfmpegLocator.Find() == null)
            throw new InvalidOperationException(
                "Network input needs ffmpeg.exe next to VMax.exe (included in the official installer/portable zip).");
        _thread = new Thread(DecodeLoop) { IsBackground = true, Name = "VMax-Network" };
        _thread.Start();
    }

    private static string DefaultName(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme.ToUpperInvariant()} {uri.Host}"
            : "Network Stream";

    private void DecodeLoop()
    {
        var frame = new byte[VideoFormat.FrameBytes];
        while (!Stopped)
        {
            try
            {
                Status = "Connecting…";
                var ffmpeg = FfmpegLocator.Find();
                if (ffmpeg == null)
                {
                    Status = "ffmpeg.exe not found";
                    Thread.Sleep(3000);
                    continue;
                }
                var startInfo = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                var args = startInfo.ArgumentList;
                args.Add("-hide_banner"); args.Add("-loglevel"); args.Add("error");
                args.Add("-fflags"); args.Add("nobuffer");
                args.Add("-flags"); args.Add("low_delay");
                if (Url.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("-rtsp_transport"); args.Add("tcp");
                }
                args.Add("-i"); args.Add(Url);
                args.Add("-an");
                args.Add("-vf");
                args.Add($"scale={VideoFormat.Width}:{VideoFormat.Height}:force_original_aspect_ratio=decrease," +
                         $"pad={VideoFormat.Width}:{VideoFormat.Height}:(ow-iw)/2:(oh-ih)/2,fps={VideoFormat.Fps}");
                args.Add("-f"); args.Add("rawvideo");
                args.Add("-pix_fmt"); args.Add("bgra");
                args.Add("pipe:1");

                var process = Process.Start(startInfo);
                if (process == null)
                    throw new InvalidOperationException("Could not start ffmpeg.");
                lock (_processLock)
                    _process = process;
                process.ErrorDataReceived += (_, _) => { };
                process.BeginErrorReadLine();

                var stream = process.StandardOutput.BaseStream;
                Status = "Connected";
                while (!Stopped)
                {
                    int read = 0;
                    while (read < frame.Length)
                    {
                        int n = stream.Read(frame, read, frame.Length - read);
                        if (n <= 0)
                            throw new EndOfStreamException("Stream ended.");
                        read += n;
                    }
                    PublishBytes(frame);
                }
            }
            catch
            {
                if (!Stopped)
                {
                    Status = "Reconnecting…";
                    Thread.Sleep(2000);
                }
            }
            finally
            {
                lock (_processLock)
                {
                    try
                    {
                        if (_process is { HasExited: false })
                            _process.Kill(entireProcessTree: true);
                    }
                    catch { /* already gone */ }
                    _process?.Dispose();
                    _process = null;
                }
            }
        }
    }

    public override SavedInput ToSavedInput() => WithEffects(new()
    {
        Kind = nameof(InputKind.Network),
        Name = Name,
        Url = Url,
    });

    public override void Dispose()
    {
        Stopped = true;
        lock (_processLock)
        {
            try
            {
                if (_process is { HasExited: false })
                    _process.Kill(entireProcessTree: true);
            }
            catch { /* already gone */ }
        }
        _thread.Join(1500);
    }
}
