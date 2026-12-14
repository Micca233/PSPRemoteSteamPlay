using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// Shared AAC pipeline of the audio sources: a feeder delegate writes 48 kHz / 16-bit / stereo PCM, ADTS
/// frames come out. The Windows AAC encoder runs in-process when present (one frame every 21 ms);
/// otherwise ffmpeg encodes (PCM on stdin, ADTS on stdout).
/// </summary>
internal static class AacEncoderPipeline
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BytesPerSecond = SampleRate * Channels * 2;

    /// <summary>Writes PCM to the encoder until cancelled or until the capture ends.</summary>
    public delegate Task PcmFeeder(Stream encoderInput, CancellationToken ct);

    /// <param name="viaFfmpeg">Skip the in-process encoder (the way audio was encoded up to v0.1.2; kept for comparison on real hardware).</param>
    public static IAsyncEnumerable<EncodedFrame> RunAsync(string ffmpegPath, AudioParams p, Stopwatch clock, PcmFeeder feeder,
        string tag, IPremoLog log, CancellationToken ct, bool viaFfmpeg = false)
    {
        if (viaFfmpeg)
        {
            log.Info($"{tag}: encoding AAC with ffmpeg at {p.BitrateBps / 1000} kbps (compatibility setting)");
            return RunFfmpegAsync(ffmpegPath, p, clock, feeder, tag, log, ct);
        }
        return MfAacEncoder.TryCreate(p.BitrateBps, log, tag) is { } encoder
            ? RunInProcessAsync(encoder, clock, feeder, tag, log, ct)
            : RunFfmpegAsync(ffmpegPath, p, clock, feeder, tag, log, ct);
    }

    private static async IAsyncEnumerable<EncodedFrame> RunInProcessAsync(MfAacEncoder encoder, Stopwatch clock, PcmFeeder feeder,
        string tag, IPremoLog log, [EnumeratorCancellation] CancellationToken ct)
    {
        var frames = Channel.CreateUnbounded<EncodedFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var input = new EncodingStream(encoder, clock, frames.Writer, tag, log);
        Task feeding = Task.Run(async () =>
        {
            try { await FeedAsync(feeder, input, tag, log, run.Token).ConfigureAwait(false); }
            finally { frames.Writer.TryComplete(); }
        }, CancellationToken.None);
        try
        {
            await foreach (EncodedFrame frame in frames.Reader.ReadAllAsync(run.Token).ConfigureAwait(false)) yield return frame;
            ct.ThrowIfCancellationRequested();
            log.Info($"{tag}: the audio capture ended");
        }
        finally
        {
            run.Cancel();
            await feeding.ConfigureAwait(false);
            encoder.Dispose();
        }
    }

    private static async IAsyncEnumerable<EncodedFrame> RunFfmpegAsync(string ffmpegPath, AudioParams p, Stopwatch clock, PcmFeeder feeder,
        string tag, IPremoLog log, [EnumeratorCancellation] CancellationToken ct)
    {
        string kbps = Math.Max(8, p.BitrateBps / 1000).ToString(CultureInfo.InvariantCulture);
        string[] arguments =
        [
            "-hide_banner", "-loglevel", "warning",
            // Without these ffmpeg analyses the input for a second and the audio stays that far behind the video.
            "-probesize", "32", "-analyzeduration", "0",
            "-f", "s16le", "-ar", "48000", "-ac", "2", "-i", "pipe:0",
            "-c:a", "aac", "-b:a", kbps + "k", "-f", "adts", "-flush_packets", "1", "pipe:1",
        ];
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using FfmpegProcess process = FfmpegProcess.Start(ffmpegPath, arguments, redirectInput: true, tag, log);
        // Pipe I/O does not observe the token; killing the process is what unblocks it.
        using CancellationTokenRegistration killOnCancel = run.Token.Register(process.Kill);
        Task feeding = Task.Run(() => FeedAsync(feeder, process.Input, tag, log, run.Token), CancellationToken.None);
        try
        {
            uint first = 0;
            uint index = 0;
            await using IAsyncEnumerator<byte[]> frames = AdtsReader.ReadFramesAsync(process.Output, run.Token).GetAsyncEnumerator(run.Token);
            while (await MoveNextAsync(frames).ConfigureAwait(false))
            {
                if (index == 0) first = (uint)(clock.ElapsedMilliseconds * 90);
                yield return new EncodedFrame(true, first + index * AdtsReader.TicksPerFrame, frames.Current);
                index++;
            }
            ct.ThrowIfCancellationRequested();
            log.Info($"{tag}: ffmpeg ended the audio stream");
        }
        finally
        {
            run.Cancel();
            await feeding.ConfigureAwait(false);
        }
    }

    /// <summary>Feeds zero PCM in 20 ms blocks at real-time pace.</summary>
    public static async Task FeedSilenceAsync(Stream encoderInput, CancellationToken ct)
    {
        const int BlockMs = 20;
        var block = new byte[BytesPerSecond * BlockMs / 1000];
        var pace = Stopwatch.StartNew();
        long sent = 0;
        while (!ct.IsCancellationRequested)
        {
            long due = pace.ElapsedMilliseconds / BlockMs + 1;
            for (; sent < due; sent++) await encoderInput.WriteAsync(block, ct).ConfigureAwait(false);
            await encoderInput.FlushAsync(ct).ConfigureAwait(false);
            await Task.Delay(BlockMs / 2, ct).ConfigureAwait(false);
        }
    }

    private static async Task FeedAsync(PcmFeeder feeder, Stream encoderInput, string tag, IPremoLog log, CancellationToken ct)
    {
        try
        {
            await feeder(encoderInput, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (IOException) when (ct.IsCancellationRequested) { } // the encoder was killed
        catch (Exception e)
        {
            log.Info($"{tag}: audio capture stopped: {e.Message}");
        }
        // Closing stdin lets ffmpeg drain and exit, which ends the frame stream.
        try { encoderInput.Close(); }
        catch (IOException) { }
    }

    /// <summary>A killed ffmpeg leaves a truncated stream; that is the end, not an error.</summary>
    private static async ValueTask<bool> MoveNextAsync(IAsyncEnumerator<byte[]> frames)
    {
        try
        {
            return await frames.MoveNextAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Feeder-facing end of the in-process encoder: cuts the PCM into 1024-sample blocks and encodes each
    /// as soon as it is complete; <see cref="AudioTimeline"/> gives the frames their timestamps.
    /// </summary>
    private sealed class EncodingStream(MfAacEncoder encoder, Stopwatch clock, ChannelWriter<EncodedFrame> output, string tag, IPremoLog log)
        : Stream
    {
        private readonly byte[] _block = new byte[MfAacEncoder.BlockBytes];
        private readonly List<byte[]> _raw = [];
        private readonly AudioTimeline _timeline = new();
        private int _filled;
        private long _framesOut;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                int take = Math.Min(buffer.Length, _block.Length - _filled);
                buffer[..take].CopyTo(_block.AsSpan(_filled));
                _filled += take;
                buffer = buffer[take..];
                if (_filled == _block.Length) EncodeBlock();
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void EncodeBlock()
        {
            _filled = 0;
            long jumped = _timeline.OnBlock((long)(clock.Elapsed.TotalMilliseconds * 90));
            if (jumped != 0) log.Info($"{tag}: {jumped / 90} ms of audio never arrived from the capture; timestamps moved forward");

            encoder.Encode(_block, _raw);
            foreach (byte[] raw in _raw)
            {
                var frame = new byte[raw.Length + 7];
                AdtsReader.WriteHeader(frame, raw.Length, AdtsReader.SampleRateIndex48000, Channels);
                raw.CopyTo(frame, 7);
                uint pts = (uint)_timeline.TimestampOf(_framesOut);
                _framesOut++;
                output.TryWrite(new EncodedFrame(true, pts, frame));
            }
            _raw.Clear();
        }
    }
}

/// <summary>
/// Timestamps of consecutive 1024-sample audio blocks. They advance by exactly one frame per block, anchored
/// to the session clock when the first block completed. Blocks that merely arrive late (a busy host delivers
/// them in a burst) keep their place. Only when every block for <see cref="WindowBlocks"/> in a row is more
/// than <see cref="MaxDriftTicks"/> behind the clock were samples really lost (capture overrun, device
/// change); then the timeline jumps forward by what is missing, so the audio does not stay behind the video.
/// It never moves back.
/// </summary>
internal sealed class AudioTimeline
{
    public const int WindowBlocks = 24;
    public const long MaxDriftTicks = 90 * 60;

    private readonly Queue<long> _drifts = new();
    private bool _anchored;
    private long _anchor;
    private long _blocks;

    /// <summary>Registers a completed block; returns how far (in 90 kHz ticks) the timeline jumped forward, usually 0.</summary>
    /// <param name="nowTicks">Session clock when the block's last sample arrived.</param>
    public long OnBlock(long nowTicks)
    {
        // The block's first sample was captured one frame before its last.
        long started = nowTicks - AdtsReader.TicksPerFrame;
        if (!_anchored)
        {
            _anchor = started;
            _anchored = true;
        }
        _drifts.Enqueue(started - (_anchor + _blocks * AdtsReader.TicksPerFrame));
        _blocks++;
        if (_drifts.Count < WindowBlocks) return 0;
        long persistent = _drifts.Min();
        _drifts.Dequeue();
        if (persistent <= MaxDriftTicks) return 0;
        _anchor += persistent;
        _drifts.Clear();
        return persistent;
    }

    public long TimestampOf(long frameIndex) => _anchor + frameIndex * AdtsReader.TicksPerFrame;
}
