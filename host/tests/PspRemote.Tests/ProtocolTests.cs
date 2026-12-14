using System.Net;
using System.Net.Sockets;
using System.Text;
using PspRemote.Premo;
using PspRemote.Premo.Testing;

namespace PspRemote.Tests;

/// <summary>End-to-end protocol behaviour against synthetic sources (no ffmpeg needed).</summary>
public class ProtocolTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static TestServer NewServer(bool audioAdts = false, int maxBitrateBps = 1_024_000) =>
        new(new FakeVideoSource(), new FakeAudioSource(), audioAdts, maxBitrateBps);

    [Fact]
    public async Task Discovery_AnswersSrchWithResp()
    {
        await using TestServer server = NewServer();
        DiscoveryInfo? info = await server.NewClient().DiscoverAsync(TimeSpan.FromSeconds(3));

        Assert.NotNull(info);
        Assert.Equal(156, info.Raw.Length);
        Assert.Equal(TestServer.HostMac, info.Mac);
        Assert.Equal("Steam-TEST", info.Nickname);
    }

    [Fact]
    public async Task Discovery_IgnoresOtherDatagrams()
    {
        await using TestServer server = NewServer();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        await udp.SendAsync("HELO"u8.ToArray(), new IPEndPoint(IPAddress.Loopback, server.Discovery.Port));
        Task<UdpReceiveResult> receive = udp.ReceiveAsync();
        Assert.NotSame(receive, await Task.WhenAny(receive, Task.Delay(300)));
    }

    [Fact]
    public async Task Session_Returns200WithHeadersInSpecOrder()
    {
        await using TestServer server = NewServer();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Http.Port);
        NetworkStream s = tcp.GetStream();
        // lower-case header names and LF-only line ends must be accepted
        await s.WriteAsync(Encoding.ASCII.GetBytes(
            "GET /sce/premo/session HTTP/1.1\n" +
            "premo-pspid: AAAAAAAAAAAAAAAAAAAAAA==\n" +
            "premo-version: 0.3\npremo-mode:   PREMO  \npremo-platform-info: PSP\npremo-trans: capable\n\n"));
        string text = await ReadToEndAsync(s);

        string[] lines = text.Split("\r\n");
        string[] names = lines.TakeWhile(l => l.Length > 0).Skip(1).Select(l => l[..l.IndexOf(':')]).ToArray();
        Assert.Equal("HTTP/1.1 200 OK", lines[0]);
        Assert.Equal(
        [
            "SessionID", "Connection", "Pragma", "Content-Length", "PREMO-Version", "PREMO-PS3-Nickname",
            "PREMO-Video-Codec", "PREMO-Video-Resolution", "PREMO-Video-Resolution-Ability", "PREMO-Video-Bitrate",
            "PREMO-Video-Bitrate-Ability", "PREMO-Video-ClockFrequency", "PREMO-Video-Framerate",
            "PREMO-Video-Framerate-Ability", "PREMO-Video-Config", "PREMO-Exec-Mode", "PREMO-Touch",
            "PREMO-Audio-Codec", "PREMO-Audio-SamplingRate", "PREMO-Audio-Channels", "PREMO-Audio-Bitrate",
            "PREMO-Audio-Bitrate-Ability", "PREMO-Audio-ClockFrequency", "PREMO-Pad-Complete", "PREMO-Pad-Assign",
            "PREMO-OTA", "PREMO-Trans-Mode", "PREMO-Nonce",
        ], names);
        Assert.EndsWith("\r\n\r\n", text);

        Dictionary<string, string> h = lines.Skip(1).TakeWhile(l => l.Length > 0)
            .ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 2)..]);
        Assert.Matches("^[0-9]{16}$", h["SessionID"]);
        Assert.Equal(1UL, ulong.Parse(h["SessionID"]) & 1);
        Assert.Equal("close", h["Connection"]);
        Assert.Equal("0.3", h["PREMO-Version"]);
        Assert.Equal("Steam-TEST", Encoding.UTF8.GetString(Convert.FromBase64String(h["PREMO-PS3-Nickname"])));
        Assert.Equal("AVC", h["PREMO-Video-Codec"]);
        Assert.Equal("512000", h["PREMO-Video-Bitrate"]);
        Assert.Equal("30", h["PREMO-Video-Framerate"]);
        Assert.Equal(H264Tools.BuildConfigHex(FakeVideoSource.Sps, FakeVideoSource.Pps), h["PREMO-Video-Config"]);
        Assert.Equal("M4A", h["PREMO-Audio-Codec"]);
        Assert.Equal("128000", h["PREMO-Audio-Bitrate"]);
        Assert.Equal("peer", h["PREMO-Trans-Mode"]);
        Assert.Equal(24, h["PREMO-Nonce"].Length); // the PSP requires exactly 24 characters

        PremoSession session = server.Http.Sessions.Current!;
        Assert.Equal(h["SessionID"], session.IdText);
        Assert.Equal(session.Iv, PremoCrypto.IvFromNonce(Convert.FromBase64String(h["PREMO-Nonce"])));
        Assert.Equal(1, server.Pad.Starts);
    }

    [Theory]
    [InlineData("PREMO-Platform-Info", "Phone")]
    [InlineData("PREMO-Mode", "REMOCON")]
    [InlineData("PREMO-SIGNIN-ID", "dXNlcg==")]
    [InlineData("PREMO-Video-Codec-Ability", "M4V")]
    public async Task Session_Refuses403WithReason(string header, string value)
    {
        await using TestServer server = NewServer();
        PremoTestClient client = server.NewClient();
        client.SessionHeaderOverrides[header] = value;
        SessionReply reply = await client.OpenSessionAsync();

        Assert.Equal(403, reply.Status);
        Assert.Equal("80029820", reply.Get("PREMO-Application-Reason"));
        Assert.Null(server.Http.Sessions.Current);
    }

    [Fact]
    public async Task Session_Refuses403WhenEncoderCannotStart()
    {
        await using var server = new TestServer(new FakeVideoSource { FailProbe = true }, new FakeAudioSource());
        SessionReply reply = await server.NewClient().OpenSessionAsync();
        Assert.Equal(403, reply.Status);
    }

    [Theory]
    [InlineData("300000", "15", "96000", "300000", "15", "96000")]
    [InlineData("9999999", "7.5", "1", "768000", "7.5", "128000")]   // clamped to the configured maximum
    [InlineData("1000", "24", "200000", "256000", "30", "128000")]   // clamped up; unsupported fps and audio rate fall back
    public async Task Session_NegotiatesBitrateFramerateAndAudioBitrate(
        string bitrate, string fps, string audio, string expectBitrate, string expectFps, string expectAudio)
    {
        await using TestServer server = NewServer(maxBitrateBps: 768_000);
        PremoTestClient client = server.NewClient();
        client.SessionHeaderOverrides["PREMO-Video-Codec-Ability"] = "M4V,AVC/CAVLC,AVC";
        client.SessionHeaderOverrides["PREMO-Video-Bitrate"] = bitrate;
        client.SessionHeaderOverrides["PREMO-Video-Framerate"] = fps;
        client.SessionHeaderOverrides["PREMO-Audio-Bitrate"] = audio;
        SessionReply reply = await client.OpenSessionAsync();

        Assert.Equal(200, reply.Status);
        Assert.Equal("AVC", reply.Get("PREMO-Video-Codec"));
        Assert.Equal(expectBitrate, reply.Get("PREMO-Video-Bitrate"));
        Assert.Equal(expectFps, reply.Get("PREMO-Video-Framerate"));
        Assert.Equal(expectAudio, reply.Get("PREMO-Audio-Bitrate"));
    }

    [Fact]
    public async Task Video_FirstPacketIsEncryptedKeyFrame_DeltaFramesAreClear()
    {
        await using TestServer server = NewServer();
        PremoTestClient client = server.NewClient();
        Assert.Equal(200, (await client.OpenSessionAsync()).Status);
        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video);
        Assert.Equal(200, video.Status);
        Assert.Equal("chunked", video.Reply.Get("Transfer-Encoding"));

        var packets = new List<StreamPacket>();
        for (int i = 0; i < 25; i++) packets.Add(await video.ReadAsync());

        StreamPacket first = packets[0];
        Assert.True(first.Encrypted);
        Assert.True(first.KeyFrame);
        Assert.Equal(0xFF, first.Type);
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, first.Payload[..4]);
        Assert.Equal(FakeVideoSource.Sps, H264Tools.FindNal(first.Payload, H264Tools.NalSps).ToArray());
        Assert.Equal(30, first.Header[24]);
        Assert.Equal(17, first.Header[25]);
        Assert.Equal(30, first.Header[27]);

        for (int i = 0; i < packets.Count; i++)
        {
            StreamPacket p = packets[i];
            Assert.Equal(i, p.Seq);
            Assert.Equal(i % 10 == 0, p.KeyFrame);
            Assert.Equal(p.KeyFrame, p.Encrypted);
            Assert.Equal(p.KeyFrame ? 0x04 : 0x01, p.Header[23]);
            Assert.Equal(new byte[] { 0, 0, 0, 1 }, p.Payload[..4]);
            if (i > 0) Assert.True(p.Timestamp >= packets[i - 1].Timestamp, "timestamps must not go backwards");
        }
        Assert.True(server.Log.Contains("AUTH OK (video)"));
        Assert.Equal(new byte[] { 0x02, 0x11, 0x22, 0x33, 0x44, 0x55 }, server.Http.Sessions.Current!.PspMac);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Audio_PacketsAreEncrypted_RawByDefault_AdtsWhenConfigured(bool adts)
    {
        await using TestServer server = NewServer(audioAdts: adts);
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();
        using PremoTestStream audio = await client.OpenStreamAsync(StreamKind.Audio);
        Assert.Equal(200, audio.Status);

        uint previous = 0;
        for (int i = 0; i < 12; i++)
        {
            StreamPacket p = await audio.ReadAsync();
            Assert.Equal(0x80, p.Type);
            Assert.True(p.Encrypted);
            Assert.Equal(2, p.Header[24]);
            Assert.Equal(3, p.Header[25]);
            if (adts)
            {
                Assert.Equal(7 + FakeAudioSource.RawLength, p.Payload.Length);
                Assert.Equal(0xFF, p.Payload[0]);
                Assert.Equal(0xF9, p.Payload[1]); // sync word + ID bit = 1
            }
            else
            {
                Assert.Equal(FakeAudioSource.RawLength, p.Payload.Length);
                Assert.All(p.Payload, b => Assert.Equal(0x5A, b));
            }
            if (i > 0) Assert.Equal(previous + 1920, p.Timestamp);
            previous = p.Timestamp;
        }
        Assert.True(server.Log.Contains("AUTH OK (audio)"));
    }

    [Fact]
    public async Task AudioLead_ShiftsOnlyAudioTimestamps()
    {
        await using TestServer server = NewServer();
        server.Options.AudioLeadMs = 800;
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();
        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video);
        using PremoTestStream audio = await client.OpenStreamAsync(StreamKind.Audio);

        StreamPacket v = await video.ReadAsync();
        StreamPacket a = await audio.ReadAsync();
        long lead = (long)a.Timestamp - v.Timestamp;
        Assert.InRange(lead, 800 * 90 - 9_000, 800 * 90 + 9_000); // both sampled within ~100 ms of each other
        Assert.True(server.Log.Contains("lead the session clock by 800 ms"));
    }

    [Fact]
    public async Task Stream_WithWrongPkey_Gets403()
    {
        await using TestServer server = NewServer();
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();
        byte[] wrong = Convert.FromHexString("ffffffffffffffffffffffffffffffff");

        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video, pkeyOverride: wrong);
        using PremoTestStream audio = await client.OpenStreamAsync(StreamKind.Audio, pkeyOverride: wrong);

        Assert.Equal(403, video.Status);
        Assert.Equal("80029820", video.Reply.Get("PREMO-Application-Reason"));
        Assert.Equal(403, audio.Status);
        Assert.True(server.Log.Contains("AUTH FAILED (video)"));
    }

    [Fact]
    public async Task Routes_WithUnknownSessionId_Get403()
    {
        await using TestServer server = NewServer();
        PremoTestClient stale = server.NewClient();
        await stale.OpenSessionAsync();
        PremoTestClient current = server.NewClient();
        await current.OpenSessionAsync(); // replaces the first session

        using PremoTestStream video = await stale.OpenStreamAsync(StreamKind.Video);
        Assert.Equal(403, video.Status);
        Assert.Equal(403, await stale.CtrlAsync("change-bitrate", 300_000));
        Assert.Equal(2, server.Pad.Starts);
        Assert.Equal(1, server.Pad.Ends);
    }

    [Fact]
    public async Task Pad_StatesAreDeliveredOneByOne_AndEveryBatchIsAcknowledged()
    {
        await using TestServer server = NewServer();
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();
        using PremoTestPad pad = await client.OpenPadAsync();

        byte[] state = PremoTestPad.IdleState();
        PremoTestPad.SetButton(state, PadButtons.Cross, true);
        await pad.SendAsync(state);
        // delivered before the batch is complete
        await Wait.UntilAsync(() => server.Pad.Snapshots.Count == 1);
        Assert.True(server.Pad.Snapshots.First().Has(PadButtons.Cross));
        Assert.Equal(0, pad.Acks);

        PremoTestPad.SetButton(state, PadButtons.Cross, false);
        PremoTestPad.SetButton(state, PadButtons.R2, true);
        for (int i = 1; i < 60; i++) await pad.SendAsync(state);
        Assert.Equal(1, pad.Acks);

        // second batch on the same connection; a dummy packet is not forwarded
        byte[] dummy = new byte[128];
        dummy[1] = 0x02;
        await pad.SendAsync(dummy);
        for (int i = 1; i < 60; i++) await pad.SendAsync(state);
        Assert.Equal(2, pad.Acks);

        await Wait.UntilAsync(() => server.Pad.Snapshots.Count == 119);
        PadSnapshot last = server.Pad.Snapshots.Last();
        Assert.Equal(PadButtons.R2, last.Buttons);
        Assert.Equal(120u, last.EventId);
        Assert.Equal((128, 128, 128, 128), (last.LX, last.LY, last.RX, last.RY));
    }

    [Fact]
    public async Task ChangeBitrate_RestartsEncoderWithKeyFrame_AndKeepsSequenceContinuous()
    {
        var source = new FakeVideoSource();
        await using var server = new TestServer(source, new FakeAudioSource(), maxBitrateBps: 768_000);
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();
        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video);
        for (int i = 0; i < 3; i++) await video.ReadAsync();

        var changed = new List<int>();
        server.Http.Sessions.SessionChanged += s => changed.Add(s.Video.BitrateBps);
        Assert.Equal(200, await client.CtrlAsync("change-bitrate", 2_000_000));

        // Read on: the sequence stays continuous and the new encoder run starts with an encrypted key frame.
        var packets = new List<StreamPacket>();
        for (int i = 0; i < 60; i++) packets.Add(await video.ReadAsync());
        for (int i = 0; i < packets.Count; i++) Assert.Equal(3 + i, packets[i].Seq);
        for (int i = 1; i < packets.Count; i++) Assert.True(packets[i].Timestamp >= packets[i - 1].Timestamp);

        int[] runs = packets.Select(FakeVideoSource.RunOf).ToArray();
        int restart = Array.IndexOf(runs, 1);
        Assert.True(restart >= 0, "the second encoder run never showed up");
        Assert.All(runs[..restart], r => Assert.Equal(0, r));
        Assert.All(runs[restart..], r => Assert.Equal(1, r));
        Assert.True(packets[restart].KeyFrame);
        Assert.True(packets[restart].Encrypted);
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, packets[restart].Payload[..4]);

        Assert.Equal(new[] { 768_000 }, changed.ToArray());
        Assert.Equal(new[] { 512_000, 768_000 }, source.Runs.Select(r => r.BitrateBps).ToArray());

        // same value again: no restart
        Assert.Equal(200, await client.CtrlAsync("change-bitrate", 768_000));
        for (int i = 0; i < 15; i++) await video.ReadAsync();
        Assert.Equal(2, source.Runs.Count);
    }

    [Fact]
    public async Task ChangeBitrate_BeforeVideo_AppliesToFirstRun()
    {
        var source = new FakeVideoSource();
        await using var server = new TestServer(source, new FakeAudioSource());
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();
        await client.CtrlAsync("change-bitrate", 1_024_000);
        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video);
        await video.ReadAsync();
        Assert.Equal(new[] { 1_024_000 }, source.Runs.Select(r => r.BitrateBps).ToArray());
    }

    [Fact]
    public async Task SessionTerm_EndsSessionAndClosesStreams()
    {
        await using TestServer server = NewServer();
        var ended = new TaskCompletionSource<PremoSession>();
        var videoAuthenticated = 0;
        server.Http.Sessions.SessionEnded += s => ended.TrySetResult(s);
        server.Http.Sessions.VideoAuthenticated += _ => Interlocked.Increment(ref videoAuthenticated);

        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();
        using PremoTestStream video = await client.OpenStreamAsync(StreamKind.Video);
        await video.ReadAsync();
        Assert.Equal(200, await client.CtrlAsync("av-start"));      // tolerated, no effect
        Assert.NotNull(server.Http.Sessions.Current);
        Assert.Equal(200, await client.CtrlAsync("session-term"));

        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(server.Http.Sessions.Current);
        Assert.Equal(1, videoAuthenticated);
        Assert.Equal(1, server.Pad.Ends);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            for (int i = 0; i < 1000; i++) await video.ReadAsync(new CancellationTokenSource(5000).Token);
        });
    }

    [Fact]
    public async Task Session_WithoutVideoConnection_TimesOut()
    {
        await using TestServer server = NewServer();
        server.Http.Sessions.NoVideoTimeout = TimeSpan.FromMilliseconds(200);
        await server.NewClient().OpenSessionAsync();
        Assert.NotNull(server.Http.Sessions.Current);
        await Wait.UntilAsync(() => server.Http.Sessions.Current is null);
        Assert.True(server.Log.Contains("no /video connection"));
    }

    [Fact]
    public async Task Session_SurvivesVideoReconnectWithinTimeout_AndEndsWithoutOne()
    {
        await using TestServer server = NewServer();
        server.Http.Sessions.VideoReconnectTimeout = TimeSpan.FromMilliseconds(400);
        PremoTestClient client = server.NewClient();
        await client.OpenSessionAsync();

        PremoTestStream first = await client.OpenStreamAsync(StreamKind.Video);
        await first.ReadAsync();
        first.Dispose();
        using (PremoTestStream second = await client.OpenStreamAsync(StreamKind.Video))
        {
            Assert.Equal(200, second.Status);
            Assert.True((await second.ReadAsync()).KeyFrame);
            await Task.Delay(700); // longer than the timeout while connected: still alive
            Assert.NotNull(server.Http.Sessions.Current);
        }
        await Wait.UntilAsync(() => server.Http.Sessions.Current is null);
        Assert.True(server.Log.Contains("video connection lost"));
    }

    [Fact]
    public async Task UnknownPath_Gets404()
    {
        await using TestServer server = NewServer();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Http.Port);
        NetworkStream s = tcp.GetStream();
        await s.WriteAsync("GET /nope HTTP/1.1\r\n\r\n"u8.ToArray(), None);
        Assert.StartsWith("HTTP/1.1 404", await ReadToEndAsync(s));
    }

    [Fact]
    public void PadReply_IsExactly80Bytes() => Assert.Equal(80, PremoHttpServer.PadOk.Length);

    private static async Task<string> ReadToEndAsync(NetworkStream s)
    {
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(5000);
        await s.CopyToAsync(ms, cts.Token);
        return Encoding.ASCII.GetString(ms.ToArray());
    }
}
