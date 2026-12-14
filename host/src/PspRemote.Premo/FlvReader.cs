using System.Runtime.CompilerServices;

namespace PspRemote.Premo;

/// <param name="IsSeqHeader">Data is an AVCDecoderConfigurationRecord.</param>
/// <param name="Data">AVCC payload (length-prefixed NAL units) or the configuration record.</param>
public sealed record FlvVideoTag(bool IsSeqHeader, bool IsKey, uint PtsMs, byte[] Data);

/// <summary>
/// Reads H.264 video tags from an FLV byte stream. FLV delivers each frame complete,
/// while a raw .h264 stream only ends a frame when the next start code arrives.
/// </summary>
public static class FlvReader
{
    private const int TagVideo = 9;
    private const int CodecAvc = 7;
    private const int MaxTagSize = 8 * 1024 * 1024;

    public static async IAsyncEnumerable<FlvVideoTag> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var head = new byte[11];
        if (!await TryReadExactAsync(stream, head.AsMemory(0, 9), ct).ConfigureAwait(false)) yield break;
        if (head[0] != 'F' || head[1] != 'L' || head[2] != 'V') throw new InvalidDataException("not an FLV stream");
        int headerSize = head[5] << 24 | head[6] << 16 | head[7] << 8 | head[8];
        if (headerSize < 9) throw new InvalidDataException("bad FLV header size");
        await SkipAsync(stream, headerSize - 9, ct).ConfigureAwait(false);

        while (true)
        {
            // PreviousTagSize (4 bytes) precedes every tag.
            if (!await TryReadExactAsync(stream, head.AsMemory(0, 4), ct).ConfigureAwait(false)) yield break;
            if (!await TryReadExactAsync(stream, head, ct).ConfigureAwait(false)) yield break;
            int type = head[0] & 0x1F;
            int size = head[1] << 16 | head[2] << 8 | head[3];
            uint timestamp = (uint)(head[7] << 24 | head[4] << 16 | head[5] << 8 | head[6]);
            if (size > MaxTagSize) throw new InvalidDataException("FLV tag too large");

            if (type != TagVideo || size < 5)
            {
                await SkipAsync(stream, size, ct).ConfigureAwait(false);
                continue;
            }

            var body = new byte[size];
            if (!await TryReadExactAsync(stream, body, ct).ConfigureAwait(false)) yield break;
            if ((body[0] & 0x0F) != CodecAvc) continue;
            int packetType = body[1];
            if (packetType > 1) continue; // 2 = end of sequence
            int compositionTime = (body[2] << 16 | body[3] << 8 | body[4]) << 8 >> 8;
            yield return new FlvVideoTag(
                IsSeqHeader: packetType == 0,
                IsKey: body[0] >> 4 == 1,
                PtsMs: (uint)(timestamp + compositionTime),
                Data: body[5..]);
        }
    }

    private static async ValueTask<bool> TryReadExactAsync(Stream s, Memory<byte> buffer, CancellationToken ct)
    {
        int read = await s.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        return read == buffer.Length;
    }

    private static async ValueTask SkipAsync(Stream s, int count, CancellationToken ct)
    {
        if (count <= 0) return;
        var scratch = new byte[Math.Min(count, 4096)];
        while (count > 0)
        {
            int n = await s.ReadAsync(scratch.AsMemory(0, Math.Min(count, scratch.Length)), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            count -= n;
        }
    }
}
