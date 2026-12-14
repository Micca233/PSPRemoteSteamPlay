using System.Globalization;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>Captures a monitor with ddagrab (Desktop Duplication), falling back to gdigrab, scaled into 480x272.</summary>
public sealed class FfmpegVideoSource : FfmpegH264Source
{
    private const string ScaleAndPad =
        "scale=480:272:flags=area:force_original_aspect_ratio=decrease,pad=480:272:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p";

    private readonly Func<string?> _device;

    /// <param name="device">GDI name (\\.\DISPLAYn) of the monitor to capture; read at every encoder start.</param>
    public FfmpegVideoSource(string ffmpegPath, Func<string?> device, bool addAud, IPremoLog log)
        : base(ffmpegPath, addAud, log, "video(desktop)")
    {
        _device = device;
    }

    protected override IReadOnlyList<InputVariant> GetInputVariants(VideoParams p)
    {
        string? device = _device();
        var variants = new List<InputVariant>();
        if (device is not null && DxgiOutputs.Find(device) is var (adapter, output))
        {
            string a = adapter.ToString(CultureInfo.InvariantCulture), o = output.ToString(CultureInfo.InvariantCulture);
            variants.Add(new InputVariant($"ddagrab {device} (adapter {a}, output {o})",
            [
                // ddagrab numbers outputs per adapter, so it needs a D3D11 device on the monitor's own adapter.
                "-init_hw_device", $"d3d11va=capture:{a}", "-filter_hw_device", "capture",
                "-filter_complex", $"ddagrab=output_idx={o}:framerate={p.FpsArg}:draw_mouse=1,hwdownload,format=bgra,{ScaleAndPad}[v]",
                "-map", "[v]",
            ]));
        }
        if (device is not null && DisplayModes.Bounds(device) is { } r)
        {
            variants.Add(new InputVariant($"gdigrab {device}",
            [
                "-f", "gdigrab", "-framerate", p.FpsArg, "-draw_mouse", "1",
                "-offset_x", r.X.ToString(CultureInfo.InvariantCulture), "-offset_y", r.Y.ToString(CultureInfo.InvariantCulture),
                "-video_size", $"{r.Width}x{r.Height}", "-i", "desktop",
                "-vf", ScaleAndPad,
            ]));
        }
        else
        {
            Log.Info($"video(desktop): monitor {device ?? "(none)"} is not attached; capturing the whole desktop");
            variants.Add(new InputVariant("gdigrab desktop", ["-f", "gdigrab", "-framerate", p.FpsArg, "-draw_mouse", "1", "-i", "desktop", "-vf", ScaleAndPad]));
        }
        return variants;
    }
}
