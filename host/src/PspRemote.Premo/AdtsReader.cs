using System.Runtime.CompilerServices;

namespace PspRemote.Premo;

/// <summary>Splits an ADTS AAC byte stream into frames (docs/03 section 4.4).</summary>
public static class AdtsReader
{
    public const int SampleRateIndex48000 = 3;
    public const int SamplesPerFrame = 1024;

    /// <summary>90 kHz ticks per 1024-sample frame at 48 kHz.</summary>
    public const uint TicksPerFrame = 1920;

    /// <summary>Yields complete ADTS frames, header included.</summary>
    public static async IAsyncEnumerable<byte[]> ReadFramesAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var head = new byte[7];
        while (true)
        {
            int read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (read < head.Length) yield break;

            // Resynchronise on the 12-bit sync word if the stream is not aligned.
            while (!IsSync(head))
            {
                head.AsSpan(1).CopyTo(head);
                if (await stream.ReadAtLeastAsync(head.AsMemory(6, 1), 1, throwOnEndOfStream: false, ct).ConfigureAwait(false) == 0) yield break;
            }

            int length = (head[3] & 3) << 11 | head[4] << 3 | head[5] >> 5;
            if (length < HeaderLength(head)) throw new InvalidDataException("bad ADTS frame length");
            var frame = new byte[length];
            head.CopyTo(frame, 0);
            int rest = length - head.Length;
            if (await stream.ReadAtLeastAsync(frame.AsMemory(head.Length), rest, throwOnEndOfStream: false, ct).ConfigureAwait(false) < rest) yield break;
            yield return frame;
        }
    }

    public static bool IsSync(ReadOnlySpan<byte> frame) => frame.Length >= 2 && frame[0] == 0xFF && (frame[1] & 0xF6) == 0xF0;

    /// <summary>7 bytes, or 9 when the frame carries a CRC.</summary>
    public static int HeaderLength(ReadOnlySpan<byte> frame) => (frame[1] & 1) != 0 ? 7 : 9;

    /// <summary>Sets the ID bit (1 = MPEG-2 AAC).</summary>
    public static void SetMpeg2Id(Span<byte> frame) => frame[1] |= 0x08;

    /// <summary>Builds a 7-byte AAC-LC ADTS header for a raw frame of <paramref name="rawLength"/> bytes.</summary>
    public static void WriteHeader(Span<byte> header, int rawLength, int sampleRateIndex, int channels)
    {
        int n = rawLength + 7;
        header[0] = 0xFF;
        header[1] = 0xF1;
        header[2] = (byte)(1 << 6 | sampleRateIndex << 2 | channels >> 2);
        header[3] = (byte)((channels & 3) << 6 | n >> 11);
        header[4] = (byte)(n >> 3);
        header[5] = (byte)((n & 7) << 5 | 0x1F);
        header[6] = 0xFC;
    }
}
