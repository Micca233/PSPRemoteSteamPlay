using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PspRemote.Premo;

/// <summary>
/// PC end of the WAN link (docs/09-wan.md). Every connection is treated as coming from the internet. Two ways in:
/// <list type="bullet">
/// <item>Tailscale Funnel terminates TLS for the PC's *.ts.net name and hands the plain connection to a loopback
/// listener (no certificate given).</item>
/// <item>A self-configured server (docs/10-self-hosted.md: port forwarding, frp, an SSH tunnel) forwards raw TCP;
/// the gateway terminates TLS itself with the PC's own certificate, which the PSP pins (pc.pem).</item>
/// </list>
/// A connection starts with a 70-byte frame: "PRW1", an operation byte, the 64 lowercase hex digits of the
/// shared key, LF. Nothing reaches the PREMO server before the key matched.
/// <list type="bullet">
/// <item><c>D</c>: the PREMO discovery answer of the local host (156 bytes), then close.</item>
/// <item><c>T</c>: one byte 0x01, then a byte-exact relay to the local PREMO TCP port; a half-close passes through.
/// The client may send stream data right behind the frame, before the 0x01 arrived.</item>
/// <item><c>P</c>: a ready connection kept by the PSP so a stream starts without a TLS handshake over the relay. Nothing is
/// sent back; within <see cref="PoolIdle"/> one more byte, <c>T</c> or <c>D</c>, turns it into that operation, otherwise it is closed.</item>
/// </list>
/// </summary>
public sealed class WanGateway : IAsyncDisposable
{
    public const int DefaultPort = 19294;
    public const int FrameLength = 70;
    public const int TokenLength = 32;
    public const int MaxConnections = 16;
    /// <summary>How long a <c>P</c> connection may wait for its operation byte. The PSP replaces its ready connections sooner.</summary>
    public static readonly TimeSpan PoolIdle = TimeSpan.FromSeconds(60);
    private const int DiscoveryAnswerLength = 156;
    private static readonly TimeSpan BackendConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DiscoveryWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RefusalLogInterval = TimeSpan.FromSeconds(10);
    /// <summary>Funnel opens the connection here before its TLS handshake with the PSP, and with its own certificate the
    /// gateway does that handshake inside this time too: seconds of relay round trips plus the PSP's certificate checks
    /// (its own deadline is 30 s).</summary>
    public static readonly TimeSpan DefaultFrameTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan HalfCloseLinger = TimeSpan.FromSeconds(60);

    private readonly byte[] _token;
    private readonly IPEndPoint _listen;
    private readonly IPEndPoint _backend;
    private readonly IPremoLog _log;
    private readonly TimeSpan _frameTimeout;
    private readonly SslServerAuthenticationOptions? _tls;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _slots = new(MaxConnections, MaxConnections);
    private readonly ConcurrentDictionary<int, Task> _handlers = new();
    private readonly object _refusalGate = new();
    private Socket? _listener;
    private Task? _acceptLoop;
    private int _nextId;
    private int _badSinceLog, _silentSinceLog, _busySinceLog;
    private DateTime _lastRefusalLog = DateTime.MinValue;

    /// <param name="token">The 32-byte shared key.</param>
    /// <param name="listen">Where Funnel or the user's forwarder connects to.</param>
    /// <param name="backend">PREMO server: its TCP port and the UDP discovery port (the same number).</param>
    /// <param name="certificate">The PC's own certificate with its private key: the gateway then speaks TLS itself.
    /// Null behind Funnel, which already did.</param>
    /// <param name="frameTimeout">How long a new connection may take to send its frame (default <see cref="DefaultFrameTimeout"/>).</param>
    public WanGateway(byte[] token, IPEndPoint listen, IPEndPoint backend, IPremoLog log, X509Certificate2? certificate = null,
        TimeSpan? frameTimeout = null)
    {
        if (token.Length != TokenLength) throw new ArgumentException($"the key must be {TokenLength} bytes", nameof(token));
        _token = token.ToArray();
        _listen = listen;
        _backend = backend;
        _log = log;
        _frameTimeout = frameTimeout ?? DefaultFrameTimeout;
        if (certificate is not null)
        {
            _tls = new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, // the PSP's mbedTLS 2.28 speaks 1.2
                ClientCertificateRequired = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            };
        }
    }

    /// <summary>The bound port (differs from the requested one when that was 0).</summary>
    public int Port { get; private set; }

    /// <summary>Parses the key as written in wan.txt and the key file: exactly 64 lowercase hex digits.</summary>
    public static bool TryParseToken(ReadOnlySpan<char> text, out byte[] token)
    {
        token = [];
        if (text.Length != 2 * TokenLength) return false;
        var bytes = new byte[TokenLength];
        for (int i = 0; i < TokenLength; i++)
        {
            int hi = LowerHex(text[2 * i]), lo = LowerHex(text[2 * i + 1]);
            if (hi < 0 || lo < 0) return false;
            bytes[i] = (byte)(hi << 4 | lo);
        }
        token = bytes;
        return true;
    }

    public static string FormatToken(ReadOnlySpan<byte> token) => Convert.ToHexString(token).ToLowerInvariant();

    private static int LowerHex(int c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => -1,
    };

    /// <exception cref="SocketException">The port is in use.</exception>
    public void Start()
    {
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.Bind(_listen);
            listener.Listen(64);
        }
        catch
        {
            listener.Dispose();
            throw;
        }
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            if (!_slots.Wait(0))
            {
                client.Dispose();
                NoteRefusal(Refusal.Busy);
                continue;
            }
            int id = Interlocked.Increment(ref _nextId);
            _handlers[id] = Task.Run(async () =>
            {
                try
                {
                    await HandleAsync(client, id, ct).ConfigureAwait(false);
                }
                finally
                {
                    _slots.Release();
                    _handlers.TryRemove(id, out _);
                }
            }, CancellationToken.None);
        }
    }

    private async Task HandleAsync(Socket socket, int id, CancellationToken ct)
    {
        socket.NoDelay = true;
        await using var client = new Peer(socket, _tls is null ? null : new SslStream(new NetworkStream(socket, ownsSocket: false)));
        try
        {
            byte[] frame = new byte[FrameLength];
            int got = 0;
            using (var frameCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                frameCts.CancelAfter(_frameTimeout);
                try
                {
                    if (client.Tls is not null) await client.Tls.AuthenticateAsServerAsync(_tls!, frameCts.Token).ConfigureAwait(false);
                    while (got < FrameLength)
                    {
                        int n = await client.ReadAsync(frame.AsMemory(got), frameCts.Token).ConfigureAwait(false);
                        if (n == 0) break;
                        got += n;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (Exception e) when (e is AuthenticationException or IOException or SocketException) { } // failed handshake, reset: refused below
            }
            if (got < FrameLength)
            {
                NoteRefusal(got == 0 ? Refusal.Silent : Refusal.BadFrame);
                return;
            }
            byte op = Authenticate(frame);
            CryptographicOperations.ZeroMemory(frame);
            bool ready = op == (byte)'P';
            if (ready) op = await WaitForOperationAsync(client, ct).ConfigureAwait(false);
            switch (op)
            {
                case (byte)'D': await DiscoverAsync(client, id, ct).ConfigureAwait(false); break;
                case (byte)'T': await TunnelAsync(client, id, ct).ConfigureAwait(false); break;
                case 0 when ready: break; // the PSP closed or let expire a connection it kept ready
                default: NoteRefusal(Refusal.BadFrame); break;
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>The operation byte when the frame is well formed and carries the key, otherwise 0.</summary>
    private byte Authenticate(ReadOnlySpan<byte> frame)
    {
        if (!frame[..4].SequenceEqual("PRW1"u8) || frame[FrameLength - 1] != (byte)'\n') return 0;
        byte op = frame[4];
        if (op is not ((byte)'D' or (byte)'T' or (byte)'P')) return 0;
        Span<char> hex = stackalloc char[2 * TokenLength];
        for (int i = 0; i < hex.Length; i++) hex[i] = (char)frame[5 + i];
        if (!TryParseToken(hex, out byte[] presented)) return 0;
        bool match = CryptographicOperations.FixedTimeEquals(presented, _token);
        CryptographicOperations.ZeroMemory(presented);
        return match ? op : (byte)0;
    }

    private async Task DiscoverAsync(Peer client, int id, CancellationToken ct)
    {
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows())
        {
            const int SioUdpConnReset = unchecked((int)0x9800000C);
            udp.IOControl(SioUdpConnReset, [0], null); // the host not running must not end the receive with an error
        }
        udp.Bind(new IPEndPoint(_backend.Address, 0));
        var buffer = new byte[1500];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await udp.SendToAsync("SRCH"u8.ToArray(), SocketFlags.None, _backend, ct).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(DiscoveryWait);
            try
            {
                while (true)
                {
                    SocketReceiveFromResult r = await udp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), wait.Token)
                        .ConfigureAwait(false);
                    if (r.ReceivedBytes != DiscoveryAnswerLength || !_backend.Equals(r.RemoteEndPoint)) continue;
                    await client.WriteAsync(buffer.AsMemory(0, DiscoveryAnswerLength), ct).ConfigureAwait(false);
                    await client.ShutdownSendAsync().ConfigureAwait(false);
                    _log.Info($"wan: #{id} search answered");
                    return;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        _log.Info($"wan: #{id} search: the PREMO server on {_backend} did not answer");
    }

    private async Task TunnelAsync(Peer client, int id, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await using var backend = new Peer(socket, null);
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(BackendConnectTimeout);
            try
            {
                await socket.ConnectAsync(_backend, connect.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                _log.Info($"wan: #{id} stream: the PREMO server on {_backend} is not reachable");
                return;
            }
        }
        await client.WriteAsync(new byte[] { 1 }, ct).ConfigureAwait(false);

        using var relay = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var counts = new long[2];
        Task up = PumpAsync(client, backend, counts, 0, relay.Token);
        Task down = PumpAsync(backend, client, counts, 1, relay.Token);
        Task first = await Task.WhenAny(up, down).ConfigureAwait(false);
        if (!first.IsCompletedSuccessfully) relay.Cancel(); // a reset or failure on one side ends both
        else relay.CancelAfter(HalfCloseLinger);           // one side finished: the other gets a while to follow
        try
        {
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or IOException or ObjectDisposedException) { }
        _log.Info($"wan: #{id} stream closed: {counts[0]} B from the PSP, {counts[1]} B to it");
    }

    /// <summary>The operation byte that follows a <c>P</c> frame, or 0 when the connection closed or idled out.</summary>
    private static async Task<byte> WaitForOperationAsync(Peer client, CancellationToken ct)
    {
        var op = new byte[1];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(PoolIdle);
        try
        {
            int n = await client.ReadAsync(op, idle.Token).ConfigureAwait(false);
            return n == 1 && op[0] is (byte)'T' or (byte)'D' ? op[0] : (byte)0;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return 0;
        }
    }

    /// <summary>Copies until EOF, then passes the half-close on.</summary>
    private static async Task PumpAsync(Peer from, Peer to, long[] counts, int index, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int n = await from.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0) break;
                await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                Interlocked.Add(ref counts[index], n);
            }
            await to.ShutdownSendAsync().ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>One end of a relayed connection: a plain socket, or the gateway's own TLS on top of it.</summary>
    private sealed class Peer(Socket socket, SslStream? tls) : IAsyncDisposable
    {
        public SslStream? Tls => tls;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) =>
            tls is null ? socket.ReceiveAsync(buffer, SocketFlags.None, ct) : tls.ReadAsync(buffer, ct);

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (tls is not null)
            {
                await tls.WriteAsync(data, ct).ConfigureAwait(false);
                return;
            }
            while (!data.IsEmpty)
            {
                int n = await socket.SendAsync(data, SocketFlags.None, ct).ConfigureAwait(false);
                data = data[n..];
            }
        }

        /// <summary>No more data to this side. TLS: close_notify, which the PSP's bridge reads as the end; reading goes on.</summary>
        public async ValueTask ShutdownSendAsync()
        {
            if (tls is not null) await tls.ShutdownAsync().ConfigureAwait(false);
            else socket.Shutdown(SocketShutdown.Send);
        }

        public async ValueTask DisposeAsync()
        {
            if (tls is not null) await tls.DisposeAsync().ConfigureAwait(false);
            socket.Dispose();
        }
    }

    private enum Refusal { BadFrame, Silent, Busy }

    /// <summary>Anyone who knows the address can connect; summarise refusals instead of logging each.
    /// Silent ones are mostly TLS handshakes that failed: Funnel connects here before its handshake with the PSP.</summary>
    private void NoteRefusal(Refusal kind)
    {
        lock (_refusalGate)
        {
            switch (kind)
            {
                case Refusal.BadFrame: _badSinceLog++; break;
                case Refusal.Silent: _silentSinceLog++; break;
                default: _busySinceLog++; break;
            }
            DateTime now = DateTime.UtcNow;
            if (now - _lastRefusalLog < RefusalLogInterval) return;
            _log.Info($"wan: refused {_badSinceLog} connection(s) without the right key, {_silentSinceLog} that closed before " +
                      $"sending anything (TLS failed, e.g. the PSP rejected the certificate), {_busySinceLog} over the limit of {MaxConnections}");
            _badSinceLog = _silentSinceLog = _busySinceLog = 0;
            _lastRefusalLog = now;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Dispose();
        if (_acceptLoop is not null) await _acceptLoop.ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_handlers.Values).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        _cts.Dispose();
        CryptographicOperations.ZeroMemory(_token);
    }
}
