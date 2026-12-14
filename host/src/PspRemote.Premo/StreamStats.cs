using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace PspRemote.Premo;

/// <summary>
/// Per-second statistics of one video or audio stream connection, written to the log as one line.
/// They show where latency builds up: in the encoder (age), in the socket (write time, unsent bytes)
/// or on the Wi-Fi link (RTT, retransmissions).
/// </summary>
internal sealed class StreamStats
{
    public const int WindowMs = 1000;

    // _WSAIORW(IOC_VENDOR, 39); Windows 10 1703 and later.
    private const int SioTcpInfo = unchecked((int)0xD8000027);
    private const int TcpInfoV0Size = 88;

    private readonly string _name;
    private readonly Socket? _socket;
    private readonly Func<long> _nowMs;
    private readonly IPremoLog _log;
    private readonly byte[] _tcpInfo = new byte[TcpInfoV0Size];
    private bool _tcpInfoAvailable;
    private ulong _bytesOutBase;
    private uint _retransBase;
    private long _appBytes;

    private long _windowStart;
    private long _lastFrameAt = -1;
    private int _frames, _keyFrames;
    private long _bytes;
    private int _maxFrameBytes;
    private double _writeMsTotal, _writeMsMax;
    private long _gapMax;
    private long _ageMin = long.MaxValue, _ageMax = long.MinValue;

    /// <param name="socket">Source of the TCP counters; null leaves them out.</param>
    /// <param name="nowMs">The session clock in milliseconds (the time base of the frame timestamps).</param>
    public StreamStats(string name, Socket? socket, Func<long> nowMs, IPremoLog log)
    {
        _name = name;
        _socket = socket;
        _nowMs = nowMs;
        _log = log;
        _windowStart = nowMs();
        if (socket is not null && OperatingSystem.IsWindows() && TryReadTcpInfo())
        {
            _tcpInfoAvailable = true;
            _bytesOutBase = BytesOut;
            _retransBase = BytesRetrans;
        }
        log.Info($"stats {name}: started, socket send buffer {(socket is null ? "?" : socket.SendBufferSize.ToString(CultureInfo.InvariantCulture))} B, " +
            $"tcp counters {(_tcpInfoAvailable ? "on" : "off")}");
    }

    /// <summary>Called with the summary of every finished window, on the thread that sent its last frame.</summary>
    public Action<StreamWindow>? WindowClosed { get; set; }

    /// <summary>Bytes written to the socket that the peer has not acknowledged yet (unsent + in flight); -1 when unknown.</summary>
    public long QueuedBytes()
    {
        if (!_tcpInfoAvailable || !TryReadTcpInfo()) return -1;
        return Math.Max(0, _appBytes - (long)(BytesOut - _bytesOutBase)) + BytesInFlight;
    }

    /// <param name="chunkBytes">Bytes handed to the socket for this frame (chunk framing included).</param>
    /// <param name="pts90k">Timestamp of the frame on the session clock.</param>
    /// <param name="writeMs">How long the socket write took; long writes mean the send buffer is full.</param>
    public void OnFrameSent(int chunkBytes, bool keyFrame, uint pts90k, double writeMs)
    {
        long now = _nowMs();
        _appBytes += chunkBytes;
        _frames++;
        if (keyFrame) _keyFrames++;
        _bytes += chunkBytes;
        _maxFrameBytes = Math.Max(_maxFrameBytes, chunkBytes);
        _writeMsTotal += writeMs;
        _writeMsMax = Math.Max(_writeMsMax, writeMs);
        if (_lastFrameAt >= 0) _gapMax = Math.Max(_gapMax, now - _lastFrameAt);
        _lastFrameAt = now;
        long age = now - pts90k / 90;
        _ageMin = Math.Min(_ageMin, age);
        _ageMax = Math.Max(_ageMax, age);
        if (now - _windowStart >= WindowMs) Flush(now);
    }

    /// <summary>Writes the statistics of the unfinished window.</summary>
    public void Complete()
    {
        if (_frames > 0) Flush(_nowMs());
    }

    private void Flush(long now)
    {
        double seconds = Math.Max(1, now - _windowStart) / 1000.0;
        double kbps = _bytes * 8 / seconds / 1000;
        var line = new StringBuilder(200);
        line.Append(CultureInfo.InvariantCulture,
            $"stats {_name}: {_frames} fr ({_keyFrames} key) in {seconds:0.00} s, {kbps:0} kbps, frame max {_maxFrameBytes / 1024.0:0.0} KB, " +
            $"write avg {_writeMsTotal / _frames:0.0} / max {_writeMsMax:0} ms, gap max {_gapMax} ms, age {_ageMin}..{_ageMax} ms");

        if (_tcpInfoAvailable && TryReadTcpInfo())
        {
            // Bytes the application wrote that TCP has not put on the wire yet.
            long unsent = Math.Max(0, _appBytes - (long)(BytesOut - _bytesOutBase));
            long inFlight = BytesInFlight;
            long queued = unsent + inFlight;
            string backlog = kbps > 0 ? (queued * 8 / kbps).ToString("0", CultureInfo.InvariantCulture) : "?";
            line.Append(CultureInfo.InvariantCulture,
                $"; tcp rtt {RttUs / 1000.0:0.0} ms, in flight {inFlight / 1024.0:0.0} KB, unsent {unsent / 1024.0:0.0} KB, " +
                $"retrans {BytesRetrans - _retransBase} B total, backlog ~{backlog} ms");
        }
        _log.Info(line.ToString());
        var window = new StreamWindow(_frames, _ageMax, (long)_writeMsTotal);

        _windowStart = now;
        _frames = _keyFrames = _maxFrameBytes = 0;
        _bytes = 0;
        _writeMsTotal = _writeMsMax = 0;
        _gapMax = 0;
        _ageMin = long.MaxValue;
        _ageMax = long.MinValue;
        WindowClosed?.Invoke(window);
    }

    // TCP_INFO_v0 field offsets
    private uint RttUs => BinaryPrimitives.ReadUInt32LittleEndian(_tcpInfo.AsSpan(20));
    private uint BytesInFlight => BinaryPrimitives.ReadUInt32LittleEndian(_tcpInfo.AsSpan(28));
    private ulong BytesOut => BinaryPrimitives.ReadUInt64LittleEndian(_tcpInfo.AsSpan(48));
    private uint BytesRetrans => BinaryPrimitives.ReadUInt32LittleEndian(_tcpInfo.AsSpan(68));

    private bool TryReadTcpInfo()
    {
        try
        {
            return _socket!.IOControl(SioTcpInfo, new byte[4], _tcpInfo) >= TcpInfoV0Size;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or PlatformNotSupportedException)
        {
            _tcpInfoAvailable = false;
            return false;
        }
    }
}
