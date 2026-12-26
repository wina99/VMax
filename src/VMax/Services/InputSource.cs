using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using OpenCvSharp;
using GdiBitmap = System.Drawing.Bitmap;
using GdiColor = System.Drawing.Color;
using GdiGraphics = System.Drawing.Graphics;
using GdiRectangle = System.Drawing.Rectangle;
using GdiSize = System.Drawing.Size;

namespace VMax.Services;

/// <summary>
/// Program format: 1280x720 (default) or 1920x1080, 30 fps, chosen in
/// Settings and applied at startup (before any input/buffer is allocated).
/// </summary>
public static class VideoFormat
{
    public static int Width { get; private set; } = 1280;
    public static int Height { get; private set; } = 720;
    public const int Fps = 30;
    public static int FrameBytes => Width * Height * 4; // BGRA
    public const int ThumbWidth = 320;
    public const int ThumbHeight = 180;
    public const int ThumbBytes = ThumbWidth * ThumbHeight * 4;
    /// <summary>Graphics layout scale relative to the 720p design size.</summary>
    public static double Scale => Height / 720.0;

    public static void SetOutputHeight(int height)
    {
        if (height >= 1080) { Width = 1920; Height = 1080; }
        else { Width = 1280; Height = 720; }
    }
}

public enum InputKind
{
    Camera,
    VideoFile,
    Screen,
    Image,
    Browser,
    Slides,
    Window,
    Network,
    Mobile,
}

/// <summary>
/// Base class for every input. Each input owns a background thread (except
/// still images) that keeps <see cref="_frame"/> filled with the latest
/// 1280x720 BGRA frame, letterboxed. The UI/compositor only ever copies
/// frames out, so capture never blocks rendering.
/// </summary>
public abstract class InputSource : IDisposable
{
    private readonly byte[] _frame = new byte[VideoFormat.FrameBytes];
    private readonly object _frameLock = new();
    private readonly FrameConverter _converter = new();

    protected InputSource(string name, InputKind kind)
    {
        Name = name;
        Kind = kind;
    }

    public string Name { get; set; }
    public InputKind Kind { get; }

    public string TypeLabel => Kind switch
    {
        InputKind.Camera => "CAMERA",
        InputKind.VideoFile => "VIDEO",
        InputKind.Screen => "SCREEN",
        InputKind.Image => "IMAGE",
        InputKind.Browser => "BROWSER",
        InputKind.Slides => "SLIDES",
        InputKind.Window => "WINDOW",
        InputKind.Network => "NETWORK",
        InputKind.Mobile => "MOBILE",
        _ => "INPUT",
    };

    public bool HasFrame { get; private set; }
    protected volatile bool Stopped;

    // ---- Per-input effects (v0.2): chroma key + virtual set + LUT/look ----
    public bool ChromaEnabled { get; set; }
    public byte KeyColorB { get; set; } = 0x40;
    public byte KeyColorG { get; set; } = 0xB1;
    public byte KeyColorR { get; set; } = 0x00;
    public double ChromaTolerance { get; set; } = 0.25;
    public double ChromaSoftness { get; set; } = 0.15;
    public int VirtualSetIndex { get; set; } = -1;
    public string CustomBackgroundPath { get; set; } = "";
    public string LutPath { get; set; } = "";
    public string LookName { get; set; } = "None";
    public double LutIntensity { get; set; } = 1.0;

    public string KeyColorHex =>
        $"#{KeyColorR:X2}{KeyColorG:X2}{KeyColorB:X2}";

    public void SetKeyColorHex(string hex)
    {
        var h = (hex ?? "").Trim().TrimStart('#');
        if (h.Length == 6 &&
            byte.TryParse(h[..2], System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(h[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(h[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            KeyColorR = r; KeyColorG = g; KeyColorB = b;
        }
    }

    /// <summary>Copy effect settings into a SavedInput being built by a subclass.</summary>
    protected SavedInput WithEffects(SavedInput saved)
    {
        saved.ChromaEnabled = ChromaEnabled;
        saved.KeyColorHex = KeyColorHex;
        saved.ChromaTolerance = ChromaTolerance;
        saved.ChromaSoftness = ChromaSoftness;
        saved.VirtualSetIndex = VirtualSetIndex;
        saved.CustomBackgroundPath = CustomBackgroundPath;
        saved.LutPath = LutPath;
        saved.LookName = LookName;
        saved.LutIntensity = LutIntensity;
        return saved;
    }

    public void ApplySavedEffects(SavedInput saved)
    {
        ChromaEnabled = saved.ChromaEnabled;
        SetKeyColorHex(saved.KeyColorHex);
        ChromaTolerance = Math.Clamp(saved.ChromaTolerance, 0, 1);
        ChromaSoftness = Math.Clamp(saved.ChromaSoftness, 0, 1);
        VirtualSetIndex = saved.VirtualSetIndex;
        CustomBackgroundPath = saved.CustomBackgroundPath ?? "";
        LutPath = saved.LutPath ?? "";
        LookName = string.IsNullOrEmpty(saved.LookName) ? "None" : saved.LookName;
        LutIntensity = Math.Clamp(saved.LutIntensity, 0, 1);
    }

    /// <summary>Copy the latest full frame (BGRA 1280x720) into dest.</summary>
    public void CopyFrameTo(byte[] dest)
    {
        lock (_frameLock)
        {
            if (HasFrame)
                Buffer.BlockCopy(_frame, 0, dest, 0, VideoFormat.FrameBytes);
            else
                Array.Clear(dest, 0, VideoFormat.FrameBytes);
        }
    }

    /// <summary>Copy a 320x180 nearest-neighbour thumbnail into dest.</summary>
    public void CopyThumbnailTo(byte[] dest)
    {
        lock (_frameLock)
        {
            if (!HasFrame)
            {
                Array.Clear(dest, 0, VideoFormat.ThumbBytes);
                return;
            }
            int stepX = VideoFormat.Width / VideoFormat.ThumbWidth;
            int stepY = VideoFormat.Height / VideoFormat.ThumbHeight;
            for (int y = 0; y < VideoFormat.ThumbHeight; y++)
            {
                int srcRow = y * stepY * VideoFormat.Width * 4;
                int dstRow = y * VideoFormat.ThumbWidth * 4;
                for (int x = 0; x < VideoFormat.ThumbWidth; x++)
                {
                    int s = srcRow + x * stepX * 4;
                    int d = dstRow + x * 4;
                    dest[d] = _frame[s];
                    dest[d + 1] = _frame[s + 1];
                    dest[d + 2] = _frame[s + 2];
                    dest[d + 3] = 255;
                }
            }
        }
    }

    /// <summary>Convert an OpenCV frame to letterboxed BGRA and publish it. Capture-thread only.</summary>
    protected void PublishMat(Mat src, byte[] scratch)
    {
        _converter.Convert(src, scratch);
        lock (_frameLock)
        {
            Buffer.BlockCopy(scratch, 0, _frame, 0, VideoFormat.FrameBytes);
            HasFrame = true;
        }
    }

    /// <summary>Publish an already-converted BGRA 1280x720 frame.</summary>
    protected void PublishBytes(byte[] src)
    {
        lock (_frameLock)
        {
            Buffer.BlockCopy(src, 0, _frame, 0, VideoFormat.FrameBytes);
            HasFrame = true;
        }
    }

    public abstract SavedInput ToSavedInput();
    public abstract void Dispose();

    /// <summary>Reusable Mats so per-frame conversion does not allocate native memory.</summary>
    private sealed class FrameConverter : IDisposable
    {
        private readonly Mat _canvas = new(VideoFormat.Height, VideoFormat.Width, MatType.CV_8UC4);
        private readonly Mat _resized = new();
        private readonly Mat _bgra = new();

        public void Convert(Mat src, byte[] dest)
        {
            _canvas.SetTo(new Scalar(0, 0, 0, 255));
            if (!src.Empty() && src.Width > 0 && src.Height > 0)
            {
                double scale = Math.Min(
                    (double)VideoFormat.Width / src.Width,
                    (double)VideoFormat.Height / src.Height);
                int w = Math.Max(2, (int)Math.Round(src.Width * scale));
                int h = Math.Max(2, (int)Math.Round(src.Height * scale));
                if (w % 2 != 0) w--;
                if (h % 2 != 0) h--;

                Cv2.Resize(src, _resized, new Size(w, h), 0, 0, InterpolationFlags.Linear);
                switch (_resized.Channels())
                {
                    case 4:
                        _resized.CopyTo(_bgra);
                        break;
                    case 1:
                        Cv2.CvtColor(_resized, _bgra, ColorConversionCodes.GRAY2BGRA);
                        break;
                    default:
                        Cv2.CvtColor(_resized, _bgra, ColorConversionCodes.BGR2BGRA);
                        break;
                }

                int x = (VideoFormat.Width - w) / 2;
                int y = (VideoFormat.Height - h) / 2;
                using var roi = new Mat(_canvas, new Rect(x, y, w, h));
                _bgra.CopyTo(roi);
            }

            long step = _canvas.Step();
            if (step == VideoFormat.Width * 4)
            {
                Marshal.Copy(_canvas.Data, dest, 0, VideoFormat.FrameBytes);
            }
            else
            {
                for (int row = 0; row < VideoFormat.Height; row++)
                {
                    Marshal.Copy(_canvas.Data + (nint)(row * step), dest,
                        row * VideoFormat.Width * 4, VideoFormat.Width * 4);
                }
            }
        }

        public void Dispose()
        {
            _canvas.Dispose();
            _resized.Dispose();
            _bgra.Dispose();
        }
    }
}

/// <summary>Webcam / USB capture card via OpenCV (DirectShow first, then default backend).</summary>
public sealed class CameraInput : InputSource
{
    private readonly VideoCapture _capture;
    private readonly Thread _thread;
    private readonly byte[] _scratch = new byte[VideoFormat.FrameBytes];

    public int CameraIndex { get; }

    public CameraInput(int cameraIndex, string? name = null)
        : base(name ?? $"Camera {cameraIndex + 1}", InputKind.Camera)
    {
        CameraIndex = cameraIndex;
        _capture = OpenCamera(cameraIndex)
            ?? throw new InvalidOperationException(
                $"Could not open camera {cameraIndex + 1}. It may be in use by another app.");
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = $"VMax-Camera{cameraIndex}" };
        _thread.Start();
    }

    private static VideoCapture? OpenCamera(int index)
    {
        foreach (var api in new[] { VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.ANY })
        {
            try
            {
                var cap = new VideoCapture(index, api);
                if (cap.IsOpened())
                {
                    cap.Set(VideoCaptureProperties.FrameWidth, VideoFormat.Width);
                    cap.Set(VideoCaptureProperties.FrameHeight, VideoFormat.Height);
                    cap.Set(VideoCaptureProperties.Fps, VideoFormat.Fps);
                    return cap;
                }
                cap.Dispose();
            }
            catch
            {
                // Try the next backend.
            }
        }
        return null;
    }

    /// <summary>Probe indices 0-4 and return the ones that open. Runs on a background thread in the UI.</summary>
    public static List<int> ProbeCameraIndices()
    {
        var found = new List<int>();
        for (int i = 0; i <= 4; i++)
        {
            try
            {
                using var cap = new VideoCapture(i, VideoCaptureAPIs.DSHOW);
                if (cap.IsOpened())
                    found.Add(i);
            }
            catch
            {
                // Index not present.
            }
        }
        if (found.Count == 0)
        {
            try
            {
                using var cap = new VideoCapture(0, VideoCaptureAPIs.ANY);
                if (cap.IsOpened())
                    found.Add(0);
            }
            catch
            {
                // No camera at all.
            }
        }
        return found;
    }

    private void CaptureLoop()
    {
        using var mat = new Mat();
        while (!Stopped)
        {
            try
            {
                if (_capture.Read(mat) && !mat.Empty())
                {
                    PublishMat(mat, _scratch);
                }
                else
                {
                    Thread.Sleep(33); // device hiccup / unplugged: keep last frame
                }
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }

    public override SavedInput ToSavedInput() => WithEffects(new()
    {
        Kind = nameof(InputKind.Camera),
        Name = Name,
        CameraIndex = CameraIndex,
    });

    public override void Dispose()
    {
        Stopped = true;
        _thread.Join(1000);
        _capture.Dispose();
    }
}

/// <summary>
/// Video file (MP4/MKV/MOV/...) decoded by OpenCV, played in real time on its
/// own thread. Supports play/pause, loop and restart (auto-restart when the
/// input is cut to Program is driven by the main window).
/// </summary>
public sealed class VideoFileInput : InputSource
{
    private readonly VideoCapture _capture;
    private readonly Thread _thread;
    private readonly byte[] _scratch = new byte[VideoFormat.FrameBytes];
    private volatile bool _playing = true;
    private volatile bool _restartRequested;
    private volatile bool _clockResetRequested = true;
    private double _currentFrame;

    public string FilePath { get; }
    public double Fps { get; }
    public bool Loop { get; set; }

    public bool IsPlaying => _playing;
    public double PositionSeconds => Fps > 0 ? _currentFrame / Fps : 0;

    /// <summary>Raised (on the video thread) when playback loops back to the start.</summary>
    public event Action<VideoFileInput>? Looped;
    /// <summary>Raised (on the video thread) when playback ends without looping.</summary>
    public event Action<VideoFileInput>? Ended;

    public VideoFileInput(string path, bool loop = true, string? name = null)
        : base(name ?? Path.GetFileNameWithoutExtension(path), InputKind.VideoFile)
    {
        FilePath = path;
        Loop = loop;
        _capture = new VideoCapture(path);
        if (!_capture.IsOpened())
        {
            _capture.Dispose();
            throw new InvalidOperationException($"Could not open video file:\n{path}");
        }
        double fps = _capture.Get(VideoCaptureProperties.Fps);
        Fps = fps is > 1 and <= 120 ? fps : 30;
        _thread = new Thread(PlaybackLoop) { IsBackground = true, Name = "VMax-Video" };
        _thread.Start();
    }

    public void SetPlaying(bool playing)
    {
        if (playing && !_playing)
            _clockResetRequested = true;
        _playing = playing;
    }

    /// <summary>Restart from the beginning and play (used on CUT to Program).</summary>
    public void Restart()
    {
        _restartRequested = true;
        _playing = true;
    }

    private void PlaybackLoop()
    {
        using var mat = new Mat();
        var clock = Stopwatch.StartNew();
        double startFrame = 0;

        while (!Stopped)
        {
            try
            {
                if (_restartRequested)
                {
                    _restartRequested = false;
                    _capture.Set(VideoCaptureProperties.PosFrames, 0);
                    _currentFrame = 0;
                    startFrame = 0;
                    clock.Restart();
                }

                if (!_playing)
                {
                    Thread.Sleep(40);
                    continue;
                }

                if (_clockResetRequested)
                {
                    _clockResetRequested = false;
                    startFrame = _currentFrame;
                    clock.Restart();
                }

                double targetFrame = startFrame + clock.Elapsed.TotalSeconds * Fps;
                if (_currentFrame > targetFrame)
                {
                    Thread.Sleep(4); // ahead of schedule: wait for real time
                    continue;
                }
                if (targetFrame - _currentFrame > Fps)
                {
                    // More than a second behind (slow decode / system stall): seek to catch up.
                    _capture.Set(VideoCaptureProperties.PosFrames, targetFrame);
                    _currentFrame = targetFrame;
                }

                if (_capture.Read(mat) && !mat.Empty())
                {
                    PublishMat(mat, _scratch);
                    _currentFrame++;
                }
                else if (Loop)
                {
                    _capture.Set(VideoCaptureProperties.PosFrames, 0);
                    _currentFrame = 0;
                    startFrame = 0;
                    clock.Restart();
                    Looped?.Invoke(this);
                }
                else
                {
                    _playing = false;
                    Ended?.Invoke(this);
                }
            }
            catch
            {
                Thread.Sleep(50);
            }
        }
    }

    public override SavedInput ToSavedInput() => WithEffects(new()
    {
        Kind = nameof(InputKind.VideoFile),
        Name = Name,
        Path = FilePath,
        Loop = Loop,
    });

    public override void Dispose()
    {
        Stopped = true;
        _thread.Join(1000);
        _capture.Dispose();
    }
}

/// <summary>One physical monitor, as reported by EnumDisplayMonitors.</summary>
public sealed record MonitorInfo(int Index, int X, int Y, int Width, int Height, bool IsPrimary)
{
    public string DisplayName =>
        $"Monitor {Index + 1} — {Width}x{Height}{(IsPrimary ? " (Primary)" : "")}";
}

public static class MonitorEnumerator
{
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RectStruct rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfoEx
    {
        public int cbSize;
        public RectStruct rcMonitor;
        public RectStruct rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx info);

    public static List<MonitorInfo> GetMonitors()
    {
        var monitors = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr hMonitor, IntPtr hdc, ref RectStruct rect, IntPtr data) =>
            {
                var info = new MonitorInfoEx
                {
                    cbSize = Marshal.SizeOf<MonitorInfoEx>(),
                    szDevice = "",
                };
                bool primary = false;
                if (GetMonitorInfo(hMonitor, ref info))
                    primary = (info.dwFlags & 1) != 0; // MONITORINFOF_PRIMARY
                monitors.Add(new MonitorInfo(
                    monitors.Count,
                    rect.Left, rect.Top,
                    rect.Right - rect.Left, rect.Bottom - rect.Top,
                    primary));
                return true;
            },
            IntPtr.Zero);
        if (monitors.Count == 0)
            monitors.Add(new MonitorInfo(0, 0, 0, 1920, 1080, true));
        return monitors;
    }
}

/// <summary>
/// Screen capture of one monitor via GDI+ (Graphics.CopyFromScreen), scaled
/// and letterboxed to 1280x720 at ~30 fps. The mouse cursor is not captured.
/// </summary>
public sealed class ScreenInput : InputSource
{
    private readonly Thread _thread;
    private readonly byte[] _scratch = new byte[VideoFormat.FrameBytes];

    public int MonitorIndex { get; }
    public MonitorInfo Monitor { get; }

    public ScreenInput(MonitorInfo monitor, string? name = null)
        : base(name ?? $"Screen {monitor.Index + 1}", InputKind.Screen)
    {
        Monitor = monitor;
        MonitorIndex = monitor.Index;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = $"VMax-Screen{monitor.Index}" };
        _thread.Start();
    }

    private void CaptureLoop()
    {
        using var source = new GdiBitmap(Monitor.Width, Monitor.Height,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var canvas = new GdiBitmap(VideoFormat.Width, VideoFormat.Height,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var sourceGraphics = GdiGraphics.FromImage(source);
        using var canvasGraphics = GdiGraphics.FromImage(canvas);
        canvasGraphics.InterpolationMode =
            System.Drawing.Drawing2D.InterpolationMode.Bilinear;

        double scale = Math.Min(
            (double)VideoFormat.Width / Monitor.Width,
            (double)VideoFormat.Height / Monitor.Height);
        int w = (int)Math.Round(Monitor.Width * scale);
        int h = (int)Math.Round(Monitor.Height * scale);
        var destRect = new GdiRectangle(
            (VideoFormat.Width - w) / 2, (VideoFormat.Height - h) / 2, w, h);

        var clock = Stopwatch.StartNew();
        while (!Stopped)
        {
            long frameStart = clock.ElapsedMilliseconds;
            try
            {
                sourceGraphics.CopyFromScreen(Monitor.X, Monitor.Y, 0, 0,
                    new GdiSize(Monitor.Width, Monitor.Height));
                canvasGraphics.Clear(GdiColor.Black);
                canvasGraphics.DrawImage(source, destRect);

                var data = canvas.LockBits(
                    new GdiRectangle(0, 0, VideoFormat.Width, VideoFormat.Height),
                    System.Drawing.Imaging.ImageLockMode.ReadOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    int rowBytes = VideoFormat.Width * 4;
                    if (data.Stride == rowBytes)
                    {
                        Marshal.Copy(data.Scan0, _scratch, 0, VideoFormat.FrameBytes);
                    }
                    else
                    {
                        for (int row = 0; row < VideoFormat.Height; row++)
                            Marshal.Copy(data.Scan0 + row * data.Stride, _scratch,
                                row * rowBytes, rowBytes);
                    }
                }
                finally
                {
                    canvas.UnlockBits(data);
                }
                PublishBytes(_scratch);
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
        Kind = nameof(InputKind.Screen),
        Name = Name,
        MonitorIndex = MonitorIndex,
    });

    public override void Dispose()
    {
        Stopped = true;
        _thread.Join(1000);
    }
}

/// <summary>Still image / logo (PNG/JPG/BMP), letterboxed once at load.</summary>
public sealed class ImageInput : InputSource
{
    public string FilePath { get; }

    public ImageInput(string path, string? name = null)
        : base(name ?? Path.GetFileNameWithoutExtension(path), InputKind.Image)
    {
        FilePath = path;
        using var mat = Cv2.ImRead(path, ImreadModes.Color);
        if (mat.Empty())
            throw new InvalidOperationException($"Could not open image file:\n{path}");
        PublishMat(mat, new byte[VideoFormat.FrameBytes]);
    }

    public override SavedInput ToSavedInput() => WithEffects(new()
    {
        Kind = nameof(InputKind.Image),
        Name = Name,
        Path = FilePath,
    });

    public override void Dispose()
    {
        Stopped = true;
    }
}
