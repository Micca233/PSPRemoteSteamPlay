namespace PspRemote.Premo;

/// <summary>What one second of a stream connection looked like; input of <see cref="BitrateGovernor"/>.</summary>
/// <param name="AgeMaxMs">Largest (send time - frame timestamp): how long a single frame waited because the socket was not writable.</param>
/// <param name="BlockedMs">Time the sender spent waiting in socket writes during the window.</param>
internal readonly record struct StreamWindow(int Frames, long AgeMaxMs, long BlockedMs);

/// <summary>
/// Keeps the video bitrate at what the link to the PSP carries. TCP never drops anything, so a link that
/// is slower than the stream turns every missing kilobit into latency. The video socket has a small send
/// buffer (<see cref="PremoHttpServer.VideoSendBufferBytes"/>), so a slow link shows up at once as writes
/// that block: the encoder is held back (frames are produced later instead of queueing) and the frame rate
/// drops. The cure is to restart the encoder at a lower bitrate. When the link stays clean the bitrate
/// climbs back in steps.
/// </summary>
internal sealed class BitrateGovernor
{
    /// <summary>Lowest bitrate the governor goes to; below it 480x272 at 30 fps is not worth watching.</summary>
    public const int FloorBps = 192_000;

    /// <summary>A window is congested when a frame waited this long for the socket ...</summary>
    public const long AgeLimitMs = 250;

    /// <summary>... or when the sender spent this much of the window waiting for the socket.</summary>
    public const long BlockedLimitMs = 300;

    /// <summary>Windows ignored after a restart: the new run opens with a large key frame.</summary>
    public const int HoldWindows = 3;

    /// <summary>
    /// Clean windows in a row before the bitrate is raised one step. Every change of bitrate restarts the
    /// encoder, which freezes the picture for about half a second, so raising is not hurried.
    /// </summary>
    public const int CleanWindowsToRaise = 30;

    /// <summary>A raise that congests the link within this many windows is taken back and not retried for a while.</summary>
    public const int ProbeWindows = 15;

    public const int SoftCeilingWindows = 300;

    private const int HistoryLength = 4, CongestedToLower = 2;

    private readonly Queue<bool> _history = new();
    private int _hold = HoldWindows;
    private int _clean;
    private int _sinceRaise = int.MaxValue;
    private int _beforeRaise;
    private int _softCeiling = int.MaxValue;
    private int _softCeilingLeft;

    /// <summary>
    /// Feeds one window. Returns the bitrate to restart the encoder with, or null to leave the stream alone.
    /// At the floor nothing more is done: with the small send buffer nothing old is queued that a restart
    /// could discard, and a restart freezes the picture for longer than what it would save.
    /// </summary>
    /// <param name="ceiling">What the PSP asked for, within the configured limit.</param>
    /// <param name="adaptive">False: only follow the ceiling.</param>
    public int? OnWindow(StreamWindow window, int current, int ceiling, bool adaptive, out string reason)
    {
        reason = "";
        if (_softCeilingLeft > 0 && --_softCeilingLeft == 0) _softCeiling = int.MaxValue;
        if (_sinceRaise != int.MaxValue) _sinceRaise++;

        if (current > ceiling || (!adaptive && current != ceiling))
        {
            reason = "bitrate limit changed";
            return Restarted(ceiling);
        }
        if (!adaptive) return null;
        if (_hold > 0)
        {
            _hold--;
            return null;
        }

        bool congested = window.AgeMaxMs >= AgeLimitMs || window.BlockedMs >= BlockedLimitMs;
        _history.Enqueue(congested);
        if (_history.Count > HistoryLength) _history.Dequeue();

        if (congested)
        {
            _clean = 0;
            if (_history.Count(c => c) < CongestedToLower) return null;
            string evidence = $"frames waited up to {window.AgeMaxMs} ms for the socket, {window.BlockedMs} ms of the last second were spent waiting for it";
            int floor = Math.Min(FloorBps, ceiling);
            int lower = Math.Max(floor, Step(current * 7 / 10));
            if (_sinceRaise <= ProbeWindows)
            {
                // The last raise was too much for this link: go back and stay there for a while.
                lower = _beforeRaise;
                _softCeiling = _beforeRaise;
                _softCeilingLeft = SoftCeilingWindows;
                _sinceRaise = int.MaxValue;
            }
            if (lower >= current) return null;
            reason = $"link congested ({evidence})";
            return Restarted(lower);
        }

        _clean++;
        int limit = Math.Min(ceiling, _softCeiling);
        if (_clean < CleanWindowsToRaise || current >= limit) return null;
        _beforeRaise = current;
        _sinceRaise = 0;
        reason = $"link clean for {_clean} s";
        return Restarted(Math.Min(limit, Step(current * 14 / 10)));
    }

    private int Restarted(int bitrate)
    {
        _history.Clear();
        _hold = HoldWindows;
        _clean = 0;
        return bitrate;
    }

    /// <summary>Rounds to 16 kbps so the log and the tray show tidy numbers.</summary>
    private static int Step(int bps) => Math.Max(16_000, bps / 16_000 * 16_000);
}

/// <summary>
/// Decides which audio frames to leave out while the link to the PSP is behind. Audio frames can be left
/// out (a short gap is heard), video frames cannot; sending every frame over a link that is behind would
/// only make the sound later and later. Frames are skipped while more than <see cref="SkipAboveMs"/> of
/// audio is queued towards the PSP, until less than <see cref="ResumeBelowMs"/> is.
/// </summary>
internal sealed class AudioBacklogGate
{
    public const int SkipAboveMs = 500, ResumeBelowMs = 250;

    private const double FramesPerSecond = 48000 / 1024.0;

    /// <summary>Running mean of what one frame puts on the wire: the encoder's real bitrate, whatever was negotiated.</summary>
    private double _chunkBytes;
    private bool _skipping;
    private int _skipped;

    /// <summary>True: send the frame. <paramref name="skippedBefore"/> is then the number of frames left out just before it.</summary>
    /// <param name="queuedBytes">Bytes written but not yet acknowledged by the PSP; -1 (unknown) admits every frame.</param>
    /// <param name="chunkBytes">Size of this frame on the wire, chunk framing included.</param>
    public bool Admit(long queuedBytes, int chunkBytes, out int skippedBefore)
    {
        skippedBefore = 0;
        _chunkBytes = _chunkBytes == 0 ? chunkBytes : _chunkBytes + (chunkBytes - _chunkBytes) / 32;
        long limitMs = _skipping ? ResumeBelowMs : SkipAboveMs;
        if (queuedBytes > _chunkBytes * FramesPerSecond * limitMs / 1000)
        {
            _skipping = true;
            _skipped++;
            return false;
        }
        skippedBefore = _skipped;
        _skipping = false;
        _skipped = 0;
        return true;
    }
}
