using System.Diagnostics;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>Encodes silence at real-time pace; used by tests, the self-test and hosts without a playback device.</summary>
public sealed class SilentAudioSource : IAudioSource
{
    private readonly string _ffmpegPath;
    private readonly IPremoLog _log;

    public SilentAudioSource(string ffmpegPath, IPremoLog log)
    {
        _ffmpegPath = ffmpegPath;
        _log = log;
    }

    public IAsyncEnumerable<EncodedFrame> StartAsync(AudioParams p, Stopwatch clock, CancellationToken ct) =>
        AacEncoderPipeline.RunAsync(_ffmpegPath, p, clock, AacEncoderPipeline.FeedSilenceAsync, "audio(silent)", _log, ct);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
