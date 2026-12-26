using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace VMax.Services;

/// <summary>
/// Snapshot of the switcher state served to LAN remote-control clients.
/// The host application fills one of these in from its UI thread (or from
/// whatever thread owns the state) every time the remote asks for it.
/// Serialized to JSON with camelCase property names, e.g.
/// <c>{ "inputs": ["Cam 1"], "pgmIndex": 0, "pvwIndex": 1, ... }</c>.
/// </summary>
public sealed class RemoteState
{
    /// <summary>Display names of the inputs, in switcher order.</summary>
    public List<string> Inputs { get; set; } = new();

    /// <summary>0-based index of the input on program (red tally), or -1 for none.</summary>
    public int PgmIndex { get; set; } = -1;

    /// <summary>0-based index of the input on preview (green tally), or -1 for none.</summary>
    public int PvwIndex { get; set; } = -1;

    /// <summary>Display name of the program source (may differ from the input name, e.g. during a transition).</summary>
    public string ProgramName { get; set; } = "";

    /// <summary>Display name of the preview source.</summary>
    public string PreviewName { get; set; } = "";

    /// <summary>True while recording to disk.</summary>
    public bool Recording { get; set; }

    /// <summary>True while the primary stream output is live.</summary>
    public bool Streaming { get; set; }

    /// <summary>True while the secondary stream output is live.</summary>
    public bool Streaming2 { get; set; }

    /// <summary>True while the lower-third overlay is on air.</summary>
    public bool OverlayOn { get; set; }

    /// <summary>True while the ticker is on air.</summary>
    public bool TickerOn { get; set; }

    /// <summary>True while the title card is on air.</summary>
    public bool TitleCardOn { get; set; }

    /// <summary>True while the clock graphic is on air.</summary>
    public bool ClockOn { get; set; }
}

/// <summary>
/// LAN web remote control: a minimal HTTP/1.1 server built directly on
/// <see cref="TcpListener"/> (bound to <see cref="IPAddress.Any"/>), so it
/// needs no administrator rights and no URL ACL reservation, unlike
/// <c>HttpListener</c> with a wildcard prefix.
///
/// Routes:
/// <list type="bullet">
/// <item><c>GET /</c> — phone-friendly dark control page (embedded, no external resources).</item>
/// <item><c>GET /api/state?pin=XXXX</c> — JSON snapshot of <see cref="RemoteState"/> (camelCase);
/// a wrong PIN gets HTTP 401 with a JSON error.</item>
/// <item><c>POST /api/action?pin=XXXX&amp;cmd=&lt;cmd&gt;&amp;index=&lt;n&gt;</c> — runs a command and
/// returns <c>{ "ok": true, "state": { ... } }</c> with the fresh state. Commands:
/// <c>pvw</c> (with <c>index</c>), <c>cut</c>, <c>fade</c>, <c>slide</c>, <c>stinger</c>,
/// <c>overlay</c>, <c>ticker</c>, <c>title</c>, <c>clock</c>, <c>record</c>, <c>stream</c>,
/// <c>stream2</c>.</item>
/// </list>
///
/// Security note: this is plain HTTP with a shared PIN, intended for a trusted
/// studio LAN only. Do not port-forward it to the internet.
/// </summary>
/// <remarks>
/// Both delegates are invoked on thread-pool (connection) threads, never on
/// the caller's thread. The host must marshal to its UI thread itself if the
/// action touches UI-owned state.
/// </remarks>
public sealed class RemoteControlServer : IDisposable
{
    /// <summary>Maximum accepted size of the request line plus headers, in bytes.</summary>
    private const int MaxHeaderBytes = 16 * 1024;

    /// <summary>Maximum request body we are willing to drain and discard, in bytes.</summary>
    private const int MaxBodyBytes = 1024 * 1024;

    /// <summary>Maximum number of header lines accepted per request.</summary>
    private const int MaxHeaderLines = 64;

    /// <summary>Maximum simultaneous HTTP connections; excess ones get HTTP 503.</summary>
    private const int MaxConcurrentConnections = 32;

    /// <summary>How long a single connection may take to deliver its request.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long writing a response may take before the connection is dropped.</summary>
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Commands accepted by <c>POST /api/action</c> (compared case-insensitively, passed on lower-case).</summary>
    private static readonly HashSet<string> ValidCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "pvw", "cut", "fade", "slide", "stinger",
        "overlay", "ticker", "title", "clock",
        "record", "stream", "stream2",
    };

    private static readonly byte[] IndexHtmlBytes = Encoding.UTF8.GetBytes(IndexHtml);

    private readonly string _pin;
    private readonly Func<RemoteState> _stateProvider;
    private readonly Action<string, int> _onAction;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _connectionSlots = new(MaxConcurrentConnections, MaxConcurrentConnections);

    private TcpListener? _listener;
    private CancellationTokenSource? _stopSource;
    private volatile bool _isRunning;
    private volatile bool _disposed;
    private int _port;

    /// <summary>
    /// Creates the server (does not start listening; call <see cref="Start"/>).
    /// </summary>
    /// <param name="port">TCP port to listen on. Pass 0 to let the OS pick a free
    /// port; the chosen port is then available from <see cref="Port"/> after <see cref="Start"/>.</param>
    /// <param name="pin">Shared PIN remote clients must present. Compared exactly;
    /// an empty PIN means clients must send an empty <c>pin</c> parameter.</param>
    /// <param name="stateProvider">Returns a fresh <see cref="RemoteState"/> snapshot.
    /// Called on a connection thread.</param>
    /// <param name="onAction">Executes a command: (command, index). Index is the
    /// 0-based input index for <c>pvw</c>, otherwise the <c>index</c> query value or -1.
    /// Called on a connection thread.</param>
    public RemoteControlServer(int port, string pin, Func<RemoteState> stateProvider, Action<string, int> onAction)
    {
        if (port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 0 and 65535.");
        _pin = pin ?? throw new ArgumentNullException(nameof(pin));
        _stateProvider = stateProvider ?? throw new ArgumentNullException(nameof(stateProvider));
        _onAction = onAction ?? throw new ArgumentNullException(nameof(onAction));
        _port = port;
    }

    /// <summary>True while the server is listening for connections.</summary>
    public bool IsRunning => _isRunning;

    /// <summary>
    /// The port the server listens on. If the constructor was given 0, this is
    /// updated to the OS-assigned port by <see cref="Start"/>.
    /// </summary>
    public int Port => Volatile.Read(ref _port);

    /// <summary>URL to open on a phone or tablet on the same LAN, e.g. <c>http://192.168.1.20:8080/</c>.</summary>
    public string Url => $"http://{GetLanAddress()}:{Port}/";

    /// <summary>
    /// Starts listening on all network interfaces. Calling <see cref="Start"/>
    /// while already running is a no-op.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The port is already in use, or the socket could not be opened. The
    /// message names the port so it can be shown directly to the user.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The server has been disposed.</exception>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RemoteControlServer));
            if (_isRunning)
                return;

            var listener = new TcpListener(IPAddress.Any, _port);
            try
            {
                listener.Start(backlog: 64);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                throw new InvalidOperationException(
                    $"Remote control port {_port} is already in use by another application. " +
                    "Close that application or choose a different port.", ex);
            }
            catch (SocketException ex)
            {
                throw new InvalidOperationException(
                    $"Could not start the remote control server on port {_port}: {ex.Message}", ex);
            }

            // Reflect the actual bound port (matters when 0 was requested).
            Volatile.Write(ref _port, ((IPEndPoint)listener.LocalEndpoint).Port);
            _listener = listener;
            _stopSource = new CancellationTokenSource();
            _isRunning = true;
            var token = _stopSource.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, token));
        }
    }

    /// <summary>
    /// Stops listening and drops in-flight connections. Safe to call when not
    /// running, and safe to call from inside the action callback.
    /// </summary>
    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? stopSource;
        lock (_gate)
        {
            listener = _listener;
            stopSource = _stopSource;
            _listener = null;
            _stopSource = null;
            _isRunning = false;
        }

        // Cancel first so connection handlers abort, then close the listener
        // so the accept loop wakes up. The CancellationTokenSource is left for
        // the GC: disposing it here could race with handlers still registering
        // on its token, and it holds no unmanaged resources worth reclaiming.
        try { stopSource?.Cancel(); } catch { /* already cancelled */ }
        try { listener?.Stop(); } catch { /* already stopped */ }
    }

    /// <summary>Stops the server and prevents it from being restarted.</summary>
    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        Stop();
        _connectionSlots.Dispose();
    }

    /// <summary>
    /// Returns the machine's LAN IPv4 address: the first suitable non-loopback
    /// IPv4 address of an up network interface, preferring real Ethernet/Wi-Fi
    /// adapters with a gateway and a private address over virtual adapters and
    /// link-local (169.254.x.x) addresses. Falls back to <c>127.0.0.1</c> when
    /// no LAN address exists. Never throws.
    /// </summary>
    public static string GetLanAddress()
    {
        try
        {
            string? best = null;
            var bestScore = int.MinValue;
            var order = 0;

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                order++;
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback)
                    continue;

                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch { continue; }

                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));

                foreach (var unicast in props.UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
                        continue;

                    var score = -order; // stable tie-break: earlier adapters win
                    if (hasGateway) score += 40;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                        or NetworkInterfaceType.Wireless80211)
                        score += 30;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        score -= 20;

                    var label = nic.Name + " " + nic.Description;
                    if (label.Contains("virtual", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("vmware", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("virtualbox", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("hyper-v", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("vethernet", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("docker", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("wsl", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("tailscale", StringComparison.OrdinalIgnoreCase))
                        score -= 25;

                    var bytes = address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                        score -= 50; // APIPA link-local: no real LAN
                    else if (bytes[0] == 10 ||
                             (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                             (bytes[0] == 192 && bytes[1] == 168))
                        score += 20; // RFC 1918 private LAN address
                    else if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
                        score -= 10; // CGNAT range (e.g. Tailscale), not a LAN

                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = address.ToString();
                    }
                }
            }

            if (best is not null)
                return best;

            // No usable interface enumeration; try DNS resolution of our own name.
            foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                    return address.ToString();
            }
        }
        catch
        {
            // Address discovery is best-effort; fall through to loopback.
        }

        return "127.0.0.1";
    }

    // ------------------------------------------------------------------ accept

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break; // listener stopped
            }
            catch (SocketException)
            {
                if (token.IsCancellationRequested)
                    break;
                // Transient accept failure (e.g. a connection reset before it
                // was accepted): back off briefly instead of busy-looping.
                try { await Task.Delay(100, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            // Each connection gets its own task; a slow or malicious client can
            // never block the accept loop or other clients.
            _ = Task.Run(() => HandleClientAsync(client, token));
        }
    }

    // -------------------------------------------------------------- connection

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken)
    {
        var slotAcquired = false;
        try
        {
            client.NoDelay = true;
            // Not disposed here: disposing the stream would close the socket
            // before the catch blocks below can send an error response.
            // The finally block closes the client, which closes the stream.
            var stream = client.GetStream();

            slotAcquired = _connectionSlots.Wait(0);
            if (!slotAcquired)
            {
                await TrySendErrorAsync(client, serverToken, 503,
                    "Remote control server is busy; try again in a moment.").ConfigureAwait(false);
                return;
            }

            HttpResponse response;
            using (var requestSource = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
            {
                requestSource.CancelAfter(RequestTimeout);
                response = await ReadAndRouteAsync(stream, requestSource.Token).ConfigureAwait(false);
            }

            using var responseSource = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            responseSource.CancelAfter(ResponseTimeout);
            await SendResponseAsync(stream, response, responseSource.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            await TrySendErrorAsync(client, serverToken, ex.Status, ex.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Either the server is stopping (say nothing) or the client took
            // too long to send its request (408, best effort).
            if (!serverToken.IsCancellationRequested)
                await TrySendErrorAsync(client, serverToken, 408, "Request timed out.").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
        {
            // Client went away mid-request; nothing useful left to send.
        }
        catch (Exception)
        {
            // Never let a malformed request or a host-callback bug crash the
            // server. Route-level callback errors are already turned into a
            // 500 with detail in Route(); this is the last-resort net.
            await TrySendErrorAsync(client, serverToken, 500, "Internal server error.").ConfigureAwait(false);
        }
        finally
        {
            if (slotAcquired)
            {
                try { _connectionSlots.Release(); }
                catch (ObjectDisposedException) { /* server disposed mid-connection */ }
            }
            await DrainBeforeCloseAsync(client).ConfigureAwait(false);
            try { client.Close(); } catch { /* already closed */ }
            client.Dispose();
        }
    }

    private static async Task TrySendErrorAsync(TcpClient client, CancellationToken serverToken, int status, string message)
    {
        try
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            source.CancelAfter(ResponseTimeout);
            await SendResponseAsync(client.GetStream(), JsonError(status, message), source.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            // Best effort only; the connection is being closed either way.
        }
    }

    /// <summary>
    /// Half-closes the send side and briefly drains any unread request bytes
    /// before the socket is closed. Closing a socket with unread received
    /// data makes TCP send a RST, which can destroy the response we just
    /// wrote before the client reads it; draining first avoids that.
    /// </summary>
    private static async Task DrainBeforeCloseAsync(TcpClient client)
    {
        try
        {
            if (!client.Connected)
                return;
            try { client.Client.Shutdown(SocketShutdown.Send); } catch { /* already gone */ }

            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            var buffer = new byte[4096];
            var drained = 0;
            var stream = client.GetStream();
            while (drained < 64 * 1024)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                if (read == 0)
                    break; // client closed its side: clean shutdown
                drained += read;
            }
        }
        catch
        {
            // Timeout or reset while draining: close anyway.
        }
    }

    /// <summary>
    /// Reads one HTTP request (request line + headers, body drained and
    /// discarded) and routes it. Throws <see cref="HttpRequestException"/> for
    /// malformed or oversized requests.
    /// </summary>
    private async Task<HttpResponse> ReadAndRouteAsync(NetworkStream stream, CancellationToken token)
    {
        // --- Read until the end of the headers, capping the total size. ---
        using var received = new MemoryStream();
        var buffer = new byte[4096];
        var headerEnd = -1;
        var terminatorLength = 0;

        while (headerEnd < 0)
        {
            if (received.Length > MaxHeaderBytes)
                throw new HttpRequestException(431, "Request headers are too large.");

            var read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Client closed the connection before sending a request.");
            received.Write(buffer, 0, read);

            headerEnd = FindHeaderEnd(received.GetBuffer(), (int)received.Length, out terminatorLength);
        }

        if (headerEnd > MaxHeaderBytes)
            throw new HttpRequestException(431, "Request headers are too large.");

        var data = received.GetBuffer();
        var headerText = Encoding.ASCII.GetString(data, 0, headerEnd);
        var bodyBytesAlreadyRead = (int)received.Length - (headerEnd + terminatorLength);

        // --- Parse the request line. ---
        var lines = headerText.Split('\n');
        var requestLine = lines[0].TrimEnd('\r').Trim();
        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException(400, "Malformed request line.");

        var method = parts[0].ToUpperInvariant();
        var target = parts[1];
        if (method.Length == 0 || method.Any(c => c is < 'A' or > 'Z'))
            throw new HttpRequestException(400, "Malformed request method.");
        if (!target.StartsWith('/'))
            throw new HttpRequestException(400, "Only origin-form request targets are supported.");

        // --- Parse headers (names case-insensitive, last value wins). ---
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0)
                continue;
            if (headers.Count >= MaxHeaderLines)
                throw new HttpRequestException(431, "Too many request headers.");

            var colon = line.IndexOf(':');
            if (colon <= 0)
                throw new HttpRequestException(400, "Malformed header line.");
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        // --- Drain and discard the body, if any. ---
        if (headers.TryGetValue("Transfer-Encoding", out var transferEncoding) &&
            !transferEncoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
        {
            throw new HttpRequestException(501, "Chunked request bodies are not supported.");
        }

        long contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var contentLengthText))
        {
            if (!long.TryParse(contentLengthText, out contentLength) || contentLength < 0)
                throw new HttpRequestException(400, "Invalid Content-Length header.");
            if (contentLength > MaxBodyBytes)
                throw new HttpRequestException(413, "Request body is too large.");
        }

        if (headers.TryGetValue("Expect", out var expect) &&
            expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            var interim = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(interim.AsMemory(), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        var remaining = contentLength - bodyBytesAlreadyRead;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Client closed the connection while sending the request body.");
            remaining -= read;
        }

        return Route(method, target);
    }

    /// <summary>
    /// Finds the header terminator (<c>\r\n\r\n</c> or <c>\n\n</c>) in the
    /// received bytes. Returns its start index, or -1 if not present yet.
    /// </summary>
    private static int FindHeaderEnd(byte[] data, int length, out int terminatorLength)
    {
        for (var i = 0; i < length; i++)
        {
            if (data[i] == (byte)'\n' && i + 1 < length && data[i + 1] == (byte)'\n')
            {
                terminatorLength = 2;
                return i;
            }
            if (data[i] == (byte)'\r' && i + 3 < length &&
                data[i + 1] == (byte)'\n' && data[i + 2] == (byte)'\r' && data[i + 3] == (byte)'\n')
            {
                terminatorLength = 4;
                return i;
            }
        }
        terminatorLength = 0;
        return -1;
    }

    // ------------------------------------------------------------------ routing

    private HttpResponse Route(string method, string target)
    {
        var queryStart = target.IndexOf('?');
        var rawPath = queryStart >= 0 ? target[..queryStart] : target;
        var rawQuery = queryStart >= 0 ? target[(queryStart + 1)..] : "";
        var path = Decode(rawPath, plusAsSpace: false);
        var query = ParseQuery(rawQuery);

        switch (path)
        {
            case "/":
            case "/index.html":
                if (method != "GET")
                    return JsonError(405, "Method not allowed; use GET.");
                return new HttpResponse(200, "text/html; charset=utf-8", IndexHtmlBytes);

            case "/api/state":
                if (method != "GET")
                    return JsonError(405, "Method not allowed; use GET.");
                if (!PinMatches(query))
                    return JsonError(401, "Wrong PIN.");
                try
                {
                    return Json(200, SnapshotState());
                }
                catch (Exception ex)
                {
                    return JsonError(500, $"Could not read switcher state: {ex.Message}");
                }

            case "/api/action":
                if (method != "POST")
                    return JsonError(405, "Method not allowed; use POST.");
                if (!PinMatches(query))
                    return JsonError(401, "Wrong PIN.");

                var cmd = query.TryGetValue("cmd", out var rawCmd) ? rawCmd.Trim().ToLowerInvariant() : "";
                if (!ValidCommands.Contains(cmd))
                    return JsonError(400, $"Unknown command '{cmd}'.");

                var index = -1;
                if (query.TryGetValue("index", out var rawIndex) &&
                    !int.TryParse(rawIndex, out index))
                {
                    return JsonError(400, $"Invalid index '{rawIndex}'.");
                }
                if (cmd == "pvw" && index < 0)
                    return JsonError(400, "Command 'pvw' requires a non-negative index.");

                try
                {
                    _onAction(cmd, index);
                }
                catch (Exception ex)
                {
                    return JsonError(500, $"Command '{cmd}' failed: {ex.Message}");
                }

                try
                {
                    return Json(200, new { ok = true, state = SnapshotState() });
                }
                catch (Exception ex)
                {
                    return JsonError(500, $"Command '{cmd}' ran, but reading the fresh state failed: {ex.Message}");
                }

            default:
                return JsonError(404, $"No such route: {path}");
        }
    }

    /// <summary>
    /// Takes a defensive copy of the host's state so JSON serialization can
    /// never race with the UI mutating the live input list, and so nulls from
    /// the host become empty values the web page can render directly.
    /// </summary>
    private RemoteState SnapshotState()
    {
        var state = _stateProvider() ?? new RemoteState();
        return new RemoteState
        {
            Inputs = state.Inputs is null
                ? new List<string>()
                : state.Inputs.Select(name => name ?? "").ToList(),
            PgmIndex = state.PgmIndex,
            PvwIndex = state.PvwIndex,
            ProgramName = state.ProgramName ?? "",
            PreviewName = state.PreviewName ?? "",
            Recording = state.Recording,
            Streaming = state.Streaming,
            Streaming2 = state.Streaming2,
            OverlayOn = state.OverlayOn,
            TickerOn = state.TickerOn,
            TitleCardOn = state.TitleCardOn,
            ClockOn = state.ClockOn,
        };
    }

    private bool PinMatches(Dictionary<string, string> query)
    {
        var supplied = query.TryGetValue("pin", out var value) ? value : "";
        // Fixed-time comparison; a length mismatch simply returns false.
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(supplied),
            Encoding.UTF8.GetBytes(_pin));
    }

    private static Dictionary<string, string> ParseQuery(string rawQuery)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (rawQuery.Length == 0)
            return query;

        foreach (var pair in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var key = equals >= 0 ? pair[..equals] : pair;
            var value = equals >= 0 ? pair[(equals + 1)..] : "";
            query[Decode(key, plusAsSpace: true)] = Decode(value, plusAsSpace: true);
        }
        return query;
    }

    private static string Decode(string value, bool plusAsSpace)
    {
        try
        {
            return Uri.UnescapeDataString(plusAsSpace ? value.Replace('+', ' ') : value);
        }
        catch (UriFormatException)
        {
            return value; // malformed %-escapes: use the raw text, PIN check will fail
        }
    }

    // ---------------------------------------------------------------- responses

    private static HttpResponse Json(int status, object payload) =>
        new(status, "application/json; charset=utf-8",
            JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions));

    private static HttpResponse JsonError(int status, string message) =>
        Json(status, new { ok = false, error = message });

    private static async Task SendResponseAsync(NetworkStream stream, HttpResponse response, CancellationToken token)
    {
        var reason = response.Status switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            405 => "Method Not Allowed",
            408 => "Request Timeout",
            413 => "Payload Too Large",
            431 => "Request Header Fields Too Large",
            500 => "Internal Server Error",
            501 => "Not Implemented",
            503 => "Service Unavailable",
            _ => "Status",
        };

        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {response.Status} {reason}\r\n" +
            $"Content-Type: {response.ContentType}\r\n" +
            $"Content-Length: {response.Body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n" +
            "\r\n");

        await stream.WriteAsync(header.AsMemory(), token).ConfigureAwait(false);
        if (response.Body.Length > 0)
            await stream.WriteAsync(response.Body.AsMemory(), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);

        // Half-close so the client sees a clean EOF after the body even though
        // we are about to dispose the socket.
        try { stream.Socket.Shutdown(SocketShutdown.Send); } catch { /* already gone */ }
    }

    /// <summary>One complete HTTP response ready to write to the socket.</summary>
    private readonly record struct HttpResponse(int Status, string ContentType, byte[] Body);

    /// <summary>A client-caused request problem that maps to an HTTP status code.</summary>
    private sealed class HttpRequestException : Exception
    {
        public HttpRequestException(int status, string message) : base(message) => Status = status;

        public int Status { get; }
    }

    // --------------------------------------------------------------- web page
    // Self-contained control page: inline CSS/JS, no external resources, so it
    // works on an isolated studio LAN with no internet access. The PIN is kept
    // in sessionStorage (cleared when the browser tab/session ends), state is
    // polled once a second, and actions are POSTed to /api/action.

    private const string IndexHtml = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="color-scheme" content="dark">
<title>VMax Remote</title>
<style>
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  body {
    margin: 0; padding: 12px; background: #101216; color: #e8eaed;
    font-family: system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
    max-width: 720px; margin-left: auto; margin-right: auto;
  }
  header { display: flex; align-items: baseline; justify-content: space-between; gap: 12px; flex-wrap: wrap; }
  h1 { font-size: 22px; margin: 4px 0; letter-spacing: .5px; }
  h1 .accent { color: #e33; }
  h2 { font-size: 13px; text-transform: uppercase; letter-spacing: 1.2px; color: #9aa3ad; margin: 18px 0 8px; }
  h2 .hint { text-transform: none; letter-spacing: 0; color: #6b7480; font-weight: normal; }
  #status {
    background: #1a1d23; border: 1px solid #2a2e36; border-radius: 10px;
    padding: 10px 12px; font-size: 15px; min-height: 44px; display: flex; align-items: center;
  }
  #status.error { border-color: #7a2b2b; color: #ff9d9d; }
  .card { background: #16181e; border: 1px solid #262a32; border-radius: 12px; padding: 12px; margin-top: 12px; }
  .pinrow { display: flex; gap: 8px; align-items: center; }
  .pinrow label { font-size: 14px; color: #9aa3ad; }
  #pin {
    flex: 1; min-width: 0; font-size: 20px; letter-spacing: 4px; text-align: center;
    background: #0c0e11; color: #fff; border: 1px solid #333842; border-radius: 10px;
    padding: 10px; outline: none;
  }
  #pin:focus { border-color: #4c8dff; }
  button {
    appearance: none; border: 1px solid #333842; background: #22262f; color: #e8eaed;
    border-radius: 12px; font-size: 16px; font-weight: 600; cursor: pointer;
    min-height: 56px; padding: 10px 8px; touch-action: manipulation; user-select: none;
  }
  button:active { filter: brightness(1.35); }
  #connect { background: #1f4fa3; border-color: #2f66c9; padding-left: 18px; padding-right: 18px; }
  .grid-inputs { display: grid; grid-template-columns: repeat(auto-fill, minmax(104px, 1fr)); gap: 8px; }
  .grid-4 { display: grid; grid-template-columns: repeat(4, 1fr); gap: 8px; }
  .grid-3 { display: grid; grid-template-columns: repeat(3, 1fr); gap: 8px; }
  .grid-2 { display: grid; grid-template-columns: repeat(2, 1fr); gap: 8px; }
  @media (max-width: 420px) { .grid-4 { grid-template-columns: repeat(2, 1fr); } }
  .input-btn { display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 2px; min-height: 72px; }
  .input-btn .num { font-size: 12px; color: #9aa3ad; font-weight: 700; }
  .input-btn .name { font-size: 15px; word-break: break-word; text-align: center; }
  .input-btn .badge { font-size: 11px; font-weight: 800; letter-spacing: 1px; min-height: 14px; }
  .input-btn.pvw { background: #14532d; border-color: #22c55e; box-shadow: inset 0 0 0 2px #22c55e; }
  .input-btn.pvw .badge { color: #4ade80; }
  .input-btn.pgm { background: #5f1616; border-color: #ef4444; box-shadow: inset 0 0 0 2px #ef4444; }
  .input-btn.pgm .badge { color: #f87171; }
  .transition-btn { min-height: 64px; font-size: 17px; letter-spacing: .5px; }
  #btnCut { background: #7f1d1d; border-color: #b91c1c; }
  .toggle-btn.active, .output-btn.active { background: #1f4fa3; border-color: #4c8dff; box-shadow: inset 0 0 0 2px #4c8dff; }
  .output-btn.active { background: #7f1d1d; border-color: #ef4444; box-shadow: inset 0 0 0 2px #ef4444; }
  #noInputs { color: #9aa3ad; font-size: 15px; padding: 8px 2px; }
  footer { color: #5b636e; font-size: 12px; text-align: center; margin: 20px 0 8px; }
</style>
</head>
<body>
<header>
  <h1>V<span class="accent">Max</span> Remote</h1>
</header>
<div id="status">Connecting…</div>

<div class="card">
  <div class="pinrow">
    <label for="pin">PIN</label>
    <input id="pin" type="password" inputmode="numeric" autocomplete="off"
           placeholder="••••" aria-label="Remote control PIN">
    <button id="connect" type="button">Connect</button>
  </div>
</div>

<h2>Inputs <span class="hint">— tap to send to preview</span></h2>
<div id="inputs" class="grid-inputs"></div>
<div id="noInputs" hidden>No inputs yet. Add inputs in VMax and they will appear here.</div>

<h2>Transition</h2>
<div class="grid-4">
  <button type="button" class="transition-btn" data-cmd="cut" id="btnCut">CUT</button>
  <button type="button" class="transition-btn" data-cmd="fade">FADE</button>
  <button type="button" class="transition-btn" data-cmd="slide">SLIDE</button>
  <button type="button" class="transition-btn" data-cmd="stinger">STINGER</button>
</div>

<h2>Graphics</h2>
<div class="grid-2">
  <button type="button" class="toggle-btn" data-cmd="overlay" id="btnOverlay" aria-pressed="false">Lower-Third</button>
  <button type="button" class="toggle-btn" data-cmd="ticker" id="btnTicker" aria-pressed="false">Ticker</button>
  <button type="button" class="toggle-btn" data-cmd="title" id="btnTitle" aria-pressed="false">Title Card</button>
  <button type="button" class="toggle-btn" data-cmd="clock" id="btnClock" aria-pressed="false">Clock</button>
</div>

<h2>Output</h2>
<div class="grid-3">
  <button type="button" class="output-btn" data-cmd="record" id="btnRecord" aria-pressed="false">Record</button>
  <button type="button" class="output-btn" data-cmd="stream" id="btnStream" aria-pressed="false">Stream</button>
  <button type="button" class="output-btn" data-cmd="stream2" id="btnStream2" aria-pressed="false">Stream 2</button>
</div>

<footer>VMax LAN remote — keep this page on your studio network only.</footer>

<script>
"use strict";
var pin = sessionStorage.getItem("vmaxPin") || "";
var lastInputsKey = null;

function el(id) { return document.getElementById(id); }

function setStatus(text, isError) {
  var status = el("status");
  status.textContent = text;
  status.className = isError ? "error" : "";
}

function setToggle(id, on, activeLabel, idleLabel) {
  var btn = el(id);
  btn.classList.toggle("active", !!on);
  btn.setAttribute("aria-pressed", on ? "true" : "false");
  if (activeLabel !== undefined) btn.textContent = on ? activeLabel : idleLabel;
}

function render(state) {
  if (!state) return;
  var inputs = state.inputs || [];

  // Rebuild the input buttons only when the input list itself changes, so a
  // once-a-second poll never interrupts a tap; tally colors update in place.
  var key = JSON.stringify(inputs);
  if (key !== lastInputsKey) {
    lastInputsKey = key;
    var grid = el("inputs");
    grid.textContent = "";
    inputs.forEach(function (name, i) {
      var btn = document.createElement("button");
      btn.type = "button";
      btn.className = "input-btn";
      var num = document.createElement("span");
      num.className = "num";
      num.textContent = String(i + 1);
      var label = document.createElement("span");
      label.className = "name";
      label.textContent = name || ("Input " + (i + 1));
      var badge = document.createElement("span");
      badge.className = "badge";
      btn.appendChild(num);
      btn.appendChild(label);
      btn.appendChild(badge);
      btn.addEventListener("click", function () { sendAction("pvw", i); });
      grid.appendChild(btn);
    });
  }
  el("noInputs").hidden = inputs.length > 0;

  var buttons = el("inputs").children;
  for (var i = 0; i < buttons.length; i++) {
    var isPgm = i === state.pgmIndex;
    var isPvw = i === state.pvwIndex;
    buttons[i].classList.toggle("pgm", isPgm);
    buttons[i].classList.toggle("pvw", isPvw && !isPgm);
    buttons[i].querySelector(".badge").textContent = isPgm ? "PGM" : (isPvw ? "PVW" : "");
    buttons[i].setAttribute("aria-pressed", isPvw ? "true" : "false");
  }

  setToggle("btnOverlay", state.overlayOn);
  setToggle("btnTicker", state.tickerOn);
  setToggle("btnTitle", state.titleCardOn);
  setToggle("btnClock", state.clockOn);
  setToggle("btnRecord", state.recording, "● Recording", "Record");
  setToggle("btnStream", state.streaming, "● Streaming", "Stream");
  setToggle("btnStream2", state.streaming2, "● Streaming 2", "Stream 2");

  var line = "PGM: " + (state.programName || "—") + "   •   PVW: " + (state.previewName || "—");
  if (state.recording) line += "   •   ● REC";
  if (state.streaming) line += "   •   ● LIVE";
  if (state.streaming2) line += "   •   ● LIVE 2";
  setStatus(line, false);
}

function handleHttpError(response, data) {
  if (response.status === 401) {
    setStatus("Wrong PIN — check the PIN shown in VMax and tap Connect.", true);
    return true;
  }
  if (!response.ok) {
    setStatus("VMax replied with an error: " + ((data && data.error) || ("HTTP " + response.status)), true);
    return true;
  }
  return false;
}

function poll() {
  if (!pin) {
    setStatus("Enter the PIN shown in VMax, then tap Connect.", false);
    return;
  }
  fetch("/api/state?pin=" + encodeURIComponent(pin), { cache: "no-store" })
    .then(function (response) {
      return response.json().catch(function () { return null; })
        .then(function (data) {
          if (handleHttpError(response, data)) return;
          render(data);
        });
    })
    .catch(function (err) {
      setStatus("Cannot reach VMax — check Wi-Fi and that the remote server is on. (" + err.message + ")", true);
    });
}

function sendAction(cmd, index) {
  if (!pin) {
    setStatus("Enter the PIN shown in VMax, then tap Connect.", true);
    el("pin").focus();
    return;
  }
  var url = "/api/action?pin=" + encodeURIComponent(pin) + "&cmd=" + encodeURIComponent(cmd);
  if (index !== undefined) url += "&index=" + encodeURIComponent(index);
  fetch(url, { method: "POST", cache: "no-store" })
    .then(function (response) {
      return response.json().catch(function () { return null; })
        .then(function (data) {
          if (handleHttpError(response, data)) return;
          if (data && data.ok) render(data.state);
          else setStatus("Command failed.", true);
        });
    })
    .catch(function (err) {
      setStatus("Cannot reach VMax — command not sent. (" + err.message + ")", true);
    });
}

el("pin").value = pin;
el("connect").addEventListener("click", function () {
  pin = el("pin").value.trim();
  sessionStorage.setItem("vmaxPin", pin);
  lastInputsKey = null;
  poll();
});
el("pin").addEventListener("keydown", function (event) {
  if (event.key === "Enter") el("connect").click();
});
Array.prototype.forEach.call(document.querySelectorAll("[data-cmd]"), function (btn) {
  btn.addEventListener("click", function () { sendAction(btn.getAttribute("data-cmd")); });
});

poll();
setInterval(poll, 1000);
</script>
</body>
</html>
""";
}

/// <summary>
/// TCP tally server for external tally lights, multiviewers, and automation.
///
/// Protocol (plain ASCII, one message per line, <c>\n</c>-terminated):
/// <list type="bullet">
/// <item>On connect, and again on every <see cref="Broadcast"/>, the server
/// sends each client one line: <c>TALLY pgm=&lt;index&gt; pvw=&lt;index&gt;\n</c>
/// where the indices are 0-based input numbers and -1 means "none".</item>
/// <item>A client may send <c>PING\n</c> at any time (case-insensitive) and
/// receives the current <c>TALLY ...</c> line back. Any other client input is
/// ignored.</item>
/// </list>
/// Example session:
/// <code>
/// (connect)
/// TALLY pgm=0 pvw=1
/// PING
/// TALLY pgm=0 pvw=1
/// (operator cuts)
/// TALLY pgm=1 pvw=0
/// </code>
/// There is no authentication; run it on a trusted studio LAN only.
/// </summary>
/// <remarks>
/// <see cref="Broadcast"/> never blocks the caller: each client has a small
/// bounded send queue (oldest lines dropped when full, so a stalled client
/// always converges on the latest tally) drained by its own writer task.
/// Clients that disconnect or stop reading are dropped automatically.
/// </remarks>
public sealed class TallyServer : IDisposable
{
    /// <summary>Maximum simultaneous tally clients; excess connections are closed.</summary>
    private const int MaxClients = 64;

    /// <summary>Per-client queued tally lines before the oldest are dropped.</summary>
    private const int SendQueueCapacity = 16;

    /// <summary>Maximum accepted client line length, in bytes; longer lines are discarded.</summary>
    private const int MaxLineBytes = 256;

    /// <summary>How long one write to a tally client may take before it is dropped.</summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly List<TallyClient> _clients = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _stopSource;
    private volatile bool _isRunning;
    private volatile bool _disposed;
    private int _port;
    private int _pgmIndex = -1;
    private int _pvwIndex = -1;
    private int _inputCount;

    /// <summary>Number of inputs, for the vMix-style tally string length.</summary>
    public int InputCount
    {
        get => Volatile.Read(ref _inputCount);
        set => Volatile.Write(ref _inputCount, Math.Max(0, value));
    }

    /// <summary>Creates the server (does not start listening; call <see cref="Start"/>).</summary>
    /// <param name="port">TCP port to listen on. Pass 0 to let the OS pick a free
    /// port; the chosen port is then available from <see cref="Port"/> after <see cref="Start"/>.</param>
    public TallyServer(int port)
    {
        if (port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 0 and 65535.");
        _port = port;
    }

    /// <summary>True while the server is listening for connections.</summary>
    public bool IsRunning => _isRunning;

    /// <summary>
    /// The port the server listens on. If the constructor was given 0, this is
    /// updated to the OS-assigned port by <see cref="Start"/>.
    /// </summary>
    public int Port => Volatile.Read(ref _port);

    /// <summary>Number of tally clients currently connected.</summary>
    public int ClientCount
    {
        get { lock (_gate) return _clients.Count; }
    }

    /// <summary>
    /// Starts listening on all network interfaces. Calling <see cref="Start"/>
    /// while already running is a no-op.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The port is already in use, or the socket could not be opened. The
    /// message names the port so it can be shown directly to the user.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The server has been disposed.</exception>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(TallyServer));
            if (_isRunning)
                return;

            var listener = new TcpListener(IPAddress.Any, _port);
            try
            {
                listener.Start(backlog: 64);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                throw new InvalidOperationException(
                    $"Tally port {_port} is already in use by another application. " +
                    "Close that application or choose a different port.", ex);
            }
            catch (SocketException ex)
            {
                throw new InvalidOperationException(
                    $"Could not start the tally server on port {_port}: {ex.Message}", ex);
            }

            Volatile.Write(ref _port, ((IPEndPoint)listener.LocalEndpoint).Port);
            _listener = listener;
            _stopSource = new CancellationTokenSource();
            _isRunning = true;
            var token = _stopSource.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, token));
        }
    }

    /// <summary>Stops listening and disconnects all tally clients. Safe to call when not running.</summary>
    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? stopSource;
        TallyClient[] clients;
        lock (_gate)
        {
            listener = _listener;
            stopSource = _stopSource;
            _listener = null;
            _stopSource = null;
            _isRunning = false;
            clients = _clients.ToArray();
            _clients.Clear();
        }

        try { stopSource?.Cancel(); } catch { /* already cancelled */ }
        try { listener?.Stop(); } catch { /* already stopped */ }
        foreach (var client in clients)
            client.Close();
    }

    /// <summary>Stops the server and prevents it from being restarted.</summary>
    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        Stop();
    }

    /// <summary>
    /// Records the current tally and sends
    /// <c>TALLY pgm=&lt;pgmIndex&gt; pvw=&lt;pvwIndex&gt;\n</c> to every connected
    /// client. Non-blocking and safe to call from any thread, including when
    /// the server is not running (the indices are remembered and sent to
    /// clients when they connect).
    /// </summary>
    /// <param name="pgmIndex">0-based program input index, or -1 for none.</param>
    /// <param name="pvwIndex">0-based preview input index, or -1 for none.</param>
    public void Broadcast(int pgmIndex, int pvwIndex)
    {
        Volatile.Write(ref _pgmIndex, pgmIndex);
        Volatile.Write(ref _pvwIndex, pvwIndex);
        var line = FormatTallyLine(pgmIndex, pvwIndex);

        TallyClient[] clients;
        lock (_gate)
            clients = _clients.ToArray();

        var vmixLine = FormatVmixTallyLine();
        foreach (var client in clients)
        {
            if (!client.Queue.Writer.TryWrite(line))
                RemoveClient(client); // queue completed: client is going away
            else if (client.VmixSubscribed)
                client.Queue.Writer.TryWrite(vmixLine);
        }
    }

    private string CurrentTallyLine() =>
        FormatTallyLine(Volatile.Read(ref _pgmIndex), Volatile.Read(ref _pvwIndex));

    private static string FormatTallyLine(int pgmIndex, int pvwIndex) =>
        FormattableString.Invariant($"TALLY pgm={pgmIndex} pvw={pvwIndex}\n");

    /// <summary>
    /// vMix-style tally string: "TALLY OK " followed by one digit per input
    /// (1 = Program, 2 = Preview, 0 = off), for tally-light apps (e.g.
    /// ycrew / vMix Tally style clients) that speak that dialect. Answered
    /// to a "TALLY" query and pushed to clients that send "SUBSCRIBE TALLY".
    /// </summary>
    private string FormatVmixTallyLine()
    {
        int count = Math.Max(InputCount,
            Math.Max(Volatile.Read(ref _pgmIndex), Volatile.Read(ref _pvwIndex)) + 1);
        var chars = new char[count];
        Array.Fill(chars, '0');
        int pvw = Volatile.Read(ref _pvwIndex);
        int pgm = Volatile.Read(ref _pgmIndex);
        if (pvw >= 0 && pvw < count) chars[pvw] = '2';
        if (pgm >= 0 && pgm < count) chars[pgm] = '1';
        return "TALLY OK " + new string(chars) + "\n";
    }

    // ------------------------------------------------------------------ accept

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient tcpClient;
            try
            {
                tcpClient = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break; // listener stopped
            }
            catch (SocketException)
            {
                if (token.IsCancellationRequested)
                    break;
                try { await Task.Delay(100, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            var client = new TallyClient(tcpClient);
            lock (_gate)
            {
                if (!_isRunning || _clients.Count >= MaxClients)
                {
                    client.Close();
                    continue;
                }
                _clients.Add(client);
            }

            tcpClient.NoDelay = true;
            // Writer first so the initial tally line is queued into a live
            // drain loop, then the reader that answers PINGs.
            _ = Task.Run(() => WriterLoopAsync(client));
            client.Queue.Writer.TryWrite(CurrentTallyLine());
            _ = Task.Run(() => ReaderLoopAsync(client));
        }
    }

    // ------------------------------------------------------------ client loops

    /// <summary>Drains one client's send queue onto its socket, in order.</summary>
    private async Task WriterLoopAsync(TallyClient client)
    {
        try
        {
            var stream = client.Tcp.GetStream();
            await foreach (var line in client.Queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var bytes = Encoding.ASCII.GetBytes(line);
                using var timeout = new CancellationTokenSource(WriteTimeout);
                await stream.WriteAsync(bytes.AsMemory(), timeout.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException
                                       or OperationCanceledException or ObjectDisposedException)
        {
            // Client disconnected, stalled past the write timeout, or the
            // server is stopping: drop it below.
        }
        finally
        {
            RemoveClient(client);
        }
    }

    /// <summary>Reads client lines; answers <c>PING</c> with the current tally line, ignores the rest.</summary>
    private async Task ReaderLoopAsync(TallyClient client)
    {
        try
        {
            var stream = client.Tcp.GetStream();
            var buffer = new byte[512];
            var line = new StringBuilder();
            var discardingOversizedLine = false;

            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0)
                    break; // clean disconnect

                for (var i = 0; i < read; i++)
                {
                    var b = buffer[i];
                    if (b == (byte)'\n')
                    {
                        if (!discardingOversizedLine)
                        {
                            var command = line.ToString().Trim();
                            if (command.Equals("PING", StringComparison.OrdinalIgnoreCase))
                            {
                                client.Queue.Writer.TryWrite(CurrentTallyLine());
                            }
                            else if (command.Equals("TALLY", StringComparison.OrdinalIgnoreCase))
                            {
                                client.Queue.Writer.TryWrite(FormatVmixTallyLine());
                            }
                            else if (command.Equals("SUBSCRIBE TALLY", StringComparison.OrdinalIgnoreCase))
                            {
                                client.VmixSubscribed = true;
                                client.Queue.Writer.TryWrite(FormatVmixTallyLine());
                            }
                        }
                        line.Clear();
                        discardingOversizedLine = false;
                    }
                    else if (!discardingOversizedLine)
                    {
                        if (line.Length >= MaxLineBytes)
                        {
                            line.Clear();
                            discardingOversizedLine = true;
                        }
                        else if (b != (byte)'\r')
                        {
                            line.Append((char)b);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // Client disconnected abruptly or the server is stopping.
        }
        finally
        {
            RemoveClient(client);
        }
    }

    /// <summary>Removes a client (idempotent) and closes its socket and queue.</summary>
    private void RemoveClient(TallyClient client)
    {
        lock (_gate)
            _clients.Remove(client);
        client.Close();
    }

    /// <summary>One connected tally client and its bounded, drop-oldest send queue.</summary>
    private sealed class TallyClient
    {
        public TallyClient(TcpClient tcp)
        {
            Tcp = tcp;
            Queue = Channel.CreateBounded<string>(new BoundedChannelOptions(SendQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
        }

        public TcpClient Tcp { get; }

        public Channel<string> Queue { get; }

        /// <summary>Client asked for vMix-style tally pushes (SUBSCRIBE TALLY).</summary>
        public volatile bool VmixSubscribed;

        public void Close()
        {
            Queue.Writer.TryComplete();
            try { Tcp.Close(); } catch { /* already closed */ }
            Tcp.Dispose();
        }
    }
}
