using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PspRemote.Premo;

/// <summary>
/// Builds one HTTP chunk per frame: "%06x\r\n" + 32-byte header + payload + "\r\n"
/// (docs/03 sections 4.2 to 4.4). One instance per stream connection; not thread-safe.
/// </summary>
public sealed class StreamPacketizer : IDisposable
{
    public const int HeaderSize = 32;
    public const int ChunkPrefixSize = 8;
    public const int ChunkSuffixSize = 2;

    /// <summary>The PSP rejects encrypted frames larger than this (docs/03 section 4.3).</summary>
    public const int MaxEncryptedPayload = 0x14000;

    public const byte VideoType = 0xFF;
    public const byte AudioType = 0x80;
    public const byte VideoKeyFrame = 0x04;
    public const byte VideoDeltaFrame = 0x01;

    private readonly StreamKind _kind;
    private readonly uint _ssrc;
    private readonly byte _fps;
    private readonly Aes _aes;
    private readonly byte[] _iv;
    private byte[] _buffer = new byte[64 * 1024];

    public StreamPacketizer(StreamKind kind, uint ssrc, double fps, byte[] key, byte[] iv)
    {
        _kind = kind;
        _ssrc = ssrc;
        _fps = (byte)fps;
        _aes = PremoCrypto.CreateAes(key);
        _iv = iv;
    }

    /// <summary>The returned memory is valid until the next call.</summary>
    public ReadOnlyMemory<byte> Build(ushort seq, uint ts90k, ReadOnlySpan<byte> payload, bool encrypt, bool keyFrame)
    {
        int packet = HeaderSize + payload.Length;
        if (packet > 0xFFFFFF) throw new ArgumentException("frame too large for a 6-digit chunk size", nameof(payload));
        int total = ChunkPrefixSize + packet + ChunkSuffixSize;
        if (_buffer.Length < total) _buffer = new byte[Math.Max(total, _buffer.Length * 2)];
        Span<byte> b = _buffer.AsSpan(0, total);

        WriteHex6(b, packet);
        b[6] = (byte)'\r';
        b[7] = (byte)'\n';

        Span<byte> h = b.Slice(ChunkPrefixSize, HeaderSize);
        h.Clear();
        h[0] = 0x80;
        h[1] = _kind == StreamKind.Video ? VideoType : AudioType;
        BinaryPrimitives.WriteUInt16BigEndian(h[2..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(h[4..], ts90k);
        BinaryPrimitives.WriteUInt32BigEndian(h[8..], _ssrc);
        BinaryPrimitives.WriteUInt32BigEndian(h[14..], (uint)payload.Length);
        BinaryPrimitives.WriteUInt32BigEndian(h[18..], (uint)payload.Length);
        if (_kind == StreamKind.Video)
        {
            h[22] = (byte)(encrypt ? 1 : 0);
            h[23] = keyFrame ? VideoKeyFrame : VideoDeltaFrame;
            h[24] = 480 / 16;
            h[25] = 272 / 16;
            h[27] = _fps;
        }
        else
        {
            h[24] = 2;
            h[25] = AdtsReader.SampleRateIndex48000;
            h[26] = (byte)(encrypt ? 1 : 0);
        }

        Span<byte> body = b.Slice(ChunkPrefixSize + HeaderSize, payload.Length);
        payload.CopyTo(body);
        if (encrypt) PremoCrypto.EncryptPayloadInPlace(body, _aes, _iv);

        b[^2] = (byte)'\r';
        b[^1] = (byte)'\n';
        return _buffer.AsMemory(0, total);
    }

    public void Dispose() => _aes.Dispose();

    private static void WriteHex6(Span<byte> dest, int value)
    {
        ReadOnlySpan<byte> digits = "0123456789abcdef"u8;
        for (int i = 5; i >= 0; i--)
        {
            dest[i] = digits[value & 0xF];
            value >>= 4;
        }
    }
}
