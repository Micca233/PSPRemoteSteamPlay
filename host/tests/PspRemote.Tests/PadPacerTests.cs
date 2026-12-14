using PspRemote.Host;
using PspRemote.Premo;

namespace PspRemote.Tests;

public class PadPacerTests
{
    private static PadSnapshot State(PadButtons buttons, byte lx = 128) => new(buttons, false, false, false, lx, 128, 128, 128, 0, 0);

    /// <summary>Applies everything that is due at each millisecond and returns (time, state) of what was applied.</summary>
    private static List<(long At, PadSnapshot State)> Run(PadPacer pacer, long from, long to)
    {
        var applied = new List<(long, PadSnapshot)>();
        for (long now = from; now <= to; now++)
            while (pacer.TryTake(now, out PadSnapshot s)) applied.Add((now, s));
        return applied;
    }

    [Fact]
    public void PressAndReleaseArrivingTogether_AreBothApplied_WithTheHoldBetweenThem()
    {
        var pacer = new PadPacer();
        pacer.Add(State(PadButtons.Cross));
        pacer.Add(State(PadButtons.None));
        pacer.Add(State(PadButtons.Cross));
        pacer.Add(State(PadButtons.None));

        List<(long At, PadSnapshot State)> applied = Run(pacer, 1000, 1500);

        Assert.Equal([PadButtons.Cross, PadButtons.None, PadButtons.Cross, PadButtons.None], applied.Select(a => a.State.Buttons));
        Assert.Equal(1000, applied[0].At);
        for (int i = 1; i < applied.Count; i++) Assert.Equal(PadPacer.HoldMs, applied[i].At - applied[i - 1].At);
        Assert.Null(pacer.DueInMs(1500));
    }

    [Fact]
    public void StatesFurtherApartThanTheHold_PassStraightThrough()
    {
        var pacer = new PadPacer();
        pacer.Add(State(PadButtons.Cross));
        Assert.True(pacer.TryTake(1000, out _));
        pacer.Add(State(PadButtons.None));
        Assert.True(pacer.TryTake(1000 + PadPacer.HoldMs, out PadSnapshot released));
        Assert.Equal(PadButtons.None, released.Buttons);
    }

    [Fact]
    public void StickMovement_IsNeverHeldBack_AndOnlyItsLatestPositionWaitsBehindAButtonChange()
    {
        var pacer = new PadPacer();
        pacer.Add(State(PadButtons.None, lx: 10));
        pacer.Add(State(PadButtons.None, lx: 20));
        Assert.True(pacer.TryTake(1000, out PadSnapshot moved));
        Assert.Equal(20, moved.LX);                       // stick only: applied at once, latest position

        pacer.Add(State(PadButtons.Cross, lx: 30));
        Assert.True(pacer.TryTake(1001, out _));          // first button change: at once
        pacer.Add(State(PadButtons.None, lx: 40));        // release 1 ms later: must wait
        pacer.Add(State(PadButtons.None, lx: 50));
        pacer.Add(State(PadButtons.None, lx: 60));
        Assert.False(pacer.TryTake(1002, out _));
        Assert.Equal(PadPacer.HoldMs - 1, pacer.DueInMs(1002));
        Assert.True(pacer.TryTake(1001 + PadPacer.HoldMs, out PadSnapshot release));
        Assert.Equal(60, release.LX);
        Assert.False(pacer.TryTake(2000, out _));
    }

    [Fact]
    public void LongBacklog_IsWorkedOffFaster_SoInputLagStaysBounded()
    {
        var pacer = new PadPacer();
        for (int i = 0; i < 20; i++) pacer.Add(State(i % 2 == 0 ? PadButtons.Cross : PadButtons.None));

        List<(long At, PadSnapshot State)> applied = Run(pacer, 0, 2000);

        Assert.Equal(20, applied.Count);
        Assert.True(applied[^1].At < 19 * PadPacer.HoldMs * 3 / 4, $"took {applied[^1].At} ms");
    }
}
