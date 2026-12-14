using PspRemote.Host;
using PspRemote.Premo;
using PspRemote.Premo.Testing;

namespace PspRemote.Tests;

public class BitrateGovernorTests
{
    private static readonly StreamWindow Clean = new(Frames: 30, AgeMaxMs: 1, BlockedMs: 5);
    private static readonly StreamWindow Blocked = new(Frames: 22, AgeMaxMs: 600, BlockedMs: 700);

    /// <summary>Feeds windows, applying every decision like the server does; returns the bitrate after each window.</summary>
    private static List<int> Run(BitrateGovernor governor, int start, int ceiling, IEnumerable<StreamWindow> windows, bool adaptive = true)
    {
        var bitrates = new List<int>();
        int current = start;
        foreach (StreamWindow window in windows)
        {
            if (governor.OnWindow(window, current, ceiling, adaptive, out string reason) is int next)
            {
                Assert.NotEqual("", reason);
                current = next;
            }
            bitrates.Add(current);
        }
        return bitrates;
    }

    private static IEnumerable<StreamWindow> Repeat(StreamWindow window, int count) => Enumerable.Repeat(window, count);

    [Fact]
    public void CleanLink_AtTheCeiling_IsLeftAlone()
    {
        List<int> bitrates = Run(new BitrateGovernor(), 768_000, 768_000, Repeat(Clean, 120));
        Assert.All(bitrates, b => Assert.Equal(768_000, b));
    }

    [Fact]
    public void TwoCongestedWindows_LowerTheBitrateByAboutAThird_OneDoesNot()
    {
        var governor = new BitrateGovernor();
        IEnumerable<StreamWindow> windows = [.. Repeat(Clean, BitrateGovernor.HoldWindows), Blocked, Clean, Clean, Clean, Clean, Blocked, Clean, Blocked];
        List<int> bitrates = Run(governor, 768_000, 768_000, windows);
        Assert.All(bitrates.Take(bitrates.Count - 1), b => Assert.Equal(768_000, b));
        Assert.Equal(528_000, bitrates[^1]);
    }

    [Fact]
    public void ManyShortWaitsForTheSocket_CountAsCongestion()
    {
        // No frame waited long, but the sender spent almost half the second waiting: the link carries less than the stream.
        var slow = new StreamWindow(Frames: 19, AgeMaxMs: 60, BlockedMs: 450);
        List<int> bitrates = Run(new BitrateGovernor(), 768_000, 768_000, [.. Repeat(Clean, BitrateGovernor.HoldWindows), slow, slow]);
        Assert.Equal(528_000, bitrates[^1]);
    }

    [Fact]
    public void WindowsRightAfterARestart_AreIgnored()
    {
        List<int> bitrates = Run(new BitrateGovernor(), 768_000, 768_000, Repeat(Blocked, BitrateGovernor.HoldWindows + 1));
        Assert.All(bitrates, b => Assert.Equal(768_000, b));
    }

    [Fact]
    public void PersistentCongestion_StopsAtTheFloor_AndLeavesTheStreamAloneThere()
    {
        var governor = new BitrateGovernor();
        List<int> bitrates = Run(governor, 768_000, 768_000, Repeat(Blocked, 60));
        Assert.Equal(BitrateGovernor.FloorBps, bitrates[^1]);
        Assert.Equal([768_000, 528_000, 368_000, 256_000, 192_000], bitrates.Distinct().ToArray());

        var stalled = new StreamWindow(Frames: 10, AgeMaxMs: 1500, BlockedMs: 1500);
        for (int i = 0; i < 10; i++) Assert.Null(governor.OnWindow(stalled, BitrateGovernor.FloorBps, 768_000, true, out _));
    }

    [Fact]
    public void CleanLink_BelowTheCeiling_ClimbsBackInSteps()
    {
        int windows = BitrateGovernor.HoldWindows + BitrateGovernor.CleanWindowsToRaise;
        List<int> bitrates = Run(new BitrateGovernor(), 256_000, 768_000, Repeat(Clean, 4 * windows));
        Assert.Equal([256_000, 352_000, 480_000, 672_000, 768_000], bitrates.Distinct().ToArray());
        Assert.Equal(256_000, bitrates[windows - 2]);
        Assert.Equal(352_000, bitrates[windows - 1]);
    }

    [Fact]
    public void RaiseThatCongestsTheLink_IsTakenBack_AndNotRetriedForAWhile()
    {
        var governor = new BitrateGovernor();
        int toRaise = BitrateGovernor.HoldWindows + BitrateGovernor.CleanWindowsToRaise;
        List<int> bitrates = Run(governor, 352_000, 768_000, [.. Repeat(Clean, toRaise), .. Repeat(Clean, BitrateGovernor.HoldWindows), Blocked, Blocked]);
        Assert.Equal(480_000, bitrates[^3]);
        Assert.Equal(352_000, bitrates[^1]);

        // Clean again, but the bitrate that just failed is not tried again until the soft ceiling expires.
        List<int> later = Run(governor, 352_000, 768_000, Repeat(Clean, BitrateGovernor.SoftCeilingWindows - 10));
        Assert.All(later, b => Assert.Equal(352_000, b));
        List<int> afterwards = Run(governor, 352_000, 768_000, Repeat(Clean, 15));
        Assert.Equal(352_000, afterwards[0]);
        Assert.Equal(480_000, afterwards[^1]);
    }

    [Fact]
    public void LoweredLimit_AppliesAtOnce_EvenWithoutAdaptation()
    {
        var governor = new BitrateGovernor();
        Assert.Equal(512_000, governor.OnWindow(Clean, 768_000, 512_000, adaptive: true, out _));
        Assert.Equal(512_000, new BitrateGovernor().OnWindow(Clean, 768_000, 512_000, adaptive: false, out _));
    }

    [Fact]
    public void WithoutAdaptation_TheBitrateFollowsTheLimit_AndIgnoresCongestion()
    {
        var governor = new BitrateGovernor();
        Assert.Equal(768_000, governor.OnWindow(Clean, 512_000, 768_000, adaptive: false, out _));
        List<int> bitrates = Run(governor, 768_000, 768_000, Repeat(Blocked, 20), adaptive: false);
        Assert.All(bitrates, b => Assert.Equal(768_000, b));
    }
}

public class AudioTimelineTests
{
    private const long Frame = AdtsReader.TicksPerFrame;

    [Fact]
    public void SteadyBlocks_GetContiguousTimestamps()
    {
        var timeline = new AudioTimeline();
        for (int i = 0; i < 200; i++) Assert.Equal(0, timeline.OnBlock(10_000 + i * Frame));
        Assert.Equal(10_000 - Frame, timeline.TimestampOf(0));
        Assert.Equal(10_000 - Frame + 150 * Frame, timeline.TimestampOf(150));
    }

    [Fact]
    public void BlocksDeliveredLateInABurst_DoNotMoveTheTimeline()
    {
        // A busy host: nothing for 300 ms, then the 14 blocks captured meanwhile arrive at once.
        var timeline = new AudioTimeline();
        long now = 10_000;
        for (int i = 0; i < 50; i++) Assert.Equal(0, timeline.OnBlock(now += Frame));
        now += 14 * Frame;
        for (int i = 0; i < 14; i++) Assert.Equal(0, timeline.OnBlock(now));
        for (int i = 0; i < 100; i++) Assert.Equal(0, timeline.OnBlock(now += Frame));
        Assert.Equal(10_000, timeline.TimestampOf(0));
    }

    [Fact]
    public void LostAudio_MovesTheTimelineForwardByWhatIsMissing_Once()
    {
        var timeline = new AudioTimeline();
        long now = 10_000;
        for (int i = 0; i < 50; i++) timeline.OnBlock(now += Frame);
        long lost = 90 * 120; // 120 ms of capture never arrived
        now += lost;
        var jumps = new List<long>();
        for (int i = 0; i < 100; i++) jumps.Add(timeline.OnBlock(now += Frame));

        Assert.Equal([lost], jumps.Where(j => j != 0).ToArray());
        Assert.Equal(AudioTimeline.WindowBlocks - 1, jumps.FindIndex(j => j != 0));
        Assert.Equal(10_000 + lost, timeline.TimestampOf(0));
    }
}

public class AdaptiveBitrateProtocolTests
{
    [Fact]
    public async Task LoweringTheLimit_WhileStreaming_RestartsTheEncoderAtTheNewLimit()
    {
        var source = new FakeVideoSource();
        await using var server = new TestServer(source, new FakeAudioSource(), maxBitrateBps: 768_000);
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();
        await client.CtrlAsync("change-bitrate", 768_000);
        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video);
        await video.ReadAsync();

        // The tray's quality limit: applied by the governor when the next one-second window closes.
        server.Options.MaxBitrateBps = 512_000;
        var packets = new List<StreamPacket>();
        for (int i = 0; i < 600 && source.Runs.Count < 2; i++) packets.Add(await video.ReadAsync());
        for (int i = 0; i < 20; i++) packets.Add(await video.ReadAsync());

        Assert.Equal([768_000, 512_000], source.Runs.Select(r => r.BitrateBps).ToArray());
        Assert.Equal(512_000, server.Http.Sessions.Current!.Video.BitrateBps);
        Assert.True(server.Log.Contains("bitrate 768000 -> 512000 bps: bitrate limit changed"));
        int restart = packets.FindIndex(p => FakeVideoSource.RunOf(p) == 1);
        Assert.True(restart > 0 && packets[restart].KeyFrame, "the new run must open with a key frame");
        for (int i = 1; i < packets.Count; i++) Assert.Equal(packets[i - 1].Seq + 1, packets[i].Seq);
    }

    [Fact]
    public async Task ReaderThatFallsBehind_MakesTheHostLowerTheBitrate()
    {
        // 200 KB frames as fast as they are taken: far more than the loopback buffers hold once the reader pauses.
        var source = new FakeVideoSource { PaddingBytes = 200_000 };
        await using var server = new TestServer(source, new FakeAudioSource(), maxBitrateBps: 768_000);
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();
        await client.CtrlAsync("change-bitrate", 768_000);
        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video);

        // Read at full speed through the governor's start-up hold, then keep stalling: every stall blocks
        // the server's write, and the frame that finally goes out has waited far longer than the limit.
        var until = DateTime.UtcNow.AddSeconds(BitrateGovernor.HoldWindows + 1.5);
        while (DateTime.UtcNow < until) await video.ReadAsync();
        for (int stall = 0; stall < 8 && source.Runs.Count < 2; stall++)
        {
            await Task.Delay(1300);
            var resume = DateTime.UtcNow.AddMilliseconds(300);
            while (DateTime.UtcNow < resume) await video.ReadAsync();
        }

        Assert.True(source.Runs.Count >= 2, "the encoder was never restarted");
        Assert.Equal(528_000, source.Runs.ElementAt(1).BitrateBps);
        Assert.True(server.Log.Contains("link congested"));
    }
}

public class AudioBacklogGateTests
{
    [Fact]
    public void FramesAreSkippedWhileTheLinkIsBehind_AndResumeOnceTheQueueHasDrained()
    {
        // 384 bytes a frame (128 kbps with framing) is 18 KB a second: 500 ms is 9 KB and 250 ms 4.5 KB.
        const int Chunk = 384;
        var gate = new AudioBacklogGate();
        Assert.True(gate.Admit(-1, Chunk, out int skipped));           // TCP counters unavailable
        Assert.True(gate.Admit(3_000, Chunk, out skipped));            // an ordinary round trip's worth
        Assert.True(gate.Admit(9_000, Chunk, out skipped));
        Assert.Equal(0, skipped);

        Assert.False(gate.Admit(9_500, Chunk, out _));                 // over half a second queued
        Assert.False(gate.Admit(7_000, Chunk, out _));                 // draining, but not below the resume mark yet
        Assert.False(gate.Admit(4_700, Chunk, out _));
        Assert.True(gate.Admit(4_500, Chunk, out skipped));
        Assert.Equal(3, skipped);

        Assert.True(gate.Admit(7_000, Chunk, out skipped));            // between the marks while sending: keep sending
        Assert.Equal(0, skipped);
    }

    [Fact]
    public void TheMarksFollowTheBitrateTheEncoderReallyUses()
    {
        // 288 bytes a frame (96 kbps with framing): half a second is 6.75 KB, which a 128 kbps stream would not call behind.
        var gate = new AudioBacklogGate();
        Assert.True(gate.Admit(6_700, 288, out _));
        Assert.False(gate.Admit(6_800, 288, out _));
    }
}
