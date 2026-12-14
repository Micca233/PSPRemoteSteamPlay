using PspRemote.Premo;

namespace PspRemote.Tests;

public class StreamStatsTests
{
    [Fact]
    public void LogsOneLinePerSecond_WithRateWriteTimeGapAndAge()
    {
        var log = new TestLog();
        long now = 10_000;
        var stats = new StreamStats("video", socket: null, () => now, log);

        // 30 frames, 1250 bytes each; frame 10 is late (66 ms gap, 60 ms old) and its write blocked.
        for (int i = 0; i < 30; i++)
        {
            now += i == 10 ? 66 : 33;
            uint pts90k = (uint)((now - (i == 10 ? 60 : 5)) * 90);
            stats.OnFrameSent(1250, keyFrame: i == 0, pts90k, writeMs: i == 10 ? 40 : 1);
        }

        string line = Assert.Single(log.Lines, l => l.StartsWith("stats video: 30 fr", StringComparison.Ordinal));
        Assert.Contains("(1 key) in 1.02 s", line);
        Assert.Contains("293 kbps", line);
        Assert.Contains("frame max 1.2 KB", line);
        Assert.Contains("write avg 2.3 / max 40 ms", line);
        Assert.Contains("gap max 66 ms", line);
        Assert.Contains("age 5..60 ms", line);
        Assert.DoesNotContain("tcp", line);
    }

    [Fact]
    public void Complete_FlushesThePartialWindowOnlyWhenItHasFrames()
    {
        var log = new TestLog();
        long now = 0;
        var stats = new StreamStats("audio", socket: null, () => now, log);
        stats.Complete();
        Assert.DoesNotContain(log.Lines, l => l.StartsWith("stats audio: ", StringComparison.Ordinal) && l.Contains(" fr "));

        now = 21;
        stats.OnFrameSent(300, false, 0, 0.5);
        stats.Complete();
        Assert.Contains(log.Lines, l => l.StartsWith("stats audio: 1 fr (0 key)", StringComparison.Ordinal) && l.Contains("age 21..21 ms"));
    }

    [Fact]
    public async Task OverRealLoopbackSocket_ReportsTcpCounters()
    {
        await using var server = new TestServer(new FakeVideoSource(), new FakeAudioSource());
        var client = server.NewClient();
        await client.OpenSessionAsync();
        using (var video = await client.OpenStreamAsync(StreamKind.Video))
        {
            // The fake source sends a frame every 5 ms: 1.2 s of reading covers a full statistics window.
            var until = DateTime.UtcNow.AddMilliseconds(1200);
            while (DateTime.UtcNow < until) await video.ReadAsync();
        }
        await Wait.UntilAsync(() => server.Log.Contains("stats video: started"));
        string line = server.Log.Lines.First(l => l.StartsWith("stats video: ", StringComparison.Ordinal) && l.Contains(" fr "));
        Assert.Matches(@"; tcp rtt [0-9.]+ ms, in flight [0-9.]+ KB, unsent [0-9.]+ KB, retrans [0-9]+ B total, backlog ~[0-9?]+ ms$", line);
    }
}
