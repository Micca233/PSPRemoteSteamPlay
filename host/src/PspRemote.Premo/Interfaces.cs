using System.Diagnostics;
using System.Globalization;

namespace PspRemote.Premo;

public enum StreamKind { Video, Audio }

/// <param name="Fps">One of 7.5, 10, 15, 30.</param>
public sealed record VideoParams(string Codec, int Width, int Height, double Fps, int BitrateBps)
{
    /// <summary>Frame rate as an ffmpeg rational: "30", "15", "10" or "15/2".</summary>
    public string FpsArg => Fps == 7.5 ? "15/2" : ((int)Fps).ToString(CultureInfo.InvariantCulture);

    /// <summary>Frame rate as it appears in PREMO headers: "7.5", "10", "15", "30".</summary>
    public string FpsText => Fps.ToString("0.#", CultureInfo.InvariantCulture);
}

public sealed record AudioParams(int BitrateBps);

/// <summary>One encoded frame. Video: a complete Annex-B access unit. Audio: one ADTS frame.</summary>
public sealed record EncodedFrame(bool IsKey, uint Pts90k, byte[] Data);

public interface IVideoSource : IAsyncDisposable
{
    /// <summary>Starts the encoder once, reads the sequence header and stops.</summary>
    Task<(byte[] Sps, byte[] Pps)> ProbeParameterSetsAsync(VideoParams p, CancellationToken ct);

    /// <summary>The first frame must be a key frame carrying SPS + PPS + IDR.</summary>
    IAsyncEnumerable<EncodedFrame> StartAsync(VideoParams p, Stopwatch clock, CancellationToken ct);
}

public interface IAudioSource : IAsyncDisposable
{
    IAsyncEnumerable<EncodedFrame> StartAsync(AudioParams p, Stopwatch clock, CancellationToken ct);
}

public interface IPadSink
{
    void OnSessionStart();
    void OnPad(PadSnapshot s);
    void OnSessionEnd();
}

public interface IPremoLog
{
    void Info(string m);

    /// <summary>Raw bytes as seen on the wire. <paramref name="direction"/> is a short tag such as "recv SRCH".</summary>
    void Wire(string direction, ReadOnlySpan<byte> raw);
}

/// <summary>Host identity and limits shared by the discovery responder and the HTTP server.</summary>
public sealed class PremoOptions
{
    public const int DefaultPort = 9293;
    public const int MinBitrateBps = 256_000;
    public const int MaxNicknameBytes = 127;

    public required string Nickname { get; init; }
    public required byte[] HostMac { get; init; }
    public required byte[] Pkey { get; init; }
    public byte FirmwareMajor { get; init; } = 4;
    public byte FirmwareMinor { get; init; } = 92;

    /// <summary>Upper bound for the video bitrate; may be changed while running.</summary>
    public int MaxBitrateBps { get; set; } = 1_024_000;

    /// <summary>
    /// Lower the video bitrate (down to <see cref="BitrateGovernor.FloorBps"/>) while the link to the PSP cannot
    /// carry it, and raise it again when it can. May be changed while running.
    /// </summary>
    public bool AdaptiveBitrate { get; set; } = true;

    /// <summary>docs/03 section 4.4: send ADTS frames instead of raw AAC frames.</summary>
    public bool AudioAdts { get; init; }

    /// <summary>
    /// Added to every audio timestamp. The PSP shows a video frame only when the audio it is playing
    /// has reached the frame's timestamp (docs/04, video renderer), so the video inherits the whole
    /// audio buffering delay. A lead larger than that delay lets frames show as soon as they are decoded.
    /// May be changed while running; applies to the next audio stream.
    /// </summary>
    public int AudioLeadMs { get; set; }

    public void Validate()
    {
        if (HostMac.Length != 6) throw new ArgumentException("HostMac must be 6 bytes");
        if (Pkey.Length != 16) throw new ArgumentException("Pkey must be 16 bytes");
        int n = System.Text.Encoding.UTF8.GetByteCount(Nickname);
        if (n == 0 || n > MaxNicknameBytes) throw new ArgumentException("Nickname must be 1..127 UTF-8 bytes");
    }
}
