using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace VMax.Services;

/// <summary>Finds the bundled ffmpeg.exe (next to VMax.exe) or one on PATH.</summary>
public static class FfmpegLocator
{
    public static string? Find()
    {
        var bundled = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(bundled))
            return bundled;

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Malformed PATH entry: skip.
            }
        }
        return null;
    }

    /// <summary>First line of `ffmpeg -version`, or null if ffmpeg is unavailable.</summary>
    public static string? GetVersion()
    {
        var ffmpeg = Find();
        if (ffmpeg == null)
            return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = "-version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process == null)
                return null;
            var line = process.StandardOutput.ReadLine();
            if (!process.WaitForExit(5000))
                process.Kill(entireProcessTree: true);
            return line;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>Keeps Windows awake while recording or streaming.</summary>
public static class PowerManagement
{
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    public static void PreventSleep(bool prevent)
    {
        SetThreadExecutionState(prevent
            ? EsContinuous | EsSystemRequired | EsDisplayRequired
            : EsContinuous);
    }
}

public enum OutputKind
{
    Record,
    Stream,
    Stream2,
    Udp,
}

/// <summary>
/// One ffmpeg process fed with raw I420 video on stdin and raw s16le stereo
/// audio on a named pipe. Used for both MP4 recording and RTMP streaming;
/// the two can run at the same time as separate instances.
/// </summary>
public sealed class FfmpegOutput
{
    private readonly BlockingCollection<byte[]> _videoQueue = new(boundedCapacity: 60);
    private readonly BlockingCollection<byte[]> _audioQueue = new(boundedCapacity: 300);
    private readonly ManualResetEventSlim _pipeConnected = new(false);
    private readonly List<string> _stderrTail = new();
    private readonly object _stderrLock = new();

    private Process? _process;
    private NamedPipeServerStream? _audioPipe;
    private Thread? _videoWriter;
    private Thread? _audioWriter;
    private volatile bool _accepting;
    private volatile bool _stopping;

    private FfmpegOutput(OutputKind kind, string logName)
    {
        Kind = kind;
        _logName = logName;
    }

    private readonly string _logName;

    public OutputKind Kind { get; }
    public bool IsRunning { get; private set; }
    public DateTime StartedAt { get; private set; }
    public string Description { get; private set; } = "";
    public int DroppedFrames { get; private set; }

    /// <summary>Raised if ffmpeg exits on its own (bad RTMP URL, disk full, ...).</summary>
    public event Action<FfmpegOutput, string>? UnexpectedExit;

    public static FfmpegOutput StartRecord(string filePath)
    {
        var output = new FfmpegOutput(OutputKind.Record, "record")
        {
            Description = Path.GetFileName(filePath),
        };
        output.Start(new[]
        {
            "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
            "-pix_fmt", "yuv420p", "-r", "30", "-g", "60",
            "-c:a", "aac", "-b:a", "160k", "-ar", "48000",
            "-movflags", "+faststart",
            filePath,
        });
        return output;
    }

    public static FfmpegOutput StartStream(string rtmpUrl, string streamKey, int bitrateKbps,
        bool secondDestination = false)
    {
        var destination = BuildRtmpDestination(rtmpUrl, streamKey);
        var output = new FfmpegOutput(
            secondDestination ? OutputKind.Stream2 : OutputKind.Stream,
            secondDestination ? "stream2" : "stream")
        {
            Description = MaskDestination(destination),
        };
        output.Start(new[]
        {
            "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-preset", "veryfast",
            "-b:v", $"{bitrateKbps}k",
            "-maxrate", $"{bitrateKbps}k",
            "-bufsize", $"{bitrateKbps * 2}k",
            "-pix_fmt", "yuv420p", "-r", "30",
            "-g", "60", "-keyint_min", "60", "-sc_threshold", "0",
            "-c:a", "aac", "-b:a", "160k", "-ar", "48000",
            "-f", "flv",
            destination,
        });
        return output;
    }

    /// <summary>
    /// Local UDP clean feed (MPEG-TS) for capture by other software on the
    /// LAN/localhost, e.g. udp://127.0.0.1:1234 (open it in VLC/OBS as a
    /// media source). This is not a registered virtual camera.
    /// </summary>
    public static FfmpegOutput StartUdp(string udpUrl, int bitrateKbps = 6000)
    {
        var output = new FfmpegOutput(OutputKind.Udp, "udp")
        {
            Description = MaskDestination(udpUrl.Trim()),
        };
        output.Start(new[]
        {
            "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-preset", "veryfast",
            "-b:v", $"{bitrateKbps}k",
            "-maxrate", $"{bitrateKbps}k",
            "-bufsize", $"{bitrateKbps * 2}k",
            "-pix_fmt", "yuv420p", "-r", "30",
            "-g", "60", "-keyint_min", "60", "-sc_threshold", "0",
            "-c:a", "aac", "-b:a", "160k", "-ar", "48000",
            "-f", "mpegts",
            udpUrl.Trim(),
        });
        return output;
    }

    public static string BuildRtmpDestination(string url, string key)
    {
        url = url.Trim();
        key = key.Trim();
        if (key.Length == 0)
            return url;
        if (url.EndsWith("/" + key, StringComparison.Ordinal))
            return url;
        return url.TrimEnd('/') + "/" + key.TrimStart('/');
    }

    private static string MaskDestination(string destination)
    {
        // Show scheme + host only; never display the stream key in the UI.
        if (Uri.TryCreate(destination, UriKind.Absolute, out var uri))
            return $"{uri.Scheme}://{uri.Host}";
        return "RTMP";
    }

    private void Start(IReadOnlyList<string> outputArgs)
    {
        var ffmpeg = FfmpegLocator.Find()
            ?? throw new InvalidOperationException(
                "ffmpeg.exe was not found next to VMax.exe or on PATH.\n" +
                "The official VMax installer/portable zip includes it; " +
                "for development builds, place ffmpeg.exe next to VMax.exe.");

        var pipeName = $"VMaxAudio_{Guid.NewGuid():N}";
        _audioPipe = new NamedPipeServerStream(
            pipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "warning", "-y",
            "-thread_queue_size", "512",
            "-f", "rawvideo", "-pix_fmt", "yuv420p",
            "-s", $"{VideoFormat.Width}x{VideoFormat.Height}",
            "-r", VideoFormat.Fps.ToString(),
            "-i", "pipe:0",
            "-thread_queue_size", "512",
            "-f", "s16le", "-ar", "48000", "-ac", "2",
            "-i", $@"\\.\pipe\{pipeName}",
        })
        {
            startInfo.ArgumentList.Add(arg);
        }
        foreach (var arg in outputArgs)
            startInfo.ArgumentList.Add(arg);

        _process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start ffmpeg.exe.");
        _process.EnableRaisingEvents = true;
        _process.Exited += OnProcessExited;
        _process.ErrorDataReceived += OnStderrLine;
        _process.BeginErrorReadLine();

        // ffmpeg connects to the audio pipe as its second input.
        var pipe = _audioPipe;
        Task.Run(() =>
        {
            try
            {
                pipe.WaitForConnection();
                _pipeConnected.Set();
            }
            catch
            {
                // Pipe disposed during shutdown.
            }
        });

        StartedAt = DateTime.Now;
        IsRunning = true;
        _accepting = true;

        _videoWriter = new Thread(VideoWriterLoop) { IsBackground = true, Name = $"VMax-{Kind}Video" };
        _audioWriter = new Thread(AudioWriterLoop) { IsBackground = true, Name = $"VMax-{Kind}Audio" };
        _videoWriter.Start();
        _audioWriter.Start();
    }

    /// <summary>Enqueue one I420 frame at program format. Drops the frame if ffmpeg falls behind.</summary>
    public void EnqueueVideo(byte[] i420Frame)
    {
        if (!_accepting)
            return;
        if (!_videoQueue.TryAdd(i420Frame))
            DroppedFrames++;
    }

    /// <summary>Enqueue one 10 ms chunk of s16le stereo audio.</summary>
    public void EnqueueAudio(byte[] pcmChunk)
    {
        if (!_accepting)
            return;
        _audioQueue.TryAdd(pcmChunk);
    }

    private void VideoWriterLoop()
    {
        try
        {
            var stdin = _process!.StandardInput.BaseStream;
            foreach (var frame in _videoQueue.GetConsumingEnumerable())
            {
                stdin.Write(frame, 0, frame.Length);
            }
        }
        catch
        {
            // Pipe closed: ffmpeg exited or we are stopping.
        }
    }

    private void AudioWriterLoop()
    {
        try
        {
            _pipeConnected.Wait(TimeSpan.FromSeconds(30));
            if (!_pipeConnected.IsSet || _audioPipe == null)
                return;
            foreach (var chunk in _audioQueue.GetConsumingEnumerable())
            {
                _audioPipe.Write(chunk, 0, chunk.Length);
            }
        }
        catch
        {
            // Pipe closed: ffmpeg exited or we are stopping.
        }
    }

    private void OnStderrLine(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data))
            return;
        lock (_stderrLock)
        {
            _stderrTail.Add(e.Data);
            if (_stderrTail.Count > 50)
                _stderrTail.RemoveAt(0);
        }
        try
        {
            Directory.CreateDirectory(AppSettings.ConfigDirectory);
            var logPath = Path.Combine(AppSettings.ConfigDirectory,
                $"ffmpeg-{_logName}.log");
            lock (_stderrLock)
                File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss}] {e.Data}\n");
        }
        catch
        {
            // Logging must never break output.
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (_stopping)
            return;
        IsRunning = false;
        _accepting = false;
        string tail;
        lock (_stderrLock)
            tail = string.Join("\n", _stderrTail.TakeLast(5));
        UnexpectedExit?.Invoke(this,
            string.IsNullOrWhiteSpace(tail) ? "ffmpeg exited unexpectedly." : tail);
    }

    /// <summary>
    /// Clean stop: stop accepting frames, let the video queue drain, close
    /// both inputs so ffmpeg finalizes the file/stream, wait, then kill as a
    /// last resort.
    /// </summary>
    public Task StopAsync() => Task.Run(StopInternal);

    private void StopInternal()
    {
        if (_process == null)
            return;
        _stopping = true;
        _accepting = false;

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (_videoQueue.Count > 0 && DateTime.UtcNow < deadline)
            Thread.Sleep(20);

        _videoQueue.CompleteAdding();
        _audioQueue.CompleteAdding();

        try { _process.StandardInput.Close(); } catch { }
        try { _audioPipe?.Dispose(); } catch { }

        try
        {
            if (!_process.WaitForExit(6000))
                _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Already exited.
        }

        _videoWriter?.Join(1000);
        _audioWriter?.Join(1000);
        IsRunning = false;
        _process.Dispose();
        _process = null;
    }
}
