using NAudio.Wave;
using PspRemote.Host;

namespace PspRemote.Tests;

public class PlaybackVolumeTests
{
    [Theory]
    [InlineData(0f, 1f)]        // full volume: nothing to undo
    [InlineData(-6.0206f, 2f)]  // the slider halved the level: double it
    [InlineData(-20f, 10f)]
    [InlineData(-96f, 1000f)]   // slider at the bottom: capped at 60 dB
    public void Compensation_UndoesExactlyWhatTheVolumeTookAway(float volumeDb, float expected)
    {
        Assert.Equal(expected, PlaybackVolume.Compensation(volumeDb), 3);
    }

    private sealed class Constant(float value, int channels) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Fill(value);
            return count;
        }
    }

    [Fact]
    public void Gain_IsReachedGraduallyAcrossABlock_ThenHeld()
    {
        float gain = 1f;
        var provider = new GainSampleProvider(new Constant(0.1f, channels: 2), () => gain);
        var block = new float[200];

        provider.Read(block, 0, block.Length);
        Assert.All(block, s => Assert.Equal(0.1f, s));

        gain = 3f;
        provider.Read(block, 0, block.Length);
        Assert.InRange(block[0], 0.1f, 0.11f);               // starts where the last block ended
        Assert.Equal(block[0], block[1]);                     // both channels of a frame get the same gain
        Assert.Equal(0.3f, block[^1], 4);                     // and arrives at the new gain
        for (int i = 2; i < block.Length; i += 2) Assert.True(block[i] > block[i - 2]);

        provider.Read(block, 0, block.Length);
        Assert.All(block, s => Assert.Equal(0.3f, s, 4));
    }
}
