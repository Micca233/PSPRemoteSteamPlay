using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// Spaces out PSP pad states that arrive bunched together. The PSP sends a state when something changes,
/// over TCP with Nagle on; whenever the link hesitates, a press and its release (or several presses) reach
/// the host in one packet. Applied in the same instant, the press never shows up in what a game reads from
/// the controller. So every button state stays for at least <see cref="HoldMs"/> before the next one is
/// applied. States that arrive further apart than that pass straight through.
/// </summary>
internal sealed class PadPacer
{
    /// <summary>Two frames of a game polling at 60 Hz, plus the slack of the timer that ends the hold.</summary>
    public const int HoldMs = 40;

    /// <summary>With this many button changes waiting the hold shrinks to one frame, so input lag stays bounded.</summary>
    private const int HurryAbove = 6, HurryHoldMs = 16;

    private readonly List<PadSnapshot> _waiting = [];
    private PadSnapshot _applied;
    private long _changedAt = long.MinValue / 2;

    public void Reset()
    {
        _waiting.Clear();
        _applied = default;
        _changedAt = long.MinValue / 2;
    }

    public void Add(PadSnapshot s)
    {
        // Stick movement between two button changes: only where the stick ended up matters.
        if (_waiting.Count > 0 && SameButtons(_waiting[^1], s)) _waiting[^1] = s;
        else _waiting.Add(s);
    }

    /// <summary>The next state, when it may be applied at <paramref name="nowMs"/>.</summary>
    public bool TryTake(long nowMs, out PadSnapshot s)
    {
        s = default;
        if (_waiting.Count == 0) return false;
        bool change = !SameButtons(_waiting[0], _applied);
        if (change && nowMs - _changedAt < Hold) return false;
        s = _waiting[0];
        _waiting.RemoveAt(0);
        _applied = s;
        if (change) _changedAt = nowMs;
        return true;
    }

    /// <summary>Milliseconds until <see cref="TryTake"/> has something again; null when nothing waits.</summary>
    public int? DueInMs(long nowMs) => _waiting.Count == 0 ? null : (int)Math.Max(0, _changedAt + Hold - nowMs);

    private int Hold => _waiting.Count > HurryAbove ? HurryHoldMs : HoldMs;

    private static bool SameButtons(PadSnapshot a, PadSnapshot b) =>
        a.Buttons == b.Buttons && a.Home == b.Home && a.HomeLong == b.HomeLong;
}
