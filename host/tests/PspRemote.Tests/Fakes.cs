using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using PspRemote.Premo;
using PspRemote.Premo.Testing;

namespace PspRemote.Tests;

internal sealed class TestLog : IPremoLog
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyCollection<string> Lines => _lines;
    public void Info(string m) => _lines.Enqueue(m);
    public void Wire(string direction, ReadOnlySpan<byte> raw) => _lines.Enqueue($"WIRE {direction} [{raw.Length}]");
    public bool Contains(string text) => _lines.Any(l => l.Contains(text, StringComparison.Ordinal));
}

internal sealed class RecordingPadSink : IPadSink
{
    public ConcurrentQueue<PadSnapshot> Snapshots { get; } = new();
    public int Starts;
    public int Ends;

    public void OnSessionStart() => Interlocked.Increment(ref Starts);
    public void OnPad(PadSnapshot s) => Snapshots.Enqueue(s);
    public void OnSessionEnd() => Interlocked.Increment(ref Ends);
}

/// <summary>Synthetic encoder: a key frame every 10 frames, 5 ms apart, no ffmpeg involved.</summary>
internal sealed class FakeVideoSource : IVideoSource
{
    public static readonly byte[] Sps = [0x67, 0x4D, 0x40, 0x15, 0x96, 0x52, 0x82, 0x83];
    public static readonly byte[] Pps = [0x68, 0xEE, 0x38, 0x80];

    private int _runCounter;

    public ConcurrentQueue<VideoParams> Runs { get; } = new();
    public int Probes;
    public bool FailProbe;

    /// <summary>Extra bytes in every non-key frame; with them the source also stops pausing between frames (a stream no reader keeps up with).</summary>
    public int PaddingBytes;

    /// <summary>Index of the encoder run (StartAsync call) that produced a packet of this source.</summary>
    public static int RunOf(StreamPacket p)
    {
        ReadOnlySpan<byte> slice = H264Tools.FindNal(p.Payload, p.KeyFrame ? H264Tools.NalIdr : H264Tools.NalSlice);
        return slice[1];
    }

    public Task<(byte[] Sps, byte[] Pps)> ProbeParameterSetsAsync(VideoParams p, CancellationToken ct)
    {
        Interlocked.Increment(ref Probes);
        if (FailProbe) throw new InvalidOperationException("encoder missing");
        return Task.FromResult((Sps, Pps));
    }

    public async IAsyncEnumerable<EncodedFrame> StartAsync(VideoParams p, Stopwatch clock, [EnumeratorCancellation] CancellationToken ct)
    {
        Runs.Enqueue(p);
        int run = Interlocked.Increment(ref _runCounter) - 1;
        for (int i = 0; ; i++)
        {
            bool key = i % 10 == 0;
            byte[] slice = new byte[key ? 200 : 37 + PaddingBytes];
            slice[0] = (byte)(key ? 0x65 : 0x41);
            slice[1] = (byte)run;
            slice.AsSpan(2).Fill((byte)(i | 0x80)); // never forms a start code
            byte[] frame = key
                ? [0, 0, 0, 1, .. Sps, 0, 0, 0, 1, .. Pps, 0, 0, 0, 1, .. slice]
                : [0, 0, 0, 1, .. slice];
            yield return new EncodedFrame(key, (uint)(clock.ElapsedMilliseconds * 90), frame);
            if (PaddingBytes == 0) await Task.Delay(5, ct);
            else await Task.Delay(1, ct);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeAudioSource : IAudioSource
{
    public const int RawLength = 90;

    public async IAsyncEnumerable<EncodedFrame> StartAsync(AudioParams p, Stopwatch clock, [EnumeratorCancellation] CancellationToken ct)
    {
        uint first = (uint)(clock.ElapsedMilliseconds * 90);
        for (uint i = 0; ; i++)
        {
            var frame = new byte[7 + RawLength];
            AdtsReader.WriteHeader(frame, RawLength, AdtsReader.SampleRateIndex48000, 2);
            frame.AsSpan(7).Fill(0x5A);
            yield return new EncodedFrame(true, first + i * AdtsReader.TicksPerFrame, frame);
            await Task.Delay(5, ct);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A discovery responder and HTTP server on ephemeral loopback ports.</summary>
internal sealed class TestServer : IAsyncDisposable
{
    public static readonly byte[] Pkey = Convert.FromHexString("00112233445566778899aabbccddeeff");
    public static readonly byte[] HostMac = [0xA0, 0xAD, 0x9F, 0x01, 0x02, 0x03];

    public TestServer(IVideoSource video, IAudioSource audio, bool audioAdts = false, int maxBitrateBps = 1_024_000)
    {
        Options = new PremoOptions { Nickname = "Steam-TEST", HostMac = HostMac, Pkey = Pkey, AudioAdts = audioAdts, MaxBitrateBps = maxBitrateBps };
        Discovery = new DiscoveryResponder(Options, Log, port: 0);
        Http = new PremoHttpServer(Options, video, audio, Pad, Log, port: 0);
        Discovery.Start();
        Http.Start();
    }

    public PremoOptions Options { get; }
    public TestLog Log { get; } = new();
    public RecordingPadSink Pad { get; } = new();
    public DiscoveryResponder Discovery { get; }
    public PremoHttpServer Http { get; }

    public PremoTestClient NewClient(byte[]? pkey = null) =>
        new(IPAddress.Loopback, Http.Port, Discovery.Port, pkey ?? Pkey);

    public async ValueTask DisposeAsync()
    {
        Discovery.Dispose();
        await Http.DisposeAsync();
    }
}

internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not reached");
            await Task.Delay(10);
        }
    }
}
