using NAudio.CoreAudioApi;

namespace PspRemote.Host;

/// <summary>
/// WASAPI loopback capture that is woken by the audio engine for every packet (every 10 ms) and has
/// a buffer large enough to survive a busy host.
/// NAudio's own loopback class polls: it sleeps for half the buffer length, so a short buffer loses
/// audio whenever the thread is a few milliseconds late (measured on a laptop while Steam was starting:
/// a quarter of the audio was lost with a 20 ms buffer), and a long one delivers the audio in bursts
/// that run the PSP's small audio queue dry (docs/04 section 5.1).
/// </summary>
internal sealed class LowLatencyLoopbackCapture : WasapiCapture
{
    public const int BufferMs = 200;

    public LowLatencyLoopbackCapture(MMDevice device)
        : base(device, useEventSync: true, audioBufferMillisecondsLength: BufferMs)
    {
    }

    protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback;
}
