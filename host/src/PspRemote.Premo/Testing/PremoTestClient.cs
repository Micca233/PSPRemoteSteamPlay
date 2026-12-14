using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PspRemote.Premo.Testing;

public sealed record DiscoveryInfo(IPEndPoint From, byte[] Raw)
{
    public byte[] Mac => Raw[10..16];
    public string Nickname => Encoding.UTF8.GetString(Raw, 16, 128).TrimEnd('\0');
}

public sealed record SessionReply(int Status, IReadOnlyDictionary<string, string> Headers)
{
    public string? Get(string name) => Headers.GetValueOrDefault(name);
}

/// <param name="Payload">Decrypted when the packet was flagged as encrypted.</param>
public sealed record StreamPacket(byte[] Header, byte[] Payload, bool Encrypted)
{
    public byte Type => Header[1];
    public ushort Seq => BinaryPrimitives.ReadUInt16BigEndian(Header.AsSpan(2));
    public uint Timestamp => BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(4));

    /// <summary>Video only: header byte 23 has the key-frame value.</summary>
    public bool KeyFrame => Header[23] == StreamPacketizer.VideoKeyFrame;
}

/// <summary>
/// A PREMO client that follows the Open-RP flow: SRCH, session, ctrl, video/audio, pad.
/// Used by the test project and by the host's self-test.
/// </summary>
public sealed class PremoTestClient
{
    private readonly IPAddress _host;
    private readonly int _tcpPort;
    private readonly int _udpPort;
    private readonly byte[] _pkey;
    private readonly byte[] _pspId;
    private readonly byte[] _pspMac;

    public PremoTestClient(IPAddress host, int tcpPort, int udpPort, byte[] pkey, byte[]? pspId = null, byte[]? pspMac = null)
    {
        _host = host;
        _tcpPort = tcpPort;
        _udpPort = udpPort;
        _pkey = pkey;
        _pspId = pspId ?? RandomNumberGenerator.GetBytes(16);
        _pspMac = pspMac ?? [0x02, 0x11, 0x22, 0x33, 0x44, 0x55];
    }

    /// <summary>Overrides or additions for the session request headers (null removes a header).</summary>
    public Dictionary<string, string?> SessionHeaderOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? SessionId { get; private set; }
    public byte[]? Key { get; private set; }
    public byte[]? Iv { get; private set; }

    public async Task<DiscoveryInfo?> DiscoverAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        await udp.SendAsync("SRCH"u8.ToArray(), new IPEndPoint(_host, _udpPort), cts.Token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                UdpReceiveResult r = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (r.Buffer.Length >= DiscoveryResponder.RespSize && r.Buffer.AsSpan().StartsWith("RESP"u8))
                    return new DiscoveryInfo(r.RemoteEndPoint, r.Buffer);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>On status 200 the session ID, key and IV are stored for the other calls.</summary>
    public async Task<SessionReply> OpenSessionAsync(CancellationToken ct = default)
    {
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PREMO-PSPID"] = Convert.ToBase64String(_pspId),
            ["PREMO-Version"] = "0.3",
            ["PREMO-Mode"] = "PREMO",
            ["PREMO-Platform-Info"] = "PSP",
            ["PREMO-Pad-Info"] = "PSP-Pad",
            ["PREMO-UserName"] = Convert.ToBase64String("selftest"u8),
            ["PREMO-Trans"] = "capable",
        };
        foreach (var (k, v) in SessionHeaderOverrides) headers[k] = v;

        using TcpClient tcp = await ConnectAsync(ct).ConfigureAwait(false);
        var conn = new HttpConn(tcp.GetStream());
        await conn.WriteAsync(BuildRequest("GET", "/sce/premo/session", headers), ct).ConfigureAwait(false);
        SessionReply reply = await ReadReplyAsync(conn, ct).ConfigureAwait(false);
        if (reply.Status == 200)
        {
            SessionId = reply.Get("SessionID");
            Key = PremoCrypto.DeriveKey(_pkey);
            Iv = PremoCrypto.IvFromNonce(Convert.FromBase64String(reply.Get("PREMO-Nonce") ?? ""));
        }
        return reply;
    }

    /// <summary>Returns the HTTP status of the ctrl request.</summary>
    public async Task<int> CtrlAsync(string mode, int? bitrate = null, CancellationToken ct = default)
    {
        var headers = new Dictionary<string, string?> { ["Mode"] = mode };
        if (bitrate is int b)
        {
            headers["Bitrate"] = b.ToString(CultureInfo.InvariantCulture);
            headers["Max-Bitrate"] = b.ToString(CultureInfo.InvariantCulture);
        }
        headers["SessionID"] = SessionId;
        using TcpClient tcp = await ConnectAsync(ct).ConfigureAwait(false);
        var conn = new HttpConn(tcp.GetStream());
        await conn.WriteAsync(BuildRequest("GET", "/sce/premo/session/ctrl", headers), ct).ConfigureAwait(false);
        return (await ReadReplyAsync(conn, ct).ConfigureAwait(false)).Status;
    }

    /// <param name="pkeyOverride">Derive PREMO-Auth from this pkey instead of the configured one.</param>
    public async Task<PremoTestStream> OpenStreamAsync(StreamKind kind, byte[]? pkeyOverride = null, CancellationToken ct = default)
    {
        if (SessionId is null || Key is null || Iv is null) throw new InvalidOperationException("open a session first");
        byte[] authKey = pkeyOverride is null ? Key : PremoCrypto.DeriveKey(pkeyOverride);
        var headers = new Dictionary<string, string?>();
        if (kind == StreamKind.Video)
        {
            headers["PREMO-Video-Codec"] = "AVC";
            headers["PREMO-Video-Resolution"] = "480x272";
        }
        else
        {
            headers["PREMO-Audio-Codec"] = "M4A";
            headers["PREMO-Audio-Bitrate"] = "128000";
        }
        headers["PREMO-Auth"] = PremoCrypto.BuildAuth(_pspMac, authKey, Iv);
        headers["SessionID"] = SessionId;

        TcpClient tcp = await ConnectAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = new HttpConn(tcp.GetStream());
            await conn.WriteAsync(BuildRequest("GET", "/sce/premo/session/" + (kind == StreamKind.Video ? "video" : "audio"), headers), ct).ConfigureAwait(false);
            SessionReply reply = await ReadReplyAsync(conn, ct).ConfigureAwait(false);
            return new PremoTestStream(tcp, conn, reply, Key, Iv);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public async Task<PremoTestPad> OpenPadAsync(CancellationToken ct = default)
    {
        if (SessionId is null) throw new InvalidOperationException("open a session first");
        TcpClient tcp = await ConnectAsync(ct).ConfigureAwait(false);
        var pad = new PremoTestPad(tcp, SessionId);
        await pad.PostAsync(ct).ConfigureAwait(false);
        return pad;
    }

    private async Task<TcpClient> ConnectAsync(CancellationToken ct)
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(_host, _tcpPort, ct).ConfigureAwait(false);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    internal static byte[] BuildRequest(string method, string path, IEnumerable<KeyValuePair<string, string?>> headers)
    {
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n");
        sb.Append("User-Agent: premo/1.0.0 libhttp/1.0.0\r\n");
        foreach (var (k, v) in headers)
            if (v is not null) sb.Append(k).Append(": ").Append(v).Append("\r\n");
        sb.Append("\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    internal static async Task<SessionReply> ReadReplyAsync(HttpConn conn, CancellationToken ct)
    {
        HttpHead head = await conn.ReadHeadAsync(ct).ConfigureAwait(false) ?? throw new EndOfStreamException("no HTTP response");
        string[] parts = head.StartLine.Split(' ');
        int status = parts.Length > 1 && int.TryParse(parts[1], out int s) ? s : 0;
        return new SessionReply(status, head.Headers);
    }
}

/// <summary>Reads the chunked packet stream of /video or /audio.</summary>
public sealed class PremoTestStream : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly HttpConn _conn;
    private readonly Aes _aes;
    private readonly byte[] _iv;
    private readonly byte[] _line = new byte[8];

    internal PremoTestStream(TcpClient tcp, HttpConn conn, SessionReply reply, byte[] key, byte[] iv)
    {
        _tcp = tcp;
        _conn = conn;
        Reply = reply;
        _aes = PremoCrypto.CreateAes(key);
        _iv = iv;
    }

    public SessionReply Reply { get; }
    public int Status => Reply.Status;

    /// <summary>Reads one chunk: 6 hex digits, CRLF, 32-byte header, payload, CRLF.</summary>
    public async Task<StreamPacket> ReadAsync(CancellationToken ct = default)
    {
        await _conn.ReadExactAsync(_line, ct).ConfigureAwait(false);
        if (_line[6] != '\r' || _line[7] != '\n') throw new InvalidDataException("bad chunk size line");
        int size = int.Parse(Encoding.ASCII.GetString(_line, 0, 6), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        if (size < StreamPacketizer.HeaderSize) throw new InvalidDataException("chunk smaller than a packet header");

        var header = new byte[StreamPacketizer.HeaderSize];
        await _conn.ReadExactAsync(header, ct).ConfigureAwait(false);
        var payload = new byte[size - StreamPacketizer.HeaderSize];
        await _conn.ReadExactAsync(payload, ct).ConfigureAwait(false);
        await _conn.ReadExactAsync(_line.AsMemory(0, 2), ct).ConfigureAwait(false);
        if (_line[0] != '\r' || _line[1] != '\n') throw new InvalidDataException("chunk not terminated by CRLF");

        if (BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(14)) != payload.Length)
            throw new InvalidDataException("header payload length does not match the chunk size");
        bool video = header[1] == StreamPacketizer.VideoType;
        bool encrypted = video ? (header[22] & 1) != 0 : (header[26] & 1) != 0;
        if (encrypted) PremoCrypto.DecryptPayloadInPlace(payload, _aes, _iv);
        return new StreamPacket(header, payload, encrypted);
    }

    public void Dispose()
    {
        _aes.Dispose();
        _tcp.Dispose();
    }
}

/// <summary>Posts pad states in batches of 60 and reads the 80-byte reply after each batch.</summary>
public sealed class PremoTestPad : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly string _sessionId;
    private readonly long _start = Environment.TickCount64;
    private int _inBatch;
    private uint _eventId;

    internal PremoTestPad(TcpClient tcp, string sessionId)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _sessionId = sessionId;
    }

    /// <summary>Number of complete batches acknowledged with the expected 80-byte reply.</summary>
    public int Acks { get; private set; }

    /// <summary>An idle pad state: no buttons, sticks centred.</summary>
    public static byte[] IdleState()
    {
        var s = new byte[PadState.Size];
        s[3] = 0x74;
        foreach (int o in (ReadOnlySpan<int>)[9, 11, 13, 15]) s[o] = 0x80;
        return s;
    }

    public static void SetButton(Span<byte> state, PadButtons button, bool down)
    {
        byte high = (byte)((ushort)button >> 8), low = (byte)button;
        if (down) { state[5] |= high; state[7] |= low; }
        else { state[5] &= (byte)~high; state[7] &= (byte)~low; }
    }

    internal Task PostAsync(CancellationToken ct) => _stream.WriteAsync(PremoTestClient.BuildRequest("POST", "/sce/premo/session/pad",
    [
        new("PREMO-Pad-Index", "1"),
        new("SessionID", _sessionId),
        new("Content-Length", (PadState.BatchCount * PadState.Size).ToString(CultureInfo.InvariantCulture)),
    ]), ct).AsTask();

    /// <summary>Stamps time and event ID into <paramref name="state"/> and sends it.</summary>
    public async Task SendAsync(byte[] state, CancellationToken ct = default)
    {
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(0x40), (uint)((Environment.TickCount64 - _start) / 16));
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(0x48), ++_eventId);
        await _stream.WriteAsync(state, ct).ConfigureAwait(false);
        if (++_inBatch < PadState.BatchCount) return;

        _inBatch = 0;
        var reply = new byte[PremoHttpServer.PadOk.Length];
        await _stream.ReadExactlyAsync(reply, ct).ConfigureAwait(false);
        if (Encoding.ASCII.GetString(reply) != PremoHttpServer.PadOk) throw new InvalidDataException("unexpected pad reply");
        Acks++;
        await PostAsync(ct).ConfigureAwait(false);
    }

    public void Dispose() => _tcp.Dispose();
}
