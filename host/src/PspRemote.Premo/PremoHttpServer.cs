using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PspRemote.Premo;

/// <summary>
/// The PS3 side of PREMO over TCP: session, video, audio, pad and ctrl routes.
/// Every response is written byte for byte as specified in docs/03-premo-protocol.md.
/// </summary>
public sealed class PremoHttpServer : IAsyncDisposable
{
    public const string ReasonRefused = "80029820";

    private const string PathSession = "/sce/premo/session";
    private const string PathVideo = "/sce/premo/session/video";
    private const string PathAudio = "/sce/premo/session/audio";
    private const string PathPad = "/sce/premo/session/pad";
    private const string PathCtrl = "/sce/premo/session/ctrl";

    private const string StreamOk = "HTTP/1.1 200 OK\r\nPragma: no-cache\r\nTransfer-Encoding: chunked\r\n\r\n";
    private const string CtrlOk = "HTTP/1.1 200 OK\r\nConnection: close\r\nPragma: no-cache\r\nContent-Length: 0\r\n\r\n";

    /// <summary>Exactly 80 bytes; the reply to every complete pad batch.</summary>
    internal const string PadOk = "HTTP/1.1 200 OK\r\nConnection: keep-alive\r\nPragma: no-cache\r\nContent-Length: 0\r\n\r\n";

    private static readonly double[] AllowedFps = [7.5, 10, 15, 30];

    private readonly PremoOptions _options;
    private readonly IVideoSource _video;
    private readonly IAudioSource _audio;
    private readonly IPadSink _pad;
    private readonly IPremoLog _log;
    private readonly int _requestedPort;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly Dictionary<(string Codec, double Fps), (byte[] Sps, byte[] Pps)> _parameterSets = [];
    private TcpListener? _listener;
    private Task? _acceptLoop;

    public PremoHttpServer(PremoOptions options, IVideoSource video, IAudioSource audio, IPadSink pad, IPremoLog log,
        int port = PremoOptions.DefaultPort)
    {
        options.Validate();
        _options = options;
        _video = video;
        _audio = audio;
        _pad = pad;
        _log = log;
        _requestedPort = port;
        Sessions = new SessionManager(pad, log);
    }

    public SessionManager Sessions { get; }

    /// <summary>The bound TCP port (differs from the requested one when that was 0).</summary>
    public int Port { get; private set; }

    /// <exception cref="SocketException">The port is already in use.</exception>
    public void Start()
    {
        var listener = new TcpListener(IPAddress.Any, _requestedPort);
        listener.Start();
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
    }

    /// <summary>Probes the encoder for the default parameters so the first session request answers quickly.</summary>
    public Task WarmUpAsync(CancellationToken ct) => GetParameterSetsAsync(DefaultVideo(512_000, 30), ct);

    private VideoParams DefaultVideo(int bitrate, double fps) => new("AVC", 480, 272, fps, ClampBitrate(bitrate));

    private int ClampBitrate(int bps) =>
        Math.Clamp(bps, PremoOptions.MinBitrateBps, Math.Max(PremoOptions.MinBitrateBps, _options.MaxBitrateBps));

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e)
            {
                _log.Info($"http: accept failed: {e.SocketErrorCode}");
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        string remote = "?";
        try
        {
            using (client)
            {
                client.NoDelay = true;
                var endPoint = client.Client.RemoteEndPoint as IPEndPoint;
                remote = endPoint?.ToString() ?? "?";
                var conn = new HttpConn(client.GetStream());
                HttpHead? head = await conn.ReadHeadAsync(ct).ConfigureAwait(false);
                if (head is null) return;
                _log.Wire($"recv head {remote}", head.Raw);

                string[] parts = head.StartLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string method = parts.Length > 0 ? parts[0] : "";
                string path = parts.Length > 1 ? parts[1] : "";
                switch (method, path)
                {
                    case ("GET", PathSession): await HandleSessionAsync(conn, head, endPoint?.Address, ct).ConfigureAwait(false); break;
                    case ("GET", PathVideo): await HandleStreamAsync(conn, client.Client, head, StreamKind.Video, ct).ConfigureAwait(false); break;
                    case ("GET", PathAudio): await HandleStreamAsync(conn, client.Client, head, StreamKind.Audio, ct).ConfigureAwait(false); break;
                    case ("POST", PathPad): await HandlePadAsync(conn, client.Client, head, ct).ConfigureAwait(false); break;
                    case ("GET", PathCtrl): await HandleCtrlAsync(conn, head, ct).ConfigureAwait(false); break;
                    default:
                        _log.Info($"http: {remote} unknown request \"{head.StartLine}\"");
                        await conn.WriteAsync("HTTP/1.1 404 Not Found\r\nConnection: close\r\nContent-Length: 0\r\n\r\n", ct).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { } // peer closed the connection
        catch (SocketException) { }
        catch (Exception e)
        {
            _log.Info($"http: {remote} handler failed: {e}");
        }
    }

    // ---------------------------------------------------------------- session

    private async Task HandleSessionAsync(HttpConn conn, HttpHead head, IPAddress? remote, CancellationToken ct)
    {
        if (head.Get("PREMO-Mode") != "PREMO" || head.Get("PREMO-Platform-Info") != "PSP" || head.Headers.ContainsKey("PREMO-SIGNIN-ID"))
        {
            _log.Info("session: refused (mode, platform or sign-in ID)");
            await conn.WriteAsync(Forbidden(ReasonRefused), ct).ConfigureAwait(false);
            return;
        }
        if (head.Get("PREMO-Video-Codec-Ability") is { } ability)
        {
            string[] codecs = ability.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!codecs.Contains("AVC") && !codecs.Contains("AVC/MP"))
            {
                _log.Info($"session: refused (no AVC in codec ability \"{ability}\")");
                await conn.WriteAsync(Forbidden(ReasonRefused), ct).ConfigureAwait(false);
                return;
            }
        }

        int bitrate = ClampBitrate(ParseInt(head.Get("PREMO-Video-Bitrate")) ?? 512_000);
        double fps = double.TryParse(head.Get("PREMO-Video-Framerate"), NumberStyles.Float, CultureInfo.InvariantCulture, out double f)
            && Array.IndexOf(AllowedFps, f) >= 0 ? f : 30;
        int audioBitrate = ParseInt(head.Get("PREMO-Audio-Bitrate")) is int ab and >= 72_000 and <= 144_000 ? ab : 128_000;
        var idBuffer = new byte[64];
        byte[] pspId = Convert.TryFromBase64String(head.Get("PREMO-PSPID") ?? "", idBuffer, out int idLength) ? idBuffer[..idLength] : [];
        VideoParams video = DefaultVideo(bitrate, fps);

        (byte[] Sps, byte[] Pps) sets;
        try
        {
            sets = await GetParameterSetsAsync(video, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Info($"session: refused, the video encoder could not start: {e.Message}");
            await conn.WriteAsync(Forbidden(ReasonRefused), ct).ConfigureAwait(false);
            return;
        }

        byte[] iv = PremoCrypto.NewIv();
        PremoSession session = Sessions.Create(PremoCrypto.DeriveKey(_options.Pkey), iv, pspId, video, new AudioParams(audioBitrate), remote);
        _log.Info($"session {session.IdText}: PSPID={Convert.ToHexString(pspId)} user={DecodeUserName(head.Get("PREMO-UserName"))}");

        var sb = new StringBuilder(1024);
        sb.Append("HTTP/1.1 200 OK\r\n");
        sb.Append("SessionID: ").Append(session.IdText).Append("\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Pragma: no-cache\r\n");
        sb.Append("Content-Length: 0\r\n");
        sb.Append("PREMO-Version: ").Append(head.Get("PREMO-Version") ?? "0.3").Append("\r\n");
        sb.Append("PREMO-PS3-Nickname: ").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.Nickname))).Append("\r\n");
        sb.Append("PREMO-Video-Codec: ").Append(video.Codec).Append("\r\n");
        sb.Append("PREMO-Video-Resolution: 480x272\r\n");
        sb.Append("PREMO-Video-Resolution-Ability: 320x240,432x240,480x272\r\n");
        sb.Append("PREMO-Video-Bitrate: ").Append(video.BitrateBps.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("PREMO-Video-Bitrate-Ability: 256000-1024000\r\n");
        sb.Append("PREMO-Video-ClockFrequency: 90000\r\n");
        sb.Append("PREMO-Video-Framerate: ").Append(video.FpsText).Append("\r\n");
        sb.Append("PREMO-Video-Framerate-Ability: 7.5,10,15,30\r\n");
        sb.Append("PREMO-Video-Config: ").Append(H264Tools.BuildConfigHex(sets.Sps, sets.Pps)).Append("\r\n");
        sb.Append("PREMO-Exec-Mode: VSH\r\n");
        sb.Append("PREMO-Touch: off\r\n");
        sb.Append("PREMO-Audio-Codec: M4A\r\n");
        sb.Append("PREMO-Audio-SamplingRate: 48000\r\n");
        sb.Append("PREMO-Audio-Channels: 2\r\n");
        sb.Append("PREMO-Audio-Bitrate: ").Append(audioBitrate.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("PREMO-Audio-Bitrate-Ability: 72000-144000\r\n");
        sb.Append("PREMO-Audio-ClockFrequency: 90000\r\n");
        sb.Append("PREMO-Pad-Complete: on\r\n");
        sb.Append("PREMO-Pad-Assign: CROSS\r\n");
        sb.Append("PREMO-OTA: capable\r\n");
        sb.Append("PREMO-Trans-Mode: peer\r\n");
        sb.Append("PREMO-Nonce: ").Append(Convert.ToBase64String(PremoCrypto.NonceFromIv(iv))).Append("\r\n");
        sb.Append("\r\n");
        byte[] response = Encoding.ASCII.GetBytes(sb.ToString());
        _log.Wire("send session response", response);
        await conn.WriteAsync(response, ct).ConfigureAwait(false);
        Sessions.RaiseStarted(session);
    }

    private async Task<(byte[] Sps, byte[] Pps)> GetParameterSetsAsync(VideoParams p, CancellationToken ct)
    {
        await _probeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_parameterSets.TryGetValue((p.Codec, p.Fps), out var cached)) return cached;
            (byte[] Sps, byte[] Pps) sets = await _video.ProbeParameterSetsAsync(p, ct).ConfigureAwait(false);
            _parameterSets[(p.Codec, p.Fps)] = sets;
            _log.Info($"video: parameter sets for {p.Codec} {p.FpsText} fps: {H264Tools.BuildConfigHex(sets.Sps, sets.Pps)}");
            return sets;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    // ----------------------------------------------------------- video / audio

    private async Task HandleStreamAsync(HttpConn conn, Socket socket, HttpHead head, StreamKind kind, CancellationToken ct)
    {
        string name = kind == StreamKind.Video ? "video" : "audio";
        PremoSession? session = Sessions.Match(head.Get("SessionID"));
        if (session is null)
        {
            _log.Info($"{name}: refused, unknown SessionID \"{head.Get("SessionID")}\"");
            await conn.WriteAsync(Forbidden(ReasonRefused), ct).ConfigureAwait(false);
            return;
        }
        if (!PremoCrypto.TryValidateAuth(head.Get("PREMO-Auth"), session.Key, session.Iv, out byte[] pspMac))
        {
            _log.Info($"AUTH FAILED ({name}) session {session.IdText}: the PSP is paired with a different key");
            await conn.WriteAsync(Forbidden(ReasonRefused), ct).ConfigureAwait(false);
            return;
        }
        session.PspMac = pspMac;
        _log.Info($"AUTH OK ({name}) session {session.IdText} psp_mac={Convert.ToHexString(pspMac)}");

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime);
        session.ReplaceConnection(kind, connection);
        try
        {
            // Video only: the audio gate below measures the queue in the socket and needs the normal buffer.
            if (kind == StreamKind.Video) socket.SendBufferSize = VideoSendBufferBytes;
            await conn.WriteAsync(StreamOk, connection.Token).ConfigureAwait(false);
            var stats = new StreamStats(name, socket, () => session.Clock.ElapsedMilliseconds, _log);
            try
            {
                if (kind == StreamKind.Video)
                {
                    Sessions.OnVideoConnected(session);
                    await StreamVideoAsync(conn, session, connection, stats).ConfigureAwait(false);
                }
                else
                {
                    await StreamAudioAsync(conn, session, stats, connection.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                stats.Complete();
            }
        }
        finally
        {
            bool wasActive = session.ReleaseConnection(kind, connection);
            if (wasActive && kind == StreamKind.Video) Sessions.OnVideoDisconnected(session);
            _log.Info($"{name}: stream of session {session.IdText} closed");
        }
    }

    /// <summary>
    /// Send buffer of the video connection. The PSP takes at most about 17 KB at a time (its receive
    /// window), so anything more would only be video that waits inside Windows where nothing can be done
    /// about it: with the default 64 KB that was over a second of old picture after every hesitation of the
    /// link. With a buffer of the PSP's window a write blocks instead, the encoder is held back, and what
    /// is sent after the hesitation is new.
    /// </summary>
    internal const int VideoSendBufferBytes = 16 * 1024;

    private async Task StreamVideoAsync(HttpConn conn, PremoSession session, CancellationTokenSource connection, StreamStats stats)
    {
        using var packetizer = new StreamPacketizer(StreamKind.Video, NewSsrc(), session.Video.Fps, session.Key, session.Iv);
        ushort seq = 0;
        bool warnedSize = false;
        var governor = new BitrateGovernor();
        stats.WindowClosed = window =>
        {
            int current = session.Video.BitrateBps;
            int ceiling = ClampBitrate(session.RequestedBitrateBps);
            if (governor.OnWindow(window, current, ceiling, _options.AdaptiveBitrate, out string reason) is int bitrate)
                Sessions.RestartVideo(session, bitrate, reason);
        };
        while (!connection.IsCancellationRequested)
        {
            VideoParams p = session.Video;
            using var run = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
            if (!session.TryBeginVideoRun(p, run)) continue; // bitrate changed in between
            try
            {
                _log.Info($"video: encoder run at {p.BitrateBps} bps, next seq {seq}");
                await foreach (EncodedFrame frame in _video.StartAsync(p, session.Clock, run.Token).ConfigureAwait(false))
                {
                    if (frame.IsKey && frame.Data.Length > StreamPacketizer.MaxEncryptedPayload && !warnedSize)
                    {
                        warnedSize = true;
                        _log.Info($"video: key frame of {frame.Data.Length} bytes exceeds the PSP limit of {StreamPacketizer.MaxEncryptedPayload}");
                    }
                    ReadOnlyMemory<byte> chunk = packetizer.Build(seq++, frame.Pts90k, frame.Data, encrypt: frame.IsKey, keyFrame: frame.IsKey);
                    long writeStart = Stopwatch.GetTimestamp();
                    // Not run.Token: a restart must never cut a chunk in half or skip a sequence number.
                    await conn.WriteAsync(chunk, connection.Token).ConfigureAwait(false);
                    stats.OnFrameSent(chunk.Length, frame.IsKey, frame.Pts90k, Stopwatch.GetElapsedTime(writeStart).TotalMilliseconds);
                }
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested && !connection.IsCancellationRequested)
            {
                // change-bitrate, the bitrate governor or a new capture target: start a new run with the new parameters
            }
            finally
            {
                session.EndVideoRun(run);
            }
            // The source ended by itself (not a restart): close the stream.
            if (!run.IsCancellationRequested) break;
        }
    }

    private async Task StreamAudioAsync(HttpConn conn, PremoSession session, StreamStats stats, CancellationToken ct)
    {
        using var packetizer = new StreamPacketizer(StreamKind.Audio, NewSsrc(), 0, session.Key, session.Iv);
        ushort seq = 0;
        uint lead90k = (uint)Math.Max(0, _options.AudioLeadMs) * 90;
        if (lead90k != 0) _log.Info($"audio: timestamps lead the session clock by {_options.AudioLeadMs} ms (video does not wait for audio)");

        var gate = new AudioBacklogGate();
        await foreach (EncodedFrame frame in _audio.StartAsync(session.Audio, session.Clock, ct).ConfigureAwait(false))
        {
            ReadOnlyMemory<byte> payload = frame.Data;
            if (_options.AudioAdts) AdtsReader.SetMpeg2Id(frame.Data);
            else payload = payload[AdtsReader.HeaderLength(frame.Data)..];
            int onWire = StreamPacketizer.ChunkPrefixSize + StreamPacketizer.HeaderSize + payload.Length + StreamPacketizer.ChunkSuffixSize;
            if (!gate.Admit(stats.QueuedBytes(), onWire, out int skipped)) continue;
            if (skipped > 0)
                _log.Info($"audio: skipped {skipped} frames ({skipped * 1024 * 1000L / 48000} ms) because the link to the PSP was behind");
            ReadOnlyMemory<byte> chunk = packetizer.Build(seq++, frame.Pts90k + lead90k, payload.Span, encrypt: true, keyFrame: false);
            long writeStart = Stopwatch.GetTimestamp();
            await conn.WriteAsync(chunk, ct).ConfigureAwait(false);
            stats.OnFrameSent(chunk.Length, false, frame.Pts90k, Stopwatch.GetElapsedTime(writeStart).TotalMilliseconds);
        }
    }

    // -------------------------------------------------------------------- pad

    /// <summary>SIO_TCP_SET_ACK_FREQUENCY: after how many received segments an ACK goes out (Windows waits for a second one, or 40-200 ms).</summary>
    private const int SioTcpSetAckFrequency = unchecked((int)0x98000017);

    private async Task HandlePadAsync(HttpConn conn, Socket socket, HttpHead head, CancellationToken ct)
    {
        var state = new byte[PadState.Size];
        byte[] ok = Encoding.ASCII.GetBytes(PadOk);
        int total = 0, batches = 0, changes = 0, bunched = 0;
        // The PSP switches Nagle on for this connection (sub_242D4): a state is held back while the one before
        // it is unacknowledged. The host sends nothing here for 60 states, so its ACKs would be delayed ones,
        // and a button release would wait for them. Acknowledge every segment at once instead.
        try
        {
            socket.IOControl(SioTcpSetAckFrequency, BitConverter.GetBytes(1), null);
        }
        catch (SocketException e)
        {
            _log.Info($"pad: immediate acknowledgements not available ({e.SocketErrorCode})");
        }
        PadSnapshot previous = default;
        bool any = false;
        long previousAt = 0;
        try
        {
            while (true)
            {
                PremoSession? session = Sessions.Match(head.Get("SessionID"));
                if (session is null)
                {
                    _log.Info($"pad: refused, unknown SessionID \"{head.Get("SessionID")}\"");
                    await conn.WriteAsync(Forbidden(ReasonRefused), ct).ConfigureAwait(false);
                    return;
                }
                int remaining = ParseInt(head.Get("Content-Length")) ?? 0;
                if (remaining <= 0 || remaining > PadState.Size * 1024)
                {
                    _log.Info($"pad: bad Content-Length \"{head.Get("Content-Length")}\"");
                    await conn.WriteAsync(Forbidden(ReasonRefused), ct).ConfigureAwait(false);
                    return;
                }
                if (batches == 0) _log.Info($"pad: connection opened for session {session.IdText}, Content-Length {remaining}");

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime);
                int count = 0;
                PadSnapshot first = default, last = default;
                long firstAt = 0, lastAt = 0, gapMax = 0;
                for (; remaining >= PadState.Size; remaining -= PadState.Size)
                {
                    await conn.ReadExactAsync(state, linked.Token).ConfigureAwait(false);
                    long at = session.Clock.ElapsedMilliseconds;
                    last = PadState.Parse(state);
                    if (count == 0) { first = last; firstAt = at; }
                    else gapMax = Math.Max(gapMax, at - lastAt);
                    lastAt = at;
                    count++;
                    total++;
                    if (last.Dummy) continue;
                    // One line per button change: shows whether a press reached the host, when, and how long it lasted.
                    if (any && last.EventId > previous.EventId + 1)
                        _log.Info($"pad: the PSP's state counter jumped from {previous.EventId} to {last.EventId}");
                    if (!any || last.Buttons != previous.Buttons || last.Home != previous.Home || last.HomeLong != previous.HomeLong)
                    {
                        _log.Info($"pad: #{last.EventId} {last.Buttons}{(last.Home ? " +PS" : "")}{(last.HomeLong ? " +PS(long)" : "")}" +
                            (any ? $", {at - previousAt} ms after the state before" : ""));
                        changes++;
                        // Arrived with the state before it: the PSP (Nagle) or the link held both back.
                        if (any && at - previousAt <= 2) bunched++;
                    }
                    previous = last;
                    previousAt = at;
                    any = true;
                    _pad.OnPad(last);
                }
                if (remaining > 0) await conn.ReadExactAsync(new byte[remaining], linked.Token).ConfigureAwait(false);
                await conn.WriteAsync(ok, linked.Token).ConfigureAwait(false);
                batches++;
                // Arrival span vs. the span of the PSP's own timestamps shows how unevenly input crosses the link.
                _log.Wire($"pad batch: {count} states, last event {last.EventId}, buttons {last.Buttons}, " +
                    $"arrival span {lastAt - firstAt} ms (gap max {gapMax} ms), psp timestamp span {last.Timestamp - first.Timestamp}; last state", state);

                HttpHead? next = await conn.ReadHeadAsync(linked.Token).ConfigureAwait(false);
                if (next is null) return;
                if (!next.StartLine.StartsWith("POST " + PathPad + " ", StringComparison.Ordinal))
                {
                    _log.Info($"pad: unexpected request \"{next.StartLine}\" on the pad connection");
                    return;
                }
                head = next;
            }
        }
        finally
        {
            _log.Info($"pad: connection closed after {total} states in {batches} acknowledged batches; " +
                $"{changes} button changes, {bunched} of them arrived together with the state before");
        }
    }

    // ------------------------------------------------------------------- ctrl

    private async Task HandleCtrlAsync(HttpConn conn, HttpHead head, CancellationToken ct)
    {
        PremoSession? session = Sessions.Match(head.Get("SessionID"));
        if (session is null)
        {
            _log.Info($"ctrl: refused, unknown SessionID \"{head.Get("SessionID")}\"");
            await conn.WriteAsync(Forbidden(ReasonRefused), ct).ConfigureAwait(false);
            return;
        }
        string mode = head.Get("Mode") ?? "";
        _log.Info($"ctrl: session {session.IdText} Mode={mode} Bitrate={head.Get("Bitrate")} Max-Bitrate={head.Get("Max-Bitrate")}");
        if (mode == "change-bitrate" && ParseInt(head.Get("Bitrate")) is int requested)
            Sessions.ChangeBitrate(session, requested, ClampBitrate(requested));

        await conn.WriteAsync(CtrlOk, ct).ConfigureAwait(false);
        if (mode == "session-term") Sessions.End(session, "session-term");
    }

    // ---------------------------------------------------------------- helpers

    internal static string Forbidden(string reason) =>
        "HTTP/1.1 403 Forbidden\r\nConnection: close\r\nPragma: no-cache\r\nContent-Length: 0\r\n" +
        "PREMO-Version: 0.3\r\nPREMO-Application-Reason: " + reason + "\r\n\r\n";

    private static int? ParseInt(string? s) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int v) ? v : null;

    private static uint NewSsrc() => BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));

    private static string DecodeUserName(string? b64)
    {
        if (string.IsNullOrEmpty(b64)) return "(none)";
        var buffer = new byte[b64.Length];
        return Convert.TryFromBase64String(b64, buffer, out int n) ? Encoding.UTF8.GetString(buffer, 0, n) : "(not Base64)";
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Stop();
        Sessions.Dispose();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _probeGate.Dispose();
    }
}
