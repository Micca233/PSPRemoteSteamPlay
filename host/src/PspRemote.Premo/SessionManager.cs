using System.Diagnostics;
using System.Globalization;
using System.Net;

namespace PspRemote.Premo;

/// <summary>One Remote Play session (docs/03 sections 2 and 7).</summary>
public sealed class PremoSession
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private VideoParams _video;
    private int _requestedBitrateBps;
    private CancellationTokenSource? _videoRun;
    private CancellationTokenSource? _videoConnection;
    private CancellationTokenSource? _audioConnection;

    internal PremoSession(ulong id, byte[] key, byte[] iv, byte[] pspId, VideoParams video, AudioParams audio, IPAddress? remote)
    {
        Id = id;
        Key = key;
        Iv = iv;
        PspId = pspId;
        _video = video;
        _requestedBitrateBps = video.BitrateBps;
        Audio = audio;
        Remote = remote;
    }

    public ulong Id { get; }

    /// <summary>SessionID as it appears in headers: 16 decimal digits.</summary>
    public string IdText => Id.ToString("D16", CultureInfo.InvariantCulture);

    public byte[] Key { get; }
    public byte[] Iv { get; }
    public byte[] PspId { get; }
    public byte[]? PspMac { get; internal set; }
    public AudioParams Audio { get; }
    public IPAddress? Remote { get; }

    /// <summary>Shared time base of the audio and video streams.</summary>
    public Stopwatch Clock { get; } = Stopwatch.StartNew();

    public VideoParams Video
    {
        get { lock (_gate) return _video; }
    }

    /// <summary>Video bitrate the PSP last asked for, before the host's limit and the link adaptation.</summary>
    public int RequestedBitrateBps
    {
        get { lock (_gate) return _requestedBitrateBps; }
    }

    public CancellationToken Lifetime => _lifetime.Token;

    internal bool VideoSeen { get; set; }
    internal bool Ended { get; set; }
    internal Timer? Watchdog { get; set; }

    /// <summary>
    /// The PSP asked for a bitrate. Returns false when nothing changes. A running encoder is cancelled so the stream restarts.
    /// </summary>
    /// <param name="requestedBps">What the PSP asked for.</param>
    /// <param name="bps">What it gets (within the host's limit).</param>
    internal bool SetBitrate(int requestedBps, int bps)
    {
        lock (_gate)
        {
            _requestedBitrateBps = requestedBps;
            if (_video.BitrateBps == bps) return false;
            _video = _video with { BitrateBps = bps };
            _videoRun?.Cancel();
            return true;
        }
    }

    /// <summary>Restarts the encoder run at <paramref name="bps"/>, also when that is the current bitrate (frames queued in the encoder are discarded).</summary>
    internal void RestartVideo(int bps)
    {
        lock (_gate)
        {
            _video = _video with { BitrateBps = bps }; // always a new instance: TryBeginVideoRun compares references
            _videoRun?.Cancel();
        }
    }

    /// <summary>Registers the encoder run for <paramref name="p"/>; false when the parameters changed meanwhile.</summary>
    internal bool TryBeginVideoRun(VideoParams p, CancellationTokenSource run)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_video, p)) return false;
            _videoRun = run;
            return true;
        }
    }

    internal void EndVideoRun(CancellationTokenSource run)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_videoRun, run)) _videoRun = null;
        }
    }

    /// <summary>A new stream connection of a kind replaces the previous one.</summary>
    internal void ReplaceConnection(StreamKind kind, CancellationTokenSource connection)
    {
        CancellationTokenSource? old;
        lock (_gate)
        {
            if (kind == StreamKind.Video) { old = _videoConnection; _videoConnection = connection; }
            else { old = _audioConnection; _audioConnection = connection; }
        }
        old?.Cancel();
    }

    /// <summary>True when <paramref name="connection"/> was still the active one of its kind.</summary>
    internal bool ReleaseConnection(StreamKind kind, CancellationTokenSource connection)
    {
        lock (_gate)
        {
            if (kind == StreamKind.Video)
            {
                if (!ReferenceEquals(_videoConnection, connection)) return false;
                _videoConnection = null;
            }
            else
            {
                if (!ReferenceEquals(_audioConnection, connection)) return false;
                _audioConnection = null;
            }
            return true;
        }
    }

    internal void Cancel() => _lifetime.Cancel();
}

/// <summary>Keeps at most one session alive and enforces the timeouts of docs/03 section 7.</summary>
public sealed class SessionManager : IDisposable
{
    private readonly IPadSink _pad;
    private readonly IPremoLog _log;
    private readonly object _gate = new();
    private PremoSession? _current;

    public SessionManager(IPadSink pad, IPremoLog log)
    {
        _pad = pad;
        _log = log;
    }

    /// <summary>Session is destroyed when no /video connection arrives within this time.</summary>
    public TimeSpan NoVideoTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Session is destroyed when a dropped /video connection is not re-established within this time.</summary>
    public TimeSpan VideoReconnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public PremoSession? Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>Raised after the 200 session response was sent.</summary>
    public event Action<PremoSession>? SessionStarted;

    /// <summary>Raised the first time /video passes authentication in a session.</summary>
    public event Action<PremoSession>? VideoAuthenticated;

    /// <summary>Raised when the video bitrate of the session changed.</summary>
    public event Action<PremoSession>? SessionChanged;

    /// <summary>
    /// Raised synchronously when a session is created, before the session response is sent and before
    /// any stream starts. Handlers may block for a moment (the PSP waits for the response), e.g. to
    /// change the display mode before capture begins.
    /// </summary>
    public event Action<PremoSession>? SessionCreated;

    public event Action<PremoSession>? SessionEnded;

    internal PremoSession Create(byte[] key, byte[] iv, byte[] pspId, VideoParams video, AudioParams audio, IPAddress? remote)
    {
        PremoSession? old;
        PremoSession created;
        lock (_gate)
        {
            old = _current;
            ulong id = ((ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() & 0xFFFFFFFF) | 1;
            if (old is not null && old.Id == id) id += 2; // keep IDs distinct and odd
            created = new PremoSession(id, key, iv, pspId, video, audio, remote);
            _current = created;
        }
        if (old is not null) Finish(old, "replaced by a new session");
        _pad.OnSessionStart();
        ArmWatchdog(created, NoVideoTimeout, "no /video connection");
        _log.Info($"session {created.IdText}: created for {remote}, {video.BitrateBps} bps, {video.FpsText} fps");
        SessionCreated?.Invoke(created);
        return created;
    }

    internal void RaiseStarted(PremoSession s) => SessionStarted?.Invoke(s);

    /// <summary>Returns the current session when the SessionID header matches it.</summary>
    internal PremoSession? Match(string? sessionIdHeader)
    {
        PremoSession? s = Current;
        return s is not null && sessionIdHeader == s.IdText ? s : null;
    }

    internal void ChangeBitrate(PremoSession s, int requestedBps, int bps)
    {
        if (!s.SetBitrate(requestedBps, bps)) return;
        _log.Info($"session {s.IdText}: bitrate changed to {bps} bps");
        SessionChanged?.Invoke(s);
    }

    /// <summary>Restarts the video encoder of <paramref name="s"/> at another bitrate, or at the same one to make it pick up a new capture target or drop queued frames.</summary>
    public void RestartVideo(PremoSession s, int bps, string reason)
    {
        int before = s.Video.BitrateBps;
        s.RestartVideo(bps);
        _log.Info(before == bps
            ? $"session {s.IdText}: video restarted at {bps} bps: {reason}"
            : $"session {s.IdText}: bitrate {before} -> {bps} bps: {reason}");
        if (before != bps) SessionChanged?.Invoke(s);
    }

    internal void OnVideoConnected(PremoSession s)
    {
        bool first;
        lock (_gate)
        {
            if (s.Ended) return;
            first = !s.VideoSeen;
            s.VideoSeen = true;
            s.Watchdog?.Dispose();
            s.Watchdog = null;
        }
        if (first) VideoAuthenticated?.Invoke(s);
    }

    internal void OnVideoDisconnected(PremoSession s) => ArmWatchdog(s, VideoReconnectTimeout, "video connection lost");

    public void End(PremoSession s, string reason)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, s)) return;
            _current = null;
        }
        Finish(s, reason);
    }

    private void ArmWatchdog(PremoSession s, TimeSpan after, string reason)
    {
        lock (_gate)
        {
            if (s.Ended) return;
            s.Watchdog?.Dispose();
            s.Watchdog = new Timer(_ => End(s, reason), null, after, Timeout.InfiniteTimeSpan);
        }
    }

    private void Finish(PremoSession s, string reason)
    {
        lock (_gate)
        {
            if (s.Ended) return;
            s.Ended = true;
            s.Watchdog?.Dispose();
            s.Watchdog = null;
        }
        s.Cancel();
        _log.Info($"session {s.IdText}: ended ({reason})");
        _pad.OnSessionEnd();
        SessionEnded?.Invoke(s);
    }

    public void Dispose()
    {
        PremoSession? s = Current;
        if (s is not null) End(s, "server stopped");
    }
}
