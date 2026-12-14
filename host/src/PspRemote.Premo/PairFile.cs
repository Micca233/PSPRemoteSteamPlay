using System.Buffers.Binary;
using System.Text;

namespace PspRemote.Premo;

/// <summary>pair.dat: 256 bytes read by the PSP pairing program (psp/pair/main.c).</summary>
public static class PairFile
{
    public const int Size = 256;
    public const int NameOffset = 36;
    public const int NameSize = 128;
    public const int CrcOffset = 252;
    public const uint Version = 1;

    public static byte[] Build(string name, ReadOnlySpan<byte> mac, ReadOnlySpan<byte> key, uint keyType)
    {
        if (mac.Length != 6) throw new ArgumentException("MAC must be 6 bytes", nameof(mac));
        if (key.Length != 16) throw new ArgumentException("key must be 16 bytes", nameof(key));
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        if (nameBytes.Length == 0 || nameBytes.Length >= NameSize) throw new ArgumentException("name must be 1..127 UTF-8 bytes", nameof(name));

        var b = new byte[Size];
        "PRSP"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), keyType);
        mac.CopyTo(b.AsSpan(12));
        key.CopyTo(b.AsSpan(20));
        nameBytes.CopyTo(b.AsSpan(NameOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(CrcOffset), Crc32(b.AsSpan(0, CrcOffset)));
        return b;
    }

    /// <summary>CRC-32/IEEE (zlib), polynomial 0xEDB88320.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte v in data)
        {
            crc ^= v;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xEDB88320 & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }
}
