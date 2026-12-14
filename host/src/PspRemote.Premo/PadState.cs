using System.Buffers.Binary;

namespace PspRemote.Premo;

/// <summary>Button bits: high byte = state byte 5, low byte = state byte 7 (docs/03 section 5).</summary>
[Flags]
public enum PadButtons : ushort
{
    None = 0,
    R2 = 0x0001, L2 = 0x0002, L1 = 0x0004, R1 = 0x0008,
    Triangle = 0x0010, Circle = 0x0020, Cross = 0x0040, Square = 0x0080,
    Select = 0x0100, L3 = 0x0200, R3 = 0x0400, Start = 0x0800,
    Up = 0x1000, Right = 0x2000, Down = 0x4000, Left = 0x8000,
}

public readonly record struct PadSnapshot(
    PadButtons Buttons, bool Home, bool HomeLong, bool Dummy,
    byte LX, byte LY, byte RX, byte RY, uint EventId, uint Timestamp)
{
    public bool Has(PadButtons b) => (Buttons & b) != 0;
}

public static class PadState
{
    public const int Size = 128;
    public const int BatchCount = 60;

    public static PadSnapshot Parse(ReadOnlySpan<byte> s)
    {
        if (s.Length != Size) throw new ArgumentException("pad state must be 128 bytes", nameof(s));
        return new PadSnapshot(
            Buttons: (PadButtons)(s[5] << 8 | s[7]),
            Home: (s[1] & 0x01) != 0,
            HomeLong: (s[1] & 0x04) != 0,
            Dummy: (s[1] & 0x02) != 0,
            LX: Axis(s, 0x0C), LY: Axis(s, 0x0E), RX: Axis(s, 0x08), RY: Axis(s, 0x0A),
            EventId: BinaryPrimitives.ReadUInt32BigEndian(s[0x48..]),
            Timestamp: BinaryPrimitives.ReadUInt32BigEndian(s[0x40..]));
    }

    /// <summary>0..255 with centre 128 to a signed 16-bit axis.</summary>
    public static short ToXInputAxis(byte v, bool invert)
    {
        int x = Math.Clamp((v - 128) * 257, short.MinValue, short.MaxValue);
        if (invert) x = Math.Clamp(-x, short.MinValue, short.MaxValue);
        return (short)x;
    }

    private static byte Axis(ReadOnlySpan<byte> s, int offset) =>
        (byte)Math.Min(BinaryPrimitives.ReadUInt16BigEndian(s[offset..]), (ushort)255);
}
