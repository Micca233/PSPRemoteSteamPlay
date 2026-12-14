using NAudio.Wave;

namespace PspRemote.Host;

/// <summary>
/// Keeps the sound sent to the PSP independent of the volume of the playback device it is captured from.
/// Loopback capture taps the device's mix after the volume slider has been applied, so the captured sound
/// gets quieter with the slider; the capture is amplified by exactly what the slider took away.
/// <para>
/// Windows documents that a device with a hardware volume control is captured at full level. The first
/// laptop this ran on reports hardware volume for its Realtek speakers and still delivers the capture
/// scaled by the slider (v0.2.4 trusted the flag and sent near silence at 18 %), as does a USB interface
/// that reports software volume. So the flag is only logged and the compensation is always applied. The
/// session's virtual speaker (<see cref="SessionSpeaker"/>) avoids the question: it is set to full volume.
/// </para>
/// </summary>
internal static class PlaybackVolume
{
    /// <summary>Most the capture is raised by; a slider near zero leaves too little signal to restore.</summary>
    public const float MaxBoostDb = 60;

    /// <summary>The factor that restores the full level.</summary>
    /// <param name="volumeDb">The endpoint's master volume: 0 at full volume, negative below.</param>
    public static float Compensation(float volumeDb) =>
        volumeDb < 0 ? (float)Math.Pow(10, Math.Min(MaxBoostDb, -volumeDb) / 20) : 1f;
}

/// <summary>
/// Multiplies the samples by a gain that is asked for once per block and reached gradually across the
/// block, so that moving the volume slider does not click.
/// </summary>
internal sealed class GainSampleProvider(ISampleProvider source, Func<float> gain) : ISampleProvider
{
    private float _current = 1f;

    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int read = source.Read(buffer, offset, count);
        float target = gain();
        if (target == 1f && _current == 1f) return read;

        int channels = WaveFormat.Channels, frames = read / channels;
        float step = frames > 0 ? (target - _current) / frames : 0;
        float g = _current;
        for (int frame = 0, i = offset; frame < frames; frame++)
        {
            g += step;
            for (int channel = 0; channel < channels; channel++, i++) buffer[i] *= g;
        }
        _current = target;
        return read;
    }
}
