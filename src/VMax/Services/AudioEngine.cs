using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VMax.Services;

/// <summary>
/// One mixer channel: a stereo 48 kHz float ring buffer plus gain/mute/peak.
/// Capture threads push samples in; the mix thread pulls 10 ms chunks out.
/// </summary>
public sealed class MixerChannel
{
    private const int CapacityFrames = 48000 * 2; // 2 seconds
    private readonly float[] _ring = new float[CapacityFrames * 2];
    private readonly object _lock = new();
    private int _readPos;   // in frames
    private int _count;     // frames buffered

    public MixerChannel(string name) => Name = name;

    public string Name { get; }
    public float Gain { get; set; } = 1f;
    public volatile bool Muted;
    public float Peak { get; set; }

    public void PushStereo(float[] samples, int frames)
    {
        lock (_lock)
        {
            for (int i = 0; i < frames; i++)
            {
                int writePos = (_readPos + _count) % CapacityFrames;
                _ring[writePos * 2] = samples[i * 2];
                _ring[writePos * 2 + 1] = samples[i * 2 + 1];
                if (_count < CapacityFrames)
                    _count++;
                else
                    _readPos = (_readPos + 1) % CapacityFrames; // drop oldest
            }
        }
    }

    /// <summary>Read exactly <paramref name="frames"/> stereo frames, padding with silence.</summary>
    public void ReadStereo(float[] dest, int frames)
    {
        lock (_lock)
        {
            int available = Math.Min(frames, _count);
            for (int i = 0; i < available; i++)
            {
                int pos = (_readPos + i) % CapacityFrames;
                dest[i * 2] = _ring[pos * 2];
                dest[i * 2 + 1] = _ring[pos * 2 + 1];
            }
            for (int i = available; i < frames; i++)
            {
                dest[i * 2] = 0f;
                dest[i * 2 + 1] = 0f;
            }
            _readPos = (_readPos + available) % CapacityFrames;
            _count -= available;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _count = 0;
            _readPos = 0;
        }
    }
}

/// <summary>
/// Streaming linear resampler: converts interleaved stereo float audio from
/// any sample rate to 48 kHz and pushes it into a mixer channel.
/// </summary>
internal sealed class ChannelFeeder
{
    private readonly MixerChannel _channel;
    private readonly List<float> _out = new();
    private double _phase;
    private float _prevL, _prevR;

    public ChannelFeeder(MixerChannel channel) => _channel = channel;

    public void Push(float[] stereo, int frames, int sampleRate)
    {
        if (frames <= 0) return;
        if (sampleRate == 48000)
        {
            _channel.PushStereo(stereo, frames);
            _prevL = stereo[(frames - 1) * 2];
            _prevR = stereo[(frames - 1) * 2 + 1];
            _phase = 0;
            return;
        }

        double step = (double)sampleRate / 48000.0;
        _out.Clear();
        double pos = _phase;
        while (pos < frames - 1)
        {
            int index = (int)Math.Floor(pos);
            float frac = (float)(pos - index);
            float l0 = index < 0 ? _prevL : stereo[index * 2];
            float r0 = index < 0 ? _prevR : stereo[index * 2 + 1];
            float l1 = stereo[(index + 1) * 2];
            float r1 = stereo[(index + 1) * 2 + 1];
            _out.Add(l0 + (l1 - l0) * frac);
            _out.Add(r0 + (r1 - r0) * frac);
            pos += step;
        }
        _phase = pos - frames;
        _prevL = stereo[(frames - 1) * 2];
        _prevR = stereo[(frames - 1) * 2 + 1];
        if (_out.Count > 0)
            _channel.PushStereo(_out.ToArray(), _out.Count / 2);
    }
}

/// <summary>
/// Decodes the audio track of the video file currently on Program with the
/// bundled ffmpeg, paced in real time, into the Video mixer channel.
/// Sync is approximate (fast seek + real-time pacing), which is fine for MVP.
/// </summary>
public sealed class VideoAudioFeeder
{
    private readonly MixerChannel _channel;
    private Process? _process;
    private Thread? _thread;
    private volatile bool _stopped = true;
    private volatile bool _paused;

    public VideoAudioFeeder(MixerChannel channel) => _channel = channel;

    public bool IsRunning => !_stopped;
    public string? CurrentPath { get; private set; }
    /// <summary>Raised on the feeder thread when the file/stream ends naturally (EOF).</summary>
    public event Action? Ended;

    public bool Start(string path, double startSeconds)
    {
        Stop();
        var ffmpeg = FfmpegLocator.Find();
        if (ffmpeg == null)
            return false;

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        if (startSeconds > 0.05)
        {
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        }
        if (path.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add("-rtsp_transport");
            startInfo.ArgumentList.Add("tcp");
        }
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(path);
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("s16le");
        startInfo.ArgumentList.Add("-ac");
        startInfo.ArgumentList.Add("2");
        startInfo.ArgumentList.Add("-ar");
        startInfo.ArgumentList.Add("48000");
        startInfo.ArgumentList.Add("pipe:1");

        try
        {
            _process = Process.Start(startInfo);
        }
        catch
        {
            return false;
        }
        if (_process == null)
            return false;

        _process.ErrorDataReceived += (_, _) => { }; // drain stderr so ffmpeg never blocks
        _process.BeginErrorReadLine();

        CurrentPath = path;
        _paused = false;
        _stopped = false;
        _channel.Clear();
        var process = _process;
        _thread = new Thread(() => ReadLoop(process)) { IsBackground = true, Name = "VMax-VideoAudio" };
        _thread.Start();
        return true;
    }

    public void SetPaused(bool paused) => _paused = paused;

    public void Stop()
    {
        _stopped = true;
        var process = _process;
        _process = null;
        CurrentPath = null;
        if (process != null)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone.
            }
            process.Dispose();
        }
        if (_thread != null && Thread.CurrentThread != _thread)
            _thread.Join(500);
        _thread = null;
    }

    private void ReadLoop(Process process)
    {
        const int chunkBytes = 480 * 4 * 4; // 40 ms of s16le stereo
        var buffer = new byte[chunkBytes];
        var floats = new float[chunkBytes / 2];
        var clock = Stopwatch.StartNew();
        long totalFrames = 0;
        long pausedMs = 0;

        try
        {
            var stream = process.StandardOutput.BaseStream;
            while (!_stopped)
            {
                if (_paused)
                {
                    long pauseStart = clock.ElapsedMilliseconds;
                    while (_paused && !_stopped)
                        Thread.Sleep(40);
                    pausedMs += clock.ElapsedMilliseconds - pauseStart;
                    continue;
                }

                int read = 0;
                while (read < chunkBytes && !_stopped)
                {
                    int n = stream.Read(buffer, read, chunkBytes - read);
                    if (n <= 0)
                    {
                        _stopped = true;
                        Ended?.Invoke();
                        return; // EOF: end of file (loop/restart is driven by the UI)
                    }
                    read += n;
                }
                if (_stopped)
                    return;

                int frames = read / 4;
                for (int i = 0; i < frames; i++)
                {
                    floats[i * 2] = BitConverter.ToInt16(buffer, i * 4) / 32768f;
                    floats[i * 2 + 1] = BitConverter.ToInt16(buffer, i * 4 + 2) / 32768f;
                }
                _channel.PushStereo(floats, frames);
                totalFrames += frames;

                // Pace decoding to real time so the ring buffer stays small.
                double expectedMs = totalFrames / 48.0; // 48 frames per ms
                double actualMs = clock.ElapsedMilliseconds - pausedMs;
                int sleep = (int)(expectedMs - actualMs);
                if (sleep > 5)
                    Thread.Sleep(Math.Min(sleep, 200));
            }
        }
        catch
        {
            // Pipe closed during Stop().
        }
    }
}

/// <summary>One WASAPI endpoint (microphone or output device).</summary>
public sealed record AudioDeviceInfo(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// Audio engine: WASAPI microphone + WASAPI system loopback + video-file
/// audio, mixed to stereo 48 kHz s16le in 10 ms chunks and fanned out to
/// every active ffmpeg output (record and/or stream). Optional local
/// monitor playback is available (headphones recommended).
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private const int ChunkFrames = 480; // 10 ms at 48 kHz

    private WasapiCapture? _micCapture;
    private WasapiLoopbackCapture? _loopbackCapture;
    private WasapiOut? _monitorOut;
    private BufferedWaveProvider? _monitorBuffer;
    private string _micDeviceId = "";
    private string _monitorDeviceId = "";
    private float _duckFactor = 1f;
    private readonly ChannelFeeder _micFeeder;
    private readonly ChannelFeeder _systemFeeder;
    private Thread? _mixThread;
    private volatile bool _running;
    private readonly List<FfmpegOutput> _outputs = new();
    private readonly object _outputsLock = new();

    public AudioEngine()
    {
        Master = new MixerChannel("MASTER");
        Mic = new MixerChannel("MIC");
        System = new MixerChannel("SYSTEM");
        Video = new MixerChannel("VIDEO");
        Bgm = new MixerChannel("BGM");
        Mobile = new MixerChannel("MOBILE");
        _micFeeder = new ChannelFeeder(Mic);
        _systemFeeder = new ChannelFeeder(System);
        VideoFeeder = new VideoAudioFeeder(Video);
        BgmFeeder = new VideoAudioFeeder(Bgm);
        BgmFeeder.Ended += () =>
        {
            if (BgmLoop && BgmPath.Length > 0 && BgmPlaying)
                BgmFeeder.Start(BgmPath, 0);
            else
                BgmPlaying = false;
        };
    }

    public MixerChannel Master { get; }
    public MixerChannel Mic { get; }
    public MixerChannel System { get; }
    public MixerChannel Video { get; }
    public MixerChannel Bgm { get; }
    /// <summary>Phone microphone(s) from Mobile camera inputs (Program only).</summary>
    public MixerChannel Mobile { get; }
    public VideoAudioFeeder VideoFeeder { get; }
    public VideoAudioFeeder BgmFeeder { get; }

    /// <summary>15-band EQ + compressor inserted on the MIC channel.</summary>
    public ChannelDsp MicDsp { get; } = new();
    /// <summary>15-band EQ + compressor inserted on the master bus.</summary>
    public ChannelDsp MasterDsp { get; } = new();

    // Auto-ducking: SYSTEM + BGM dip under the microphone.
    public bool DuckingEnabled { get; set; }
    public double DuckAmountDb { get; set; } = 12;
    public float DuckReductionDb { get; private set; }

    // BGM player state
    public string BgmPath { get; private set; } = "";
    public bool BgmLoop { get; set; } = true;
    public bool BgmPlaying { get; private set; }
    public bool BgmPaused { get; private set; }

    public bool MonitorEnabled { get; private set; }

    public bool MicAvailable { get; private set; }
    public bool SystemAvailable { get; private set; }
    public float MasterPeakL { get; private set; }
    public float MasterPeakR { get; private set; }

    public static List<AudioDeviceInfo> GetCaptureDevices() => GetDevices(DataFlow.Capture);
    public static List<AudioDeviceInfo> GetRenderDevices() => GetDevices(DataFlow.Render);

    private static List<AudioDeviceInfo> GetDevices(DataFlow flow)
    {
        var result = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                result.Add(new AudioDeviceInfo(device.ID, device.FriendlyName));
                device.Dispose();
            }
        }
        catch
        {
            // No audio subsystem: empty list, UI shows "Default".
        }
        return result;
    }

    private static MMDevice? FindDevice(DataFlow flow, string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
            return null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.GetDevice(deviceId);
        }
        catch
        {
            return null; // device unplugged: fall back to default
        }
    }

    public void Start(string micDeviceId = "", string monitorDeviceId = "")
    {
        _micDeviceId = micDeviceId ?? "";
        _monitorDeviceId = monitorDeviceId ?? "";
        StartCaptures();
        _running = true;
        _mixThread = new Thread(MixLoop) { IsBackground = true, Name = "VMax-AudioMix" };
        _mixThread.Start();
    }

    /// <summary>Switch microphone / output (loopback+monitor) devices live.</summary>
    public void RestartDevices(string micDeviceId, string monitorDeviceId)
    {
        _micDeviceId = micDeviceId ?? "";
        _monitorDeviceId = monitorDeviceId ?? "";
        StopCaptures();
        StartCaptures();
        if (MonitorEnabled)
        {
            StopMonitor();
            StartMonitor();
        }
    }

    private void StartCaptures()
    {
        try
        {
            var micDevice = FindDevice(DataFlow.Capture, _micDeviceId);
            _micCapture = micDevice != null ? new WasapiCapture(micDevice) : new WasapiCapture();
            var format = _micCapture.WaveFormat;
            _micCapture.DataAvailable += (_, e) => OnCaptureData(e, format, _micFeeder);
            _micCapture.StartRecording();
            MicAvailable = true;
        }
        catch
        {
            MicAvailable = false;
            _micCapture?.Dispose();
            _micCapture = null;
        }

        try
        {
            var renderDevice = FindDevice(DataFlow.Render, _monitorDeviceId);
            _loopbackCapture = renderDevice != null
                ? new WasapiLoopbackCapture(renderDevice)
                : new WasapiLoopbackCapture();
            var format = _loopbackCapture.WaveFormat;
            _loopbackCapture.DataAvailable += (_, e) => OnCaptureData(e, format, _systemFeeder);
            _loopbackCapture.StartRecording();
            SystemAvailable = true;
        }
        catch
        {
            SystemAvailable = false;
            _loopbackCapture?.Dispose();
            _loopbackCapture = null;
        }
    }

    private void StopCaptures()
    {
        try { _micCapture?.StopRecording(); } catch { }
        try { _loopbackCapture?.StopRecording(); } catch { }
        _micCapture?.Dispose();
        _loopbackCapture?.Dispose();
        _micCapture = null;
        _loopbackCapture = null;
        Mic.Clear();
        System.Clear();
    }

    /// <summary>
    /// Local monitor playback of the master mix. Use headphones: on speakers
    /// the SYSTEM loopback will pick the monitor up again (feedback/echo).
    /// </summary>
    public bool SetMonitorEnabled(bool enabled)
    {
        if (enabled == MonitorEnabled)
            return true;
        if (!enabled)
        {
            StopMonitor();
            MonitorEnabled = false;
            return true;
        }
        if (StartMonitor())
        {
            MonitorEnabled = true;
            return true;
        }
        return false;
    }

    private bool StartMonitor()
    {
        try
        {
            _monitorBuffer = new BufferedWaveProvider(new WaveFormat(48000, 16, 2))
            {
                BufferDuration = TimeSpan.FromSeconds(1),
                DiscardOnBufferOverflow = true,
            };
            var device = FindDevice(DataFlow.Render, _monitorDeviceId);
            _monitorOut = device != null
                ? new WasapiOut(device, AudioClientShareMode.Shared, true, 100)
                : new WasapiOut(AudioClientShareMode.Shared, 100);
            _monitorOut.Init(_monitorBuffer);
            _monitorOut.Play();
            return true;
        }
        catch
        {
            StopMonitor();
            return false;
        }
    }

    private void StopMonitor()
    {
        try { _monitorOut?.Stop(); } catch { }
        _monitorOut?.Dispose();
        _monitorOut = null;
        _monitorBuffer = null;
    }

    // ---- BGM player (audio file decoded by bundled ffmpeg) ----
    public bool PlayBgm(string path)
    {
        BgmPath = path;
        BgmPaused = false;
        BgmPlaying = BgmFeeder.Start(path, 0);
        return BgmPlaying;
    }

    public void SetBgmPaused(bool paused)
    {
        BgmPaused = paused;
        BgmFeeder.SetPaused(paused);
    }

    public void StopBgm()
    {
        BgmPlaying = false;
        BgmPaused = false;
        BgmFeeder.Stop();
        Bgm.Clear();
    }

    private static void OnCaptureData(WaveInEventArgs e, WaveFormat format, ChannelFeeder feeder)
    {
        int channels = Math.Max(1, format.Channels);
        int bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        int frames = e.BytesRecorded / (bytesPerSample * channels);
        if (frames <= 0)
            return;

        var stereo = new float[frames * 2];
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32;
        for (int i = 0; i < frames; i++)
        {
            float left, right;
            if (isFloat)
            {
                var span = MemoryMarshal.Cast<byte, float>(
                    e.Buffer.AsSpan(0, e.BytesRecorded));
                left = span[i * channels];
                right = channels > 1 ? span[i * channels + 1] : left;
            }
            else if (format.BitsPerSample == 16)
            {
                left = BitConverter.ToInt16(e.Buffer, i * channels * 2) / 32768f;
                right = channels > 1
                    ? BitConverter.ToInt16(e.Buffer, (i * channels + 1) * 2) / 32768f
                    : left;
            }
            else if (format.BitsPerSample == 24)
            {
                left = ReadInt24(e.Buffer, i * channels * 3) / 8388608f;
                right = channels > 1
                    ? ReadInt24(e.Buffer, (i * channels + 1) * 3) / 8388608f
                    : left;
            }
            else
            {
                return; // Unsupported format: stay silent rather than emit noise.
            }
            stereo[i * 2] = left;
            stereo[i * 2 + 1] = right;
        }
        feeder.Push(stereo, frames, format.SampleRate);
    }

    private static int ReadInt24(byte[] buffer, int offset)
    {
        int value = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
        if ((value & 0x800000) != 0)
            value |= unchecked((int)0xFF000000);
        return value;
    }

    public void RegisterOutput(FfmpegOutput output)
    {
        lock (_outputsLock)
            _outputs.Add(output);
    }

    public void UnregisterOutput(FfmpegOutput output)
    {
        lock (_outputsLock)
            _outputs.Remove(output);
    }

    private void MixLoop()
    {
        var micBuffer = new float[ChunkFrames * 2];
        var channelBuffer = new float[ChunkFrames * 2];
        var mix = new float[ChunkFrames * 2];
        var pcm = new byte[ChunkFrames * 4];
        var clock = Stopwatch.StartNew();
        long nextTickMs = 0;

        while (_running)
        {
            Array.Clear(mix, 0, mix.Length);

            // MIC through its EQ/compressor chain.
            Mic.ReadStereo(micBuffer, ChunkFrames);
            MicDsp.ProcessStereo(micBuffer, ChunkFrames);
            float micGain = Mic.Muted ? 0f : Mic.Gain;
            float micPeak = 0f;
            for (int i = 0; i < mix.Length; i++)
            {
                float sample = micBuffer[i] * micGain;
                mix[i] += sample;
                micPeak = Math.Max(micPeak, Math.Abs(sample));
            }
            Mic.Peak = Math.Max(micPeak, Mic.Peak * 0.96f);

            // Auto-ducking envelope: fast attack, slow release.
            float duckTarget = 1f;
            if (DuckingEnabled && micPeak > 0.02f)
                duckTarget = (float)Math.Pow(10, -DuckAmountDb / 20.0);
            float coeff = duckTarget < _duckFactor ? 0.35f : 0.02f;
            _duckFactor += (duckTarget - _duckFactor) * coeff;
            DuckReductionDb = _duckFactor > 0.001f
                ? (float)(20 * Math.Log10(_duckFactor)) : -60f;

            // SYSTEM / VIDEO / BGM / MOBILE (system+bgm duck under mic;
            // mobile phone mic is a voice source, so it is not ducked).
            AddChannel(System, channelBuffer, mix, _duckFactor);
            AddChannel(Video, channelBuffer, mix, 1f);
            AddChannel(Bgm, channelBuffer, mix, _duckFactor);
            AddChannel(Mobile, channelBuffer, mix, 1f);

            // Master EQ/compressor, then master gain + clamp.
            MasterDsp.ProcessStereo(mix, ChunkFrames);
            float masterGain = Master.Muted ? 0f : Master.Gain;
            float peakL = 0f, peakR = 0f;
            for (int i = 0; i < ChunkFrames; i++)
            {
                float l = Math.Clamp(mix[i * 2] * masterGain, -1f, 1f);
                float r = Math.Clamp(mix[i * 2 + 1] * masterGain, -1f, 1f);
                peakL = Math.Max(peakL, Math.Abs(l));
                peakR = Math.Max(peakR, Math.Abs(r));
                short sl = (short)(l * 32767f);
                short sr = (short)(r * 32767f);
                pcm[i * 4] = (byte)(sl & 0xFF);
                pcm[i * 4 + 1] = (byte)((sl >> 8) & 0xFF);
                pcm[i * 4 + 2] = (byte)(sr & 0xFF);
                pcm[i * 4 + 3] = (byte)((sr >> 8) & 0xFF);
            }
            MasterPeakL = Math.Max(peakL, MasterPeakL * 0.96f);
            MasterPeakR = Math.Max(peakR, MasterPeakR * 0.96f);
            Master.Peak = Math.Max(MasterPeakL, MasterPeakR);

            FfmpegOutput[] outputs;
            lock (_outputsLock)
                outputs = _outputs.ToArray();
            foreach (var output in outputs)
                output.EnqueueAudio((byte[])pcm.Clone());

            if (MonitorEnabled && _monitorBuffer != null)
            {
                try { _monitorBuffer.AddSamples(pcm, 0, pcm.Length); }
                catch { /* monitor device gone */ }
            }

            nextTickMs += 10;
            long wait = nextTickMs - clock.ElapsedMilliseconds;
            if (wait > 0)
                Thread.Sleep((int)Math.Min(wait, 50));
            else if (wait < -100)
                nextTickMs = clock.ElapsedMilliseconds; // fell behind: resync, don't burst
        }
    }

    private static void AddChannel(MixerChannel channel, float[] buffer, float[] mix, float extraGain)
    {
        channel.ReadStereo(buffer, ChunkFrames);
        float gain = (channel.Muted ? 0f : channel.Gain) * extraGain;
        float peak = 0f;
        for (int i = 0; i < mix.Length; i++)
        {
            float sample = buffer[i] * gain;
            mix[i] += sample;
            peak = Math.Max(peak, Math.Abs(sample));
        }
        channel.Peak = Math.Max(peak, channel.Peak * 0.96f);
    }

    public void Dispose()
    {
        _running = false;
        VideoFeeder.Stop();
        BgmFeeder.Stop();
        _mixThread?.Join(1000);
        StopMonitor();
        StopCaptures();
    }
}
