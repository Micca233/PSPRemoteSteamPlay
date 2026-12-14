using System.Buffers.Binary;

namespace PspRemote.Premo;

/// <summary>AVCC (length-prefixed) to Annex-B conversion for the PREMO video stream (docs/03 section 4.3).</summary>
public static class H264Tools
{
    public const int NalSlice = 1, NalIdr = 5, NalSei = 6, NalSps = 7, NalPps = 8, NalAud = 9;

    private static ReadOnlySpan<byte> StartCode => [0, 0, 0, 1];
    private static ReadOnlySpan<byte> AudNal => [0x09, 0xF0];

    /// <summary>Reads the first SPS and PPS of an AVCDecoderConfigurationRecord.</summary>
    public static (byte[] Sps, byte[] Pps, int NalLengthSize) ParseAvcC(ReadOnlySpan<byte> avcc)
    {
        if (avcc.Length < 7 || avcc[0] != 1) throw new InvalidDataException("not an AVCDecoderConfigurationRecord");
        int nalLengthSize = (avcc[4] & 3) + 1;
        int pos = 5;
        int spsCount = avcc[pos++] & 0x1F;
        if (spsCount < 1) throw new InvalidDataException("avcC without SPS");
        byte[]? sps = null;
        for (int i = 0; i < spsCount; i++)
        {
            ReadOnlySpan<byte> unit = ReadUnit(avcc, ref pos);
            sps ??= unit.ToArray();
        }
        if (pos >= avcc.Length) throw new InvalidDataException("avcC truncated");
        int ppsCount = avcc[pos++];
        if (ppsCount < 1) throw new InvalidDataException("avcC without PPS");
        byte[] pps = ReadUnit(avcc, ref pos).ToArray();
        return (sps!, pps, nalLengthSize);
    }

    /// <summary>
    /// Converts one AVCC access unit. SEI, AUD and in-band parameter sets are dropped;
    /// key frames get SPS + PPS in front of the first slice.
    /// </summary>
    public static byte[] AvccToAnnexB(ReadOnlySpan<byte> frame, int nalLengthSize, bool isKey,
        ReadOnlySpan<byte> sps, ReadOnlySpan<byte> pps, bool addAud = false)
    {
        // Sizes are equal when nalLengthSize is 4, so the input length is a tight upper bound.
        int capacity = frame.Length + (nalLengthSize < 4 ? 64 + frame.Length / 2 : 0)
            + (addAud ? 6 : 0) + (isKey ? 8 + sps.Length + pps.Length : 0);
        var output = new byte[capacity];
        int o = 0;
        if (addAud) Append(output, ref o, AudNal);
        if (isKey)
        {
            Append(output, ref o, sps);
            Append(output, ref o, pps);
        }

        int pos = 0;
        while (pos + nalLengthSize <= frame.Length)
        {
            int len = nalLengthSize switch
            {
                4 => (int)BinaryPrimitives.ReadUInt32BigEndian(frame[pos..]),
                3 => frame[pos] << 16 | frame[pos + 1] << 8 | frame[pos + 2],
                2 => BinaryPrimitives.ReadUInt16BigEndian(frame[pos..]),
                _ => frame[pos],
            };
            pos += nalLengthSize;
            if (len <= 0 || pos + len > frame.Length) throw new InvalidDataException("bad NAL length in AVCC frame");
            ReadOnlySpan<byte> nal = frame.Slice(pos, len);
            pos += len;
            int type = nal[0] & 0x1F;
            if (type is NalSei or NalAud or NalSps or NalPps) continue;
            Append(output, ref o, nal);
        }
        return o == output.Length ? output : output[..o];
    }

    /// <summary>Value of PREMO-Video-Config: lowercase hex of 00000001+SPS+00000001+PPS.</summary>
    public static string BuildConfigHex(ReadOnlySpan<byte> sps, ReadOnlySpan<byte> pps)
    {
        var raw = new byte[8 + sps.Length + pps.Length];
        int o = 0;
        Append(raw, ref o, sps);
        Append(raw, ref o, pps);
        return Convert.ToHexString(raw).ToLowerInvariant();
    }

    /// <summary>Returns the payload of the first NAL of the given type in an Annex-B buffer, or empty.</summary>
    public static ReadOnlySpan<byte> FindNal(ReadOnlySpan<byte> annexB, int nalType)
    {
        int pos = 0;
        while (true)
        {
            int start = NextStartCode(annexB, pos, out int scLen);
            if (start < 0) return default;
            int nalStart = start + scLen;
            int next = NextStartCode(annexB, nalStart, out _);
            int nalEnd = next < 0 ? annexB.Length : next;
            if (nalStart < annexB.Length && (annexB[nalStart] & 0x1F) == nalType) return annexB[nalStart..nalEnd];
            if (next < 0) return default;
            pos = next;
        }
    }

    private static int NextStartCode(ReadOnlySpan<byte> b, int from, out int length)
    {
        for (int i = from; i + 3 <= b.Length; i++)
        {
            if (b[i] != 0 || b[i + 1] != 0) continue;
            if (b[i + 2] == 1) { length = 3; return i; }
            if (i + 4 <= b.Length && b[i + 2] == 0 && b[i + 3] == 1) { length = 4; return i; }
        }
        length = 0;
        return -1;
    }

    private static ReadOnlySpan<byte> ReadUnit(ReadOnlySpan<byte> avcc, ref int pos)
    {
        if (pos + 2 > avcc.Length) throw new InvalidDataException("avcC truncated");
        int len = BinaryPrimitives.ReadUInt16BigEndian(avcc[pos..]);
        pos += 2;
        if (pos + len > avcc.Length) throw new InvalidDataException("avcC truncated");
        ReadOnlySpan<byte> unit = avcc.Slice(pos, len);
        pos += len;
        return unit;
    }

    private static void Append(byte[] output, ref int o, ReadOnlySpan<byte> nal)
    {
        StartCode.CopyTo(output.AsSpan(o));
        nal.CopyTo(output.AsSpan(o + 4));
        o += 4 + nal.Length;
    }
}
