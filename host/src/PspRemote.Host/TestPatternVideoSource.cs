using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>A real-time ffmpeg test pattern through the same encoder settings as the desktop source.</summary>
public sealed class TestPatternVideoSource : FfmpegH264Source
{
    public TestPatternVideoSource(string ffmpegPath, bool addAud, IPremoLog log)
        : base(ffmpegPath, addAud, log, "video(test)")
    {
    }

    protected override IReadOnlyList<InputVariant> GetInputVariants(VideoParams p) =>
    [
        new InputVariant("testsrc2",
        [
            "-re", "-f", "lavfi", "-i", $"testsrc2=size=480x272:rate={p.FpsArg}",
            "-pix_fmt", "yuv420p",
        ]),
    ];
}
