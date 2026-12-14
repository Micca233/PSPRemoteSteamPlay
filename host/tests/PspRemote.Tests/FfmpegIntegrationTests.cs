using System.Text;
using PspRemote.Host;
using PspRemote.Premo;
using PspRemote.Premo.Testing;

namespace PspRemote.Tests;

/// <summary>
/// The complete client flow against real ffmpeg pipelines: test pattern video and silent audio.
/// Needs ffmpeg (PSPREMOTE_FFMPEG or PATH); see docs/06-build.md.
/// </summary>
public class FfmpegIntegrationTests
{
    private static string Ffmpeg => FfmpegLocator.Find()
        ?? throw new InvalidOperationException("ffmpeg not found: set PSPREMOTE_FFMPEG or put ffmpeg.exe on PATH");

    private static TestServer NewServer(TestLog log, bool audioAdts = false) =>
        new(new TestPatternVideoSource(Ffmpeg, addAud: false, log), new SilentAudioSource(Ffmpeg, log), audioAdts, maxBitrateBps: 768_000);

    private static CancellationToken Timeout(int seconds = 30) => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

    [Fact]
    public async Task FullClientFlow_DiscoverySessionCtrlVideoAudioPadTerm()
    {
        var sourceLog = new TestLog();
        await using TestServer server = NewServer(sourceLog);
        PremoTestClient client = server.NewClient();

        Assert.NotNull(await client.DiscoverAsync(TimeSpan.FromSeconds(3)));
        SessionReply reply = await client.OpenSessionAsync(Timeout());
        Assert.Equal(200, reply.Status);
        Assert.Equal(200, await client.CtrlAsync("change-bitrate", 1_024_000, Timeout()));
        Assert.Equal(768_000, server.Http.Sessions.Current!.Video.BitrateBps);

        // PREMO-Video-Config = 00000001 SPS 00000001 PPS of the real encoder
        byte[] config = Convert.FromHexString(reply.Get("PREMO-Video-Config")!);
        byte[] configSps = H264Tools.FindNal(config, H264Tools.NalSps).ToArray();
        byte[] configPps = H264Tools.FindNal(config, H264Tools.NalPps).ToArray();
        Assert.Equal(77, configSps[1]);   // Main profile
        Assert.Equal(21, configSps[3]);   // level 2.1
        Assert.NotEmpty(configPps);

        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video, ct: Timeout());
        using PremoTestStream audio = await client.OpenStreamAsync(StreamKind.Audio, ct: Timeout());
        Assert.Equal(200, video.Status);
        Assert.Equal(200, audio.Status);

        var frames = new List<StreamPacket>();
        CancellationToken ct = Timeout();
        for (int i = 0; i < 45; i++) frames.Add(await video.ReadAsync(ct));

        StreamPacket first = frames[0];
        Assert.True(first.KeyFrame);
        Assert.True(first.Encrypted);
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, first.Payload[..4]);
        Assert.Equal(configSps, H264Tools.FindNal(first.Payload, H264Tools.NalSps).ToArray());
        Assert.Equal(configPps, H264Tools.FindNal(first.Payload, H264Tools.NalPps).ToArray());
        Assert.False(H264Tools.FindNal(first.Payload, H264Tools.NalIdr).IsEmpty);
        Assert.True(H264Tools.FindNal(first.Payload, H264Tools.NalSei).IsEmpty);
        Assert.InRange(first.Payload.Length, 100, StreamPacketizer.MaxEncryptedPayload);

        for (int i = 1; i < frames.Count; i++)
        {
            StreamPacket p = frames[i];
            Assert.Equal(i, p.Seq);
            Assert.False(p.KeyFrame);            // key frames are 300 frames apart
            Assert.False(p.Encrypted);
            Assert.Equal(new byte[] { 0, 0, 0, 1 }, p.Payload[..4]);
            Assert.Equal(H264Tools.NalSlice, p.Payload[4] & 0x1F);
            Assert.True(p.Timestamp >= frames[i - 1].Timestamp, "video timestamps must not go backwards");
        }
        // 44 frame intervals at 30 fps are nominally 1.47 s; ffmpeg's -re lets the first frames through a little faster.
        // The bounds only prove the 90 kHz scale (milliseconds would give about 1000).
        Assert.InRange(frames[^1].Timestamp - first.Timestamp, 45_000u, 270_000u);

        uint previous = 0;
        for (int i = 0; i < 20; i++)
        {
            StreamPacket p = await audio.ReadAsync(ct);
            Assert.True(p.Encrypted);
            Assert.NotEmpty(p.Payload);
            Assert.False(AdtsReader.IsSync(p.Payload), "default framing is raw AAC without an ADTS header");
            if (i > 0) Assert.Equal(previous + AdtsReader.TicksPerFrame, p.Timestamp);
            previous = p.Timestamp;
        }

        using PremoTestPad pad = await client.OpenPadAsync(Timeout());
        byte[] state = PremoTestPad.IdleState();
        PremoTestPad.SetButton(state, PadButtons.Cross, true);
        for (int i = 0; i < 60; i++) await pad.SendAsync(state, ct);
        Assert.Equal(1, pad.Acks);
        Assert.Equal(60, server.Pad.Snapshots.Count);
        Assert.All(server.Pad.Snapshots, s => Assert.Equal(PadButtons.Cross, s.Buttons));

        Assert.Equal(200, await client.CtrlAsync("session-term", ct: Timeout()));
        await Wait.UntilAsync(() => server.Http.Sessions.Current is null);
    }

    [Fact]
    public async Task ChangeBitrate_WhileStreaming_ContinuesWithNewKeyFrame()
    {
        await using TestServer server = NewServer(new TestLog());
        PremoTestClient client = server.NewClient();
        Assert.Equal(200, (await client.OpenSessionAsync(Timeout())).Status);
        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video, ct: Timeout());

        CancellationToken ct = Timeout(40);
        ushort seq = 0;
        for (int i = 0; i < 10; i++)
        {
            StreamPacket p = await video.ReadAsync(ct);
            Assert.Equal(seq++, p.Seq);
            Assert.Equal(i == 0, p.KeyFrame);
        }
        uint lastTimestamp = 0;
        Assert.Equal(200, await client.CtrlAsync("change-bitrate", 300_000, Timeout()));

        // The old run can still deliver a few frames; the restart key frame must come long before frame 60.
        int keyAt = -1;
        for (int i = 0; i < 45 && keyAt < 0; i++)
        {
            StreamPacket p = await video.ReadAsync(ct);
            Assert.Equal(seq++, p.Seq);
            Assert.True(p.Timestamp >= lastTimestamp);
            lastTimestamp = p.Timestamp;
            if (p.KeyFrame)
            {
                keyAt = p.Seq;
                Assert.True(p.Encrypted);
                Assert.False(H264Tools.FindNal(p.Payload, H264Tools.NalSps).IsEmpty);
            }
        }
        Assert.InRange(keyAt, 10, 54);
        Assert.Equal(300_000, server.Http.Sessions.Current!.Video.BitrateBps);
        for (int i = 0; i < 10; i++) Assert.False((await video.ReadAsync(ct)).KeyFrame);
    }

    [Fact]
    public async Task AudioAdtsMode_PayloadStartsWithSyncWord()
    {
        await using TestServer server = NewServer(new TestLog(), audioAdts: true);
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync(Timeout());
        using PremoTestStream audio = await client.OpenStreamAsync(StreamKind.Audio, ct: Timeout());

        CancellationToken ct = Timeout();
        for (int i = 0; i < 10; i++)
        {
            StreamPacket p = await audio.ReadAsync(ct);
            Assert.Equal(0xFF, p.Payload[0]);
            Assert.Equal(0xF0, p.Payload[1] & 0xF0);      // 12-bit sync word 0xFFF
            Assert.Equal(0x08, p.Payload[1] & 0x08);      // ID bit = 1
            int length = (p.Payload[3] & 3) << 11 | p.Payload[4] << 3 | p.Payload[5] >> 5;
            Assert.Equal(p.Payload.Length, length);
            Assert.Equal(AdtsReader.SampleRateIndex48000, (p.Payload[2] >> 2) & 0xF);
        }
    }

    [Fact]
    public void PairingExporter_WritesPairDatForThisHost()
    {
        string root = Path.Combine(Path.GetTempPath(), "psprsp-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            HostConfig config = HostConfig.Load(Path.Combine(root, "config"));
            string bundledEboot = Path.Combine(root, "bundled-EBOOT.PBP");
            File.WriteAllBytes(bundledEboot, [1, 2, 3]);

            PairingExportResult result = new PairingExporter(config, bundledEboot).Export(Path.Combine(root, "psp"));

            Assert.True(result.EbootCopied);
            string dir = Path.Combine(root, "psp", "PSP", "GAME", "PSPREMOTE_PAIR");
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(dir, "EBOOT.PBP")));
            byte[] pair = File.ReadAllBytes(Path.Combine(dir, "pair.dat"));
            Assert.Equal(PairFile.Build(config.Nickname, config.GetHostMacBytes(), config.GetPkeyBytes(), 1), pair);
            Assert.StartsWith("Steam", Encoding.UTF8.GetString(pair, PairFile.NameOffset, 5));

            // The identity is stable across restarts: the PSP registry stores hostMac and pkey.
            HostConfig again = HostConfig.Load(Path.Combine(root, "config"));
            Assert.Equal((config.HostMac, config.Pkey, config.Nickname), (again.HostMac, again.Pkey, again.Nickname));
            Assert.False(again.IsNew);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
