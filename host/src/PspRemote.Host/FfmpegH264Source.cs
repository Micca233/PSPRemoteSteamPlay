using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// Shared ffmpeg/libx264 pipeline of the video sources: FLV on stdout, converted to Annex-B access units.
/// Subclasses only supply the input (and filter) arguments.
/// </summary>
public abstract class FfmpegH264Source : IVideoSource
{
    private readonly string _ffmpegPath;
    private readonly bool _addAud;
    private readonly string _tag;
    private readonly CancellationTokenSource _shutdown = new();

    protected FfmpegH264Source(string ffmpegPath, bool addAud, IPremoLog log, string tag)
    {
        _ffmpegPath = ffmpegPath;
        _addAud = addAud;
        Log = log;
        _tag = tag;
    }

    protected IPremoLog Log { get; }

    /// <summary>
    /// Input and filter arguments, in order of preference. The next entry is tried when
    /// ffmpeg ends without producing any output.
    /// </summary>
    protected abstract IReadOnlyList<InputVariant> GetInputVariants(VideoParams p);

    protected sealed record InputVariant(string Name, string[] Arguments);

    public async Task<(byte[] Sps, byte[] Pps)> ProbeParameterSetsAsync(VideoParams p, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        await using Pipeline pipeline = await OpenAsync(p, linked.Token).ConfigureAwait(false);
        return (pipeline.Sps, pipeline.Pps);
    }

    /// <summary>
    /// Streams until cancelled. When ffmpeg ends by itself (a display mode change, a full-screen game or
    /// the secure desktop takes the capture away) the encoder is restarted; the new run opens with a key frame.
    /// </summary>
    public async IAsyncEnumerable<EncodedFrame> StartAsync(VideoParams p, Stopwatch clock, [EnumeratorCancellation] CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        Pipeline pipeline = await OpenFirstAsync(p, linked.Token).ConfigureAwait(false);
        while (true)
        {
            await using (pipeline.ConfigureAwait(false))
            {
                bool started = false;
                var lag = new EncoderLag(_tag, Log);
                while (await pipeline.NextAsync().ConfigureAwait(false) is { } tag)
                {
                    if (tag.IsSeqHeader) continue;
                    if (!started && !tag.IsKey) continue; // every run must open with SPS + PPS + IDR
                    started = true;
                    byte[] annexB = H264Tools.AvccToAnnexB(tag.Data, pipeline.NalLengthSize, tag.IsKey, pipeline.Sps, pipeline.Pps, _addAud);
                    // Stamped when the frame was read, on the clock shared with the audio stream.
                    long nowMs = clock.ElapsedMilliseconds;
                    lag.OnFrame(tag.PtsMs, nowMs);
                    yield return new EncodedFrame(tag.IsKey, (uint)(nowMs * 90), annexB);
                }
            }
            linked.Token.ThrowIfCancellationRequested();
            Log.Info($"{_tag}: ffmpeg ended the video stream; restarting the encoder");
            pipeline = await ReopenAsync(p, linked.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens the encoder for a new run. The capture target is looked up just before ffmpeg starts; right after
    /// the virtual monitor joined the desktop Windows can still be moving monitors around, and then the output
    /// number or the rectangle is stale by the time ffmpeg uses it. A few more attempts look the target up again.
    /// </summary>
    private async Task<Pipeline> OpenFirstAsync(VideoParams p, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await OpenAsync(p, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException e) when (attempt < FirstOpenAttempts)
            {
                Log.Info($"{_tag}: start failed ({e.Message}); trying again");
                await Task.Delay(RestartDelay, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Retries until an encoder runs again; capture can be unavailable for a few seconds.</summary>
    private async Task<Pipeline> ReopenAsync(VideoParams p, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(RestartDelay, ct).ConfigureAwait(false);
            try
            {
                return await OpenAsync(p, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException e)
            {
                Log.Info($"{_tag}: restart failed ({e.Message}); trying again");
            }
        }
    }

    private static readonly TimeSpan RestartDelay = TimeSpan.FromMilliseconds(500);
    private const int FirstOpenAttempts = 4;

    public ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Logs once per second how far frames trail their capture time when they leave ffmpeg,
    /// relative to the first frame of the run. A growing value means frames queue up inside
    /// ffmpeg or its output pipe (the encoder or the network cannot keep up).
    /// </summary>
    private sealed class EncoderLag(string tag, IPremoLog log)
    {
        private long _firstPts = -1, _firstRead, _windowStart;
        private int _frames;
        private long _min = long.MaxValue, _max = long.MinValue;

        public void OnFrame(uint ptsMs, long readMs)
        {
            if (_firstPts < 0)
            {
                _firstPts = ptsMs;
                _firstRead = _windowStart = readMs;
            }
            long lag = (readMs - _firstRead) - (ptsMs - _firstPts);
            _min = Math.Min(_min, lag);
            _max = Math.Max(_max, lag);
            _frames++;
            if (readMs - _windowStart < 1000) return;
            log.Info($"stats {tag}: {_frames} fr from ffmpeg in {(readMs - _windowStart) / 1000.0:0.00} s, encoder lag {_min}..{_max} ms (vs first frame)");
            _windowStart = readMs;
            _frames = 0;
            _min = long.MaxValue;
            _max = long.MinValue;
        }
    }

    private async Task<Pipeline> OpenAsync(VideoParams p, CancellationToken ct)
    {
        IReadOnlyList<InputVariant> variants = GetInputVariants(p);
        for (int i = 0; i < variants.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            InputVariant variant = variants[i];
            var started = Stopwatch.StartNew();
            Pipeline? pipeline = await Pipeline.TryOpenAsync(_ffmpegPath, BuildArguments(variant, p), _tag, Log, ct).ConfigureAwait(false);
            if (pipeline is not null) return pipeline;
            ct.ThrowIfCancellationRequested();
            string next = i + 1 < variants.Count ? $"; retrying with {variants[i + 1].Name}" : "";
            Log.Info($"{_tag}: ffmpeg ({variant.Name}) exited after {started.ElapsedMilliseconds} ms without output{next}");
        }
        throw new InvalidOperationException($"{_tag}: ffmpeg produced no video (see the ffmpeg lines in the log)");
    }

    /// <summary>Frames between two key frames: ten seconds at 30 fps.</summary>
    private const int KeyFrameInterval = 300;

    private static List<string> BuildArguments(InputVariant variant, VideoParams p)
    {
        int kbps = Math.Max(1, p.BitrateBps / 1000);
        string k = kbps.ToString(CultureInfo.InvariantCulture);
        // The rate-control buffer caps the size of a single frame, i.e. of the key frames: a fifth of a second
        // of the bitrate (13 KB at 512 kbps). A key frame goes out in one piece and the PSP takes 17 KB at a
        // time, so everything behind a larger one waits for a round trip of the link.
        string vbv = Math.Max(1, kbps / 5).ToString(CultureInfo.InvariantCulture);
        string keyint = KeyFrameInterval.ToString(CultureInfo.InvariantCulture);
        var args = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostdin" };
        args.AddRange(variant.Arguments);
        args.AddRange(
        [
            "-c:v", "libx264", "-profile:v", "main", "-level:v", "2.1", "-preset", "veryfast", "-tune", "zerolatency", "-threads", "1",
            "-x264-params",
            // TCP loses nothing, so key frames are only needed to start a run; the rare ones in between are
            // insurance against a decoder that got out of step. Each one is several times the size of the
            // frames around it and was a hiccup every two seconds when the interval was 60.
            $"ref=1:bframes=0:keyint={keyint}:min-keyint={keyint}:scenecut=0:slices=1:sliced-threads=0:weightp=0:8x8dct=0:aud=0:rc-lookahead=0"
                + $":vbv-maxrate={k}:vbv-bufsize={vbv}",
            "-b:v", k + "k", "-flags", "+global_header", "-flush_packets", "1",
            "-f", "flv", "-flvflags", "no_duration_filesize", "pipe:1",
        ]);
        return args;
    }

    /// <summary>A running encoder whose sequence header has been read.</summary>
    private sealed class Pipeline : IAsyncDisposable
    {
        private readonly FfmpegProcess _process;
        private readonly IAsyncEnumerator<FlvVideoTag> _tags;
        private readonly CancellationTokenRegistration _killOnCancel;

        private Pipeline(FfmpegProcess process, IAsyncEnumerator<FlvVideoTag> tags, CancellationTokenRegistration killOnCancel,
            byte[] sps, byte[] pps, int nalLengthSize)
        {
            _process = process;
            _tags = tags;
            _killOnCancel = killOnCancel;
            Sps = sps;
            Pps = pps;
            NalLengthSize = nalLengthSize;
        }

        public byte[] Sps { get; }
        public byte[] Pps { get; }
        public int NalLengthSize { get; }

        /// <summary>Null when ffmpeg ended before sending a sequence header.</summary>
        public static async Task<Pipeline?> TryOpenAsync(string ffmpegPath, List<string> arguments, string tag, IPremoLog log, CancellationToken ct)
        {
            FfmpegProcess process = FfmpegProcess.Start(ffmpegPath, arguments, redirectInput: false, tag, log);
            // Pipe reads do not observe the token; killing the process is what unblocks them.
            CancellationTokenRegistration killOnCancel = ct.Register(process.Kill);
            IAsyncEnumerator<FlvVideoTag> tags = FlvReader.ReadAsync(process.Output, ct).GetAsyncEnumerator(ct);
            try
            {
                while (await MoveNextAsync(tags).ConfigureAwait(false))
                {
                    if (!tags.Current.IsSeqHeader) continue;
                    (byte[] sps, byte[] pps, int nalLengthSize) = H264Tools.ParseAvcC(tags.Current.Data);
                    return new Pipeline(process, tags, killOnCancel, sps, pps, nalLengthSize);
                }
            }
            catch
            {
                await CloseAsync(process, tags, killOnCancel).ConfigureAwait(false);
                throw;
            }
            await CloseAsync(process, tags, killOnCancel).ConfigureAwait(false);
            return null;
        }

        /// <summary>The next FLV video tag, or null at the end of the stream.</summary>
        public async ValueTask<FlvVideoTag?> NextAsync() =>
            await MoveNextAsync(_tags).ConfigureAwait(false) ? _tags.Current : null;

        public ValueTask DisposeAsync() => CloseAsync(_process, _tags, _killOnCancel);

        /// <summary>A killed ffmpeg leaves a truncated stream; that is the end, not an error.</summary>
        private static async ValueTask<bool> MoveNextAsync(IAsyncEnumerator<FlvVideoTag> tags)
        {
            try
            {
                return await tags.MoveNextAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                return false;
            }
        }

        private static async ValueTask CloseAsync(FfmpegProcess process, IAsyncEnumerator<FlvVideoTag> tags, CancellationTokenRegistration killOnCancel)
        {
            process.Kill();
            await killOnCancel.DisposeAsync().ConfigureAwait(false);
            await tags.DisposeAsync().ConfigureAwait(false);
            process.Dispose();
        }
    }
}
