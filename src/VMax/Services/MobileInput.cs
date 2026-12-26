using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;

namespace VMax.Services;

/// <summary>
/// VMax Mobile Protocol v1 (our own design, shared with the VMax Mobile
/// Android app — keep both sides in sync):
///
///   Discovery : phone broadcasts ASCII "VMAX_DISCOVER_V1" to UDP 5391;
///               PC replies unicast UTF-8 JSON
///               {"service":"VMax","pcName":"...","tcpPort":5390,"version":1}
///   Transport : TCP 5390, phone connects to PC. Framing is a 4-byte
///               big-endian length L (counts the type byte + payload,
///               max 4 MiB), then a 1-byte type, then the payload.
///   Phone→PC  : 0x01 HELLO  JSON {"pin","device","appVersion",
///               "audioSampleRate","audioChannels"}
///               0x02 VIDEO  JPEG bytes
///               0x03 AUDIO  PCM s16le mono 48000 Hz
///               0x04 STATUS JSON {"battery","orientation","facing"}
///               0x05 PING   (empty)
///               0x06 BYE    (empty)
///   PC→Phone  : 0x81 AUTH_OK   JSON {"pcName","inputName"}
///               0x82 AUTH_FAIL JSON {"reason"}
///               0x83 TALLY     JSON {"state":0|1|2} (none/preview/program)
///               0x84 PONG, 0x85 BYE (empty)
///
/// <see cref="MobileHub"/> owns the single TCP listener + UDP discovery
/// responder shared by every <see cref="MobileInput"/> (reference counted:
/// listeners run while at least one mobile input exists). The HELLO PIN
/// routes a connection to the input that owns that PIN; one phone per
/// input, a new authenticated connection replaces the old one.
/// </summary>
public static class MobileHub
{
    public const int TcpPort = 5390;
    public const int UdpPort = 5391;
    public const int ProtocolVersion = 1;

    private const int MaxFrameLength = 4 * 1024 * 1024; // 4 MiB, per protocol
    private const string DiscoveryRequest = "VMAX_DISCOVER_V1";

    // Frame types (see protocol summary above).
    private const byte MsgHello = 0x01;
    private const byte MsgVideo = 0x02;
    private const byte MsgAudio = 0x03;
    private const byte MsgStatus = 0x04;
    private const byte MsgPing = 0x05;
    private const byte MsgBye = 0x06;
    internal const byte MsgAuthOk = 0x81;
    private const byte MsgAuthFail = 0x82;
    internal const byte MsgTally = 0x83;
    private const byte MsgPong = 0x84;
    internal const byte MsgByeFromPc = 0x85;

    private static readonly object Lock = new();
    private static readonly List<MobileInput> Inputs = new();
    private static TcpListener? _listener;
    private static UdpClient? _udp;
    private static volatile string? _lastError;
    private static DateTime _lastStartAttemptUtc = DateTime.MinValue;

    private static string? _cachedEndpoint;
    private static DateTime _endpointCachedUtc = DateTime.MinValue;

    /// <summary>True while the TCP listener is accepting phone connections.</summary>
    public static bool IsRunning
    {
        get { lock (Lock) return _listener != null; }
    }

    /// <summary>Last bind problem (port in use, discovery unavailable...), or null.</summary>
    public static string? LastError => _lastError;

    /// <summary>"192.168.1.10:5390" — best LAN IPv4 of this PC plus the TCP port.</summary>
    public static string LocalEndpoint
    {
        get
        {
            lock (Lock)
            {
                if (_cachedEndpoint != null &&
                    (DateTime.UtcNow - _endpointCachedUtc).TotalSeconds < 15)
                    return _cachedEndpoint;
                var ip = BestLanIPv4();
                _cachedEndpoint = ip != null
                    ? $"{ip}:{TcpPort}"
                    : $"No LAN IP · port {TcpPort}";
                _endpointCachedUtc = DateTime.UtcNow;
                return _cachedEndpoint;
            }
        }
    }

    internal static void Register(MobileInput input)
    {
        lock (Lock)
        {
            if (!Inputs.Contains(input))
                Inputs.Add(input);
            StartLocked();
        }
    }

    internal static void Unregister(MobileInput input)
    {
        lock (Lock)
        {
            Inputs.Remove(input);
            if (Inputs.Count == 0)
                StopLocked();
        }
    }

    internal static bool PinInUse(string pin)
    {
        lock (Lock)
            return Inputs.Any(i => i.Pin == pin);
    }

    /// <summary>
    /// Re-attempt binding after a failure (e.g. the port was freed or the
    /// firewall rule was allowed). Called periodically by waiting inputs;
    /// throttled so a permanently busy port is not hammered.
    /// </summary>
    internal static void RetryStart()
    {
        lock (Lock)
        {
            if (Inputs.Count == 0 || (_listener != null && _udp != null))
                return;
            if ((DateTime.UtcNow - _lastStartAttemptUtc).TotalSeconds < 5)
                return;
            StartLocked();
        }
    }

    /// <summary>Start whichever listener is missing. Caller holds <see cref="Lock"/>.</summary>
    private static void StartLocked()
    {
        _lastStartAttemptUtc = DateTime.UtcNow;
        string? error = null;

        if (_listener == null)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, TcpPort);
                listener.Start();
                _listener = listener;
                new Thread(() => AcceptLoop(listener))
                { IsBackground = true, Name = "VMax-MobileAccept" }.Start();
            }
            catch (Exception ex)
            {
                // Port busy / blocked: report via status text, never crash.
                error = $"TCP {TcpPort} unavailable ({ex.Message}) — " +
                        "another app may be using it; check Windows Firewall too.";
            }
        }

        if (_udp == null)
        {
            try
            {
                var udp = new UdpClient(new IPEndPoint(IPAddress.Any, UdpPort));
                _udp = udp;
                new Thread(() => DiscoveryLoop(udp))
                { IsBackground = true, Name = "VMax-MobileDiscovery" }.Start();
            }
            catch
            {
                // TCP still works; phones just have to enter the IP manually.
                error ??= $"Discovery (UDP {UdpPort}) unavailable — " +
                          "enter this PC's IP manually in the phone app.";
            }
        }

        _lastError = error;
    }

    /// <summary>Stop both listeners. Caller holds <see cref="Lock"/>.</summary>
    private static void StopLocked()
    {
        var listener = _listener;
        var udp = _udp;
        _listener = null;
        _udp = null;
        _lastError = null;
        try { listener?.Stop(); } catch { /* already stopped */ }
        try { udp?.Close(); } catch { /* already closed */ }
        // Blocking Accept/Receive calls in the loop threads throw and exit.
    }

    private static MobileInput? FindByPin(string pin)
    {
        lock (Lock)
            return Inputs.FirstOrDefault(i => i.Pin == pin);
    }

    private static void AcceptLoop(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = listener.AcceptTcpClient();
            }
            catch
            {
                return; // listener stopped (last mobile input removed)
            }
            new Thread(() => HandleClient(client))
            { IsBackground = true, Name = "VMax-MobileClient" }.Start();
        }
    }

    private static void DiscoveryLoop(UdpClient udp)
    {
        var reply = JsonSerializer.SerializeToUtf8Bytes(new
        {
            service = "VMax",
            pcName = Environment.MachineName,
            tcpPort = TcpPort,
            version = ProtocolVersion,
        });
        while (true)
        {
            IPEndPoint? remote = null;
            byte[] data;
            try
            {
                data = udp.Receive(ref remote);
            }
            catch
            {
                return; // socket closed (hub stopped)
            }
            try
            {
                var text = Encoding.ASCII.GetString(data).Trim('\0', ' ', '\r', '\n', '\t');
                if (text == DiscoveryRequest && remote != null)
                    udp.Send(reply, reply.Length, remote);
            }
            catch
            {
                // One bad datagram / unreachable phone must not kill discovery.
            }
        }
    }

    private static void HandleClient(TcpClient client)
    {
        MobileConnection? connection = null;
        MobileInput? input = null;
        try
        {
            client.NoDelay = true;
            client.SendTimeout = 5000;
            client.ReceiveTimeout = 10000; // HELLO must arrive within 10 s
            try
            {
                client.Client.SetSocketOption(
                    SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            }
            catch
            {
                // Keep-alive is best-effort only.
            }
            connection = new MobileConnection(client);

            var frame = ReadFrame(connection.Stream);
            if (frame == null)
                return; // phone went away before HELLO
            if (frame.Value.Type != MsgHello)
            {
                connection.SendJson(MsgAuthFail, new { reason = "Expected HELLO" });
                return;
            }
            if (!TryParseHello(frame.Value.Payload,
                    out var pin, out var device, out var sampleRate, out var channels))
            {
                connection.SendJson(MsgAuthFail, new { reason = "Invalid HELLO" });
                return;
            }

            input = FindByPin(pin);
            if (input == null)
            {
                connection.SendJson(MsgAuthFail, new { reason = "Invalid PIN" });
                return;
            }
            if (!input.AttachConnection(connection, device, sampleRate, channels))
            {
                connection.SendJson(MsgAuthFail, new { reason = "Input unavailable" });
                input = null;
                return;
            }
            if (!connection.SendJson(MsgAuthOk,
                    new { pcName = Environment.MachineName, inputName = input.Name }))
                return;
            input.SendTally(); // current tally right after AUTH_OK

            // A live camera streams continuously (video/audio/PING); a full
            // minute of silence means the phone is gone, so drop the socket
            // and let the input fall back to Waiting. Reconnect replaces it.
            client.ReceiveTimeout = 60000;
            while (true)
            {
                frame = ReadFrame(connection.Stream);
                if (frame == null)
                    break; // clean EOF
                switch (frame.Value.Type)
                {
                    case MsgVideo:
                        input.OnVideo(frame.Value.Payload);
                        break;
                    case MsgAudio:
                        input.OnAudio(frame.Value.Payload);
                        break;
                    case MsgStatus:
                        input.OnStatus(frame.Value.Payload);
                        break;
                    case MsgPing:
                        connection.Send(MsgPong, null);
                        break;
                    case MsgBye:
                        return;
                    default:
                        break; // unknown type: ignore, stay connected
                }
            }
        }
        catch
        {
            // Timeout, socket error, oversized/garbled frame: drop the
            // connection. The input returns to Waiting and the phone may
            // reconnect with the same PIN.
        }
        finally
        {
            input?.DetachConnection(connection);
            connection?.Close();
            try { client.Close(); } catch { /* already closed */ }
        }
    }

    private static bool TryParseHello(byte[] payload,
        out string pin, out string device, out int sampleRate, out int channels)
    {
        pin = "";
        device = "";
        sampleRate = 48000;
        channels = 1;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (root.TryGetProperty("pin", out var pinEl) &&
                pinEl.ValueKind == JsonValueKind.String)
                pin = (pinEl.GetString() ?? "").Trim();
            if (root.TryGetProperty("device", out var deviceEl) &&
                deviceEl.ValueKind == JsonValueKind.String)
                device = (deviceEl.GetString() ?? "").Trim();
            if (root.TryGetProperty("audioSampleRate", out var rateEl) &&
                rateEl.TryGetInt32(out var rate) && rate is >= 8000 and <= 192000)
                sampleRate = rate;
            if (root.TryGetProperty("audioChannels", out var chanEl) &&
                chanEl.TryGetInt32(out var chan) && chan is 1 or 2)
                channels = chan;
            return pin.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Read one framed message. Returns null on a clean EOF before a new
    /// frame; throws on timeout, truncation or an out-of-range length.
    /// </summary>
    private static (byte Type, byte[] Payload)? ReadFrame(NetworkStream stream)
    {
        var header = new byte[4];
        int headerRead = ReadExact(stream, header, 4);
        if (headerRead == 0)
            return null;
        if (headerRead < 4)
            throw new EndOfStreamException("Truncated frame header.");

        int length = (header[0] << 24) | (header[1] << 16) |
                     (header[2] << 8) | header[3];
        if (length < 1 || length > MaxFrameLength)
            throw new InvalidDataException($"Invalid frame length {length}.");

        var typeByte = new byte[1];
        if (ReadExact(stream, typeByte, 1) < 1)
            throw new EndOfStreamException("Truncated frame type.");

        var payload = new byte[length - 1];
        if (payload.Length > 0 && ReadExact(stream, payload, payload.Length) < payload.Length)
            throw new EndOfStreamException("Truncated frame payload.");
        return (typeByte[0], payload);
    }

    /// <summary>Read exactly <paramref name="count"/> bytes unless EOF hits first.</summary>
    private static int ReadExact(NetworkStream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, total, count - total);
            if (n <= 0)
                break; // EOF
            total += n;
        }
        return total;
    }

    /// <summary>Pick the IPv4 address a phone on the same Wi-Fi should dial.</summary>
    private static string? BestLanIPv4()
    {
        string? best = null;
        int bestScore = int.MinValue;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    !nic.Supports(NetworkInterfaceComponent.IPv4))
                    continue;
                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));
                // Virtual adapters (WSL/Hyper-V/VMware/Docker) are not the LAN.
                string desc = nic.Description + " " + nic.Name;
                bool virtualNic =
                    desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Docker", StringComparison.OrdinalIgnoreCase);

                foreach (var unicast in props.UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    var b = address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254)
                        continue; // link-local: no DHCP, phone cannot use it
                    int score =
                        b[0] == 192 && b[1] == 168 ? 40 :
                        b[0] == 10 ? 30 :
                        b[0] == 172 && b[1] is >= 16 and <= 31 ? 20 : 10;
                    if (hasGateway) score += 5;
                    if (virtualNic) score -= 15;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = address.ToString();
                    }
                }
            }
        }
        catch
        {
            // Fall through to the DNS fallback below.
        }
        if (best != null)
            return best;
        try
        {
            return Dns.GetHostEntry(Dns.GetHostName()).AddressList
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork &&
                                     !IPAddress.IsLoopback(a))
                ?.ToString();
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// One phone connection. Sends are small (AUTH/TALLY/PONG/BYE) and guarded
/// by a lock so the read loop, tally updates and disposal can race safely.
/// A failed send closes the socket, which also unblocks the read loop.
/// </summary>
internal sealed class MobileConnection
{
    private readonly TcpClient _client;
    private readonly object _sendLock = new();
    private volatile bool _closed;

    public MobileConnection(TcpClient client)
    {
        _client = client;
        Stream = client.GetStream();
    }

    public NetworkStream Stream { get; }

    public bool SendJson(byte type, object payload) =>
        Send(type, JsonSerializer.SerializeToUtf8Bytes(payload));

    public bool Send(byte type, byte[]? payload)
    {
        if (_closed)
            return false;
        int payloadLength = payload?.Length ?? 0;
        var frame = new byte[4 + 1 + payloadLength];
        int length = 1 + payloadLength;
        frame[0] = (byte)(length >> 24);
        frame[1] = (byte)(length >> 16);
        frame[2] = (byte)(length >> 8);
        frame[3] = (byte)length;
        frame[4] = type;
        if (payloadLength > 0)
            Buffer.BlockCopy(payload!, 0, frame, 5, payloadLength);
        lock (_sendLock)
        {
            if (_closed)
                return false;
            try
            {
                Stream.Write(frame, 0, frame.Length);
                return true;
            }
            catch
            {
                Close();
                return false;
            }
        }
    }

    public void Close()
    {
        if (_closed)
            return;
        _closed = true;
        try { _client.Close(); } catch { /* already closed */ }
    }
}

/// <summary>
/// A phone running VMax Mobile as a camera input (see <see cref="MobileHub"/>
/// for the protocol). JPEG frames are decoded and letterboxed like every
/// other input; while no phone is connected (or its video stalls) a
/// placeholder frame shows the PIN and this PC's address so the operator
/// can pair the phone straight from the Preview/Program monitor.
///
/// Audio: the phone microphone is routed to the MOBILE mixer channel only
/// while this input is on Program (the main window toggles
/// <see cref="AudioEnabled"/>; during a transition the incoming input
/// counts as Program, matching video-file audio). This mirrors how
/// VIDEO-channel audio follows Program and prevents an off-air phone mic
/// from leaking into the mix; the operator still has the MOBILE fader/mute.
/// </summary>
public sealed class MobileInput : InputSource
{
    private readonly byte[] _scratch = new byte[VideoFormat.FrameBytes];
    private readonly object _publishLock = new();
    private readonly object _connectionLock = new();
    private readonly object _audioLock = new();
    private readonly Thread _placeholderThread;
    private MobileConnection? _connection;
    private ChannelFeeder? _feeder;
    private float[] _audioBuffer = new float[960 * 2];
    private volatile int _audioSampleRate = 48000;
    private volatile int _audioChannels = 1;
    private volatile int _tallyState;
    private DateTime _lastVideoUtc = DateTime.MinValue;
    private DateTime _lastPublishUtc = DateTime.MinValue;
    private int _disposed;

    public MobileInput(string? name = null, string? pin = null)
        : base(string.IsNullOrWhiteSpace(name) ? "Mobile Camera" : name.Trim(),
               InputKind.Mobile)
    {
        Pin = IsValidPin(pin) ? pin!.Trim() : GeneratePin();
        MobileHub.Register(this);
        _placeholderThread = new Thread(PlaceholderLoop)
        { IsBackground = true, Name = "VMax-MobilePlaceholder" };
        _placeholderThread.Start();
    }

    /// <summary>6-digit pairing PIN, persisted in the saved input.</summary>
    public string Pin { get; }

    public bool IsConnected
    {
        get { lock (_connectionLock) return _connection != null; }
    }

    public string DeviceName { get; private set; } = "";
    /// <summary>Phone battery 0–100, or -1 when unknown / not connected.</summary>
    public int Battery { get; private set; } = -1;
    public string Orientation { get; private set; } = "";
    public string Facing { get; private set; } = "";

    /// <summary>"192.168.1.10:5390" for manual entry in the phone app.</summary>
    public string LocalEndpoint => MobileHub.LocalEndpoint;

    /// <summary>Two-line card status: connection state, then PIN + address.</summary>
    public string StatusText
    {
        get
        {
            string secondLine = $"PIN {Pin} · {LocalEndpoint}";
            if (IsConnected)
            {
                string device = DeviceName.Length > 0 ? DeviceName : "Phone";
                string battery = Battery >= 0 ? $" · Battery {Battery}%" : "";
                return $"Connected: {device}{battery}\n{secondLine}";
            }
            var error = MobileHub.LastError;
            return error != null
                ? $"{error}\n{secondLine}"
                : $"Waiting for phone\n{secondLine}";
        }
    }

    /// <summary>
    /// Mixer channel the phone mic feeds. Set by the main window after
    /// creation (also on restore); null until then, audio is dropped.
    /// </summary>
    public MixerChannel? AudioChannel
    {
        get { lock (_audioLock) return _feederChannel; }
        set
        {
            lock (_audioLock)
            {
                _feederChannel = value;
                _feeder = value != null ? new ChannelFeeder(value) : null;
            }
        }
    }
    private MixerChannel? _feederChannel;

    /// <summary>
    /// True only while this input is on Program (set by the main window).
    /// Phone audio is dropped otherwise; see class remarks.
    /// </summary>
    public volatile bool AudioEnabled;

    /// <summary>0 none, 1 preview, 2 program (mirrors the TALLY message).</summary>
    public int TallyState => _tallyState;

    /// <summary>Update tally; sends TALLY to the phone only on change.</summary>
    public void SetTallyState(int state)
    {
        state = Math.Clamp(state, 0, 2);
        if (_tallyState == state)
            return;
        _tallyState = state;
        SendTally();
    }

    internal void SendTally()
    {
        MobileConnection? connection;
        lock (_connectionLock)
            connection = _connection;
        connection?.SendJson(MobileHub.MsgTally, new { state = _tallyState });
    }

    private static bool IsValidPin(string? pin) =>
        pin != null && pin.Trim().Length == 6 && pin.Trim().All(char.IsDigit);

    private static string GeneratePin()
    {
        // Avoid colliding with another live mobile input's PIN.
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var candidate = RandomNumberGenerator.GetInt32(0, 1_000_000)
                .ToString("D6");
            if (!MobileHub.PinInUse(candidate))
                return candidate;
        }
        return RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
    }

    /// <summary>
    /// Adopt an authenticated connection, replacing any previous phone
    /// (the old one gets BYE and is closed). Returns false if this input
    /// has already been disposed.
    /// </summary>
    internal bool AttachConnection(MobileConnection connection, string device,
        int sampleRate, int channels)
    {
        MobileConnection? old;
        lock (_connectionLock)
        {
            if (Stopped || _disposed != 0)
                return false;
            old = _connection;
            _connection = connection;
            DeviceName = device;
            Battery = -1;
            Orientation = "";
            Facing = "";
            _audioSampleRate = sampleRate;
            _audioChannels = channels;
            _lastVideoUtc = DateTime.MinValue;
        }
        if (old != null && !ReferenceEquals(old, connection))
        {
            old.Send(MobileHub.MsgByeFromPc, null);
            old.Close();
        }
        return true;
    }

    internal void DetachConnection(MobileConnection? connection)
    {
        if (connection == null)
            return;
        lock (_connectionLock)
        {
            // Only the current connection may clear the state; a replaced
            // phone disconnecting must not mark its successor offline.
            if (!ReferenceEquals(_connection, connection))
                return;
            _connection = null;
            DeviceName = "";
            Battery = -1;
            Orientation = "";
            Facing = "";
        }
    }

    internal void OnVideo(byte[] jpeg)
    {
        var now = DateTime.UtcNow;
        _lastVideoUtc = now;
        // Cap decode/publish at ~50 fps; extra frames would be overwritten
        // before the 30 fps compositor ever sees them.
        if ((now - _lastPublishUtc).TotalMilliseconds < 20)
            return;
        _lastPublishUtc = now;
        try
        {
            using var mat = Cv2.ImDecode(jpeg, ImreadModes.Color);
            if (mat.Empty())
                return;
            lock (_publishLock)
                PublishMat(mat, _scratch);
        }
        catch
        {
            // Corrupt JPEG: drop the frame, keep the connection.
        }
    }

    internal void OnAudio(byte[] pcm)
    {
        if (!AudioEnabled)
            return;
        lock (_audioLock)
        {
            if (_feeder == null)
                return;
            int channels = _audioChannels;
            int frames = pcm.Length / (2 * channels);
            if (frames <= 0)
                return;
            if (_audioBuffer.Length < frames * 2)
                _audioBuffer = new float[frames * 2];
            for (int i = 0; i < frames; i++)
            {
                float left = BitConverter.ToInt16(pcm, i * channels * 2) / 32768f;
                float right = channels > 1
                    ? BitConverter.ToInt16(pcm, (i * channels + 1) * 2) / 32768f
                    : left;
                _audioBuffer[i * 2] = left;
                _audioBuffer[i * 2 + 1] = right;
            }
            // Protocol audio is 48 kHz; the feeder resamples if a phone
            // ever declares a different rate in HELLO.
            _feeder.Push(_audioBuffer, frames, _audioSampleRate);
        }
    }

    internal void OnStatus(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            lock (_connectionLock)
            {
                if (root.TryGetProperty("battery", out var battery) &&
                    battery.TryGetInt32(out var value))
                    Battery = Math.Clamp(value, 0, 100);
                if (root.TryGetProperty("orientation", out var orientation) &&
                    orientation.ValueKind == JsonValueKind.String)
                    Orientation = orientation.GetString() ?? "";
                if (root.TryGetProperty("facing", out var facing) &&
                    facing.ValueKind == JsonValueKind.String)
                    Facing = facing.GetString() ?? "";
            }
        }
        catch
        {
            // Malformed STATUS: ignore, keep the connection.
        }
    }

    /// <summary>
    /// While no live video is arriving, publish a placeholder frame with
    /// pairing instructions (refreshed twice a second so PIN/IP/state stay
    /// current, e.g. after a DHCP change or a dropped phone).
    /// </summary>
    private void PlaceholderLoop()
    {
        while (!Stopped)
        {
            try
            {
                MobileHub.RetryStart();
                bool liveVideo = IsConnected &&
                    (DateTime.UtcNow - _lastVideoUtc).TotalSeconds < 3;
                if (!liveVideo)
                    PublishPlaceholder();
            }
            catch
            {
                // Placeholder rendering must never kill the thread.
            }
            Thread.Sleep(500);
        }
    }

    private void PublishPlaceholder()
    {
        double scale = VideoFormat.Scale;
        using var mat = new Mat(VideoFormat.Height, VideoFormat.Width,
            MatType.CV_8UC3, new Scalar(28, 24, 22)); // dark warm gray (BGR)

        string title = "VMax Mobile Camera";
        string state;
        string hint;
        if (IsConnected)
        {
            string device = DeviceName.Length > 0 ? DeviceName : "Phone";
            state = $"Connected: {device} - waiting for video...";
            hint = "If this stays, check the phone app is streaming.";
        }
        else if (MobileHub.LastError != null)
        {
            state = "Mobile server unavailable";
            hint = MobileHub.LastError!;
        }
        else
        {
            state = "Waiting for phone...";
            hint = "Open VMax Mobile on your phone (same Wi-Fi) and enter the PIN.";
        }

        DrawCentered(mat, title, 0.34, 1.6 * scale, new Scalar(240, 240, 240), 3);
        DrawCentered(mat, state, 0.46, 1.0 * scale, new Scalar(190, 190, 190), 2);
        if (!IsConnected)
        {
            DrawCentered(mat, $"PIN  {Pin}", 0.58, 2.2 * scale,
                new Scalar(60, 200, 255), 4); // amber-ish (BGR)
            DrawCentered(mat, LocalEndpoint, 0.68, 1.0 * scale,
                new Scalar(190, 190, 190), 2);
        }
        DrawCentered(mat, hint, 0.80, 0.75 * scale, new Scalar(150, 150, 150), 1);

        lock (_publishLock)
            PublishMat(mat, _scratch);
    }

    private static void DrawCentered(Mat mat, string text, double yFraction,
        double fontScale, Scalar color, int thickness)
    {
        // Hershey fonts are ASCII-only; strip anything else (device names).
        var ascii = new string(text.Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
        var size = Cv2.GetTextSize(ascii, HersheyFonts.HersheySimplex,
            fontScale, thickness, out _);
        // Shrink to fit very long lines (e.g. bind error messages).
        if (size.Width > VideoFormat.Width - 80 && size.Width > 0)
        {
            fontScale *= (VideoFormat.Width - 80) / (double)size.Width;
            size = Cv2.GetTextSize(ascii, HersheyFonts.HersheySimplex,
                fontScale, thickness, out _);
        }
        var origin = new Point(
            Math.Max(8, (VideoFormat.Width - size.Width) / 2),
            (int)(VideoFormat.Height * yFraction));
        Cv2.PutText(mat, ascii, origin, HersheyFonts.HersheySimplex,
            fontScale, color, thickness, LineTypes.AntiAlias);
    }

    public override SavedInput ToSavedInput() => WithEffects(new()
    {
        Kind = nameof(InputKind.Mobile),
        Name = Name,
        Pin = Pin,
    });

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Stopped = true;
        MobileConnection? connection;
        lock (_connectionLock)
        {
            connection = _connection;
            _connection = null;
        }
        if (connection != null)
        {
            connection.Send(MobileHub.MsgByeFromPc, null);
            connection.Close();
        }
        MobileHub.Unregister(this); // last mobile input stops the hub
        _placeholderThread.Join(1000);
    }
}
