using System.Security.Cryptography;
using System.Text;
using PspRemote.Premo;

namespace PspRemote.Tests;

public class StreamPacketizerTests
{
    private static readonly byte[] Key = Convert.FromHexString("2b7e151628aed2a6abf7158809cf4f3c");
    private static readonly byte[] Iv = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");

    [Fact]
    public void VideoKeyFrame_ChunkAndHeaderBytes()
    {
        byte[] payload = Convert.FromHexString("6bc1bee22e409f96e93d7e117393172a" + "0102030405");
        using var p = new StreamPacketizer(StreamKind.Video, 0xAABBCCDD, 30, Key, Iv);
        byte[] chunk = p.Build(seq: 0x1234, ts90k: 0x01020304, payload, encrypt: true, keyFrame: true).ToArray();

        // 32 + 21 = 53 = 0x35
        Assert.Equal("000035\r\n", Encoding.ASCII.GetString(chunk, 0, 8));
        Assert.Equal(8 + 32 + 21 + 2, chunk.Length);
        Assert.Equal("\r\n", Encoding.ASCII.GetString(chunk, chunk.Length - 2, 2));

        byte[] h = chunk[8..40];
        Assert.Equal(
            "80FF" + "1234" + "01020304" + "AABBCCDD" + "0000" + "00000015" + "00000015" +
            "01" + "04" + "1E" + "11" + "00" + "1E" + "00000000",
            Convert.ToHexString(h));

        // first 16 bytes encrypted (NIST F.2.1 block 1), 5-byte tail in clear
        Assert.Equal("7649ABAC8119B246CEE98E9B12E9197D" + "0102030405", Convert.ToHexString(chunk, 40, 21));
    }

    [Fact]
    public void VideoDeltaFrame_IsNotEncrypted_AndFlagged01()
    {
        byte[] payload = [0, 0, 0, 1, 0x41, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9];
        using var p = new StreamPacketizer(StreamKind.Video, 1, 15, Key, Iv);
        byte[] chunk = p.Build(7, 90000, payload, encrypt: false, keyFrame: false).ToArray();

        Assert.Equal(0x00, chunk[8 + 22]);
        Assert.Equal(0x01, chunk[8 + 23]);
        Assert.Equal(15, chunk[8 + 27]);
        Assert.Equal(payload, chunk[40..^2]);
    }

    [Fact]
    public void AudioPacket_HeaderBytes()
    {
        var payload = new byte[32];
        using var p = new StreamPacketizer(StreamKind.Audio, 0x01020304, 0, Key, Iv);
        byte[] chunk = p.Build(2, 1920, payload, encrypt: true, keyFrame: false).ToArray();

        Assert.Equal("000040\r\n", Encoding.ASCII.GetString(chunk, 0, 8));
        byte[] h = chunk[8..40];
        Assert.Equal(
            "8080" + "0002" + "00000780" + "01020304" + "0000" + "00000020" + "00000020" +
            "00" + "00" + "02" + "03" + "01" + "00" + "00000000",
            Convert.ToHexString(h));
        using Aes aes = PremoCrypto.CreateAes(Key);
        Assert.Equal(aes.EncryptCbc(payload, Iv, PaddingMode.None), chunk[40..^2]);
    }

    [Fact]
    public void Build_GrowsBufferForLargeFrames_AndEveryPacketRestartsFromSameIv()
    {
        var big = new byte[100_000];
        using var p = new StreamPacketizer(StreamKind.Video, 1, 30, Key, Iv);
        byte[] first = p.Build(0, 0, big, true, true).ToArray();
        byte[] second = p.Build(1, 0, big, true, true).ToArray();

        Assert.Equal("0186c0\r\n", Encoding.ASCII.GetString(first, 0, 8)); // 100032
        Assert.Equal(first[40..^2], second[40..^2]);
    }
}

public class DiscoveryRespTests
{
    [Fact]
    public void Resp_Is156Bytes_WithEveryFieldInPlace()
    {
        var options = new PremoOptions
        {
            Nickname = "Steam-PC",
            HostMac = [0xA0, 0xAD, 0x9F, 0xB5, 0x51, 0x48],
            Pkey = new byte[16],
            FirmwareMajor = 4,
            FirmwareMinor = 92,
        };
        byte[] r = DiscoveryResponder.BuildResp(options);

        Assert.Equal(156, r.Length);
        Assert.Equal("RESP", Encoding.ASCII.GetString(r, 0, 4));
        Assert.Equal([0x01, 4, 92, 0x01, 0x00, 0x00], r[4..10]);
        Assert.Equal(options.HostMac, r[10..16]);
        Assert.Equal("Steam-PC", Encoding.UTF8.GetString(r, 16, 8));
        Assert.All(r[24..144], b => Assert.Equal(0, b));
        Assert.Equal("NPXS01003_00", Encoding.ASCII.GetString(r, 144, 12));
    }

    [Theory]
    [InlineData(5, 16, "ok")]
    [InlineData(6, 15, "ok")]
    [InlineData(6, 16, "")]
    public void Options_Validate_RejectsBadIdentity(int macLength, int keyLength, string nickname)
    {
        var options = new PremoOptions { Nickname = nickname, HostMac = new byte[macLength], Pkey = new byte[keyLength] };
        Assert.Throws<ArgumentException>(options.Validate);
    }
}

public class PadStateTests
{
    private static byte[] Idle()
    {
        var s = new byte[128];
        foreach (int o in new[] { 9, 11, 13, 15 }) s[o] = 0x80;
        return s;
    }

    // Open-RP codes: (state byte index << 8) | mask
    [Theory]
    [InlineData(0x0501, PadButtons.Select)]
    [InlineData(0x0502, PadButtons.L3)]
    [InlineData(0x0504, PadButtons.R3)]
    [InlineData(0x0508, PadButtons.Start)]
    [InlineData(0x0510, PadButtons.Up)]
    [InlineData(0x0520, PadButtons.Right)]
    [InlineData(0x0540, PadButtons.Down)]
    [InlineData(0x0580, PadButtons.Left)]
    [InlineData(0x0701, PadButtons.R2)]
    [InlineData(0x0702, PadButtons.L2)]
    [InlineData(0x0704, PadButtons.L1)]
    [InlineData(0x0708, PadButtons.R1)]
    [InlineData(0x0710, PadButtons.Triangle)]
    [InlineData(0x0720, PadButtons.Circle)]
    [InlineData(0x0740, PadButtons.Cross)]
    [InlineData(0x0780, PadButtons.Square)]
    public void Parse_MapsEveryButtonBit(int orpCode, PadButtons expected)
    {
        byte[] s = Idle();
        s[orpCode >> 8] = (byte)orpCode;
        PadSnapshot snap = PadState.Parse(s);
        Assert.Equal(expected, snap.Buttons);
        Assert.False(snap.Home);
    }

    [Fact]
    public void Parse_ReadsSticksEventIdTimestampAndSpecialBits()
    {
        byte[] s = Idle();
        s[0x09] = 10; s[0x0B] = 20;   // right stick X, Y
        s[0x0D] = 30; s[0x0F] = 40;   // left stick X, Y
        s[0x40] = 0x00; s[0x41] = 0x01; s[0x42] = 0x02; s[0x43] = 0x03;
        s[0x48] = 0x0A; s[0x49] = 0x0B; s[0x4A] = 0x0C; s[0x4B] = 0x0D;
        s[1] = 0x01;
        PadSnapshot snap = PadState.Parse(s);

        Assert.Equal((10, 20, 30, 40), (snap.RX, snap.RY, snap.LX, snap.LY));
        Assert.Equal(0x00010203u, snap.Timestamp);
        Assert.Equal(0x0A0B0C0Du, snap.EventId);
        Assert.True(snap.Home);
        Assert.False(snap.HomeLong);
        Assert.False(snap.Dummy);

        s[1] = 0x04;
        Assert.True(PadState.Parse(s).HomeLong);
        s[1] = 0x02;
        Assert.True(PadState.Parse(s).Dummy);
    }

    [Fact]
    public void Parse_RejectsWrongLength() => Assert.Throws<ArgumentException>(() => PadState.Parse(new byte[127]));

    [Theory]
    [InlineData(128, false, 0)]
    [InlineData(255, false, 32639)]
    [InlineData(0, false, -32768)]
    [InlineData(255, true, -32639)]
    [InlineData(0, true, 32767)]
    [InlineData(129, false, 257)]
    public void ToXInputAxis_ScalesAndInverts(byte v, bool invert, short expected) =>
        Assert.Equal(expected, PadState.ToXInputAxis(v, invert));
}

public class PairFileTests
{
    [Fact]
    public void Crc32_MatchesStandardCheckValue() =>
        Assert.Equal(0xCBF43926u, PairFile.Crc32("123456789"u8));

    [Fact]
    public void Build_PutsFieldsAtDocumentedOffsets()
    {
        byte[] mac = [1, 2, 3, 4, 5, 6];
        byte[] key = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
        byte[] f = PairFile.Build("Steam-主机", mac, key, keyType: 1);

        Assert.Equal(256, f.Length);
        Assert.Equal("PRSP", Encoding.ASCII.GetString(f, 0, 4));
        Assert.Equal(1u, BitConverter.ToUInt32(f, 4));
        Assert.Equal(1u, BitConverter.ToUInt32(f, 8));
        Assert.Equal(mac, f[12..18]);
        Assert.Equal([0, 0], f[18..20]);
        Assert.Equal(key, f[20..36]);
        byte[] name = Encoding.UTF8.GetBytes("Steam-主机");
        Assert.Equal(name, f[36..(36 + name.Length)]);
        Assert.All(f[(36 + name.Length)..252], b => Assert.Equal(0, b));
        Assert.Equal(PairFile.Crc32(f.AsSpan(0, 252)), BitConverter.ToUInt32(f, 252));
    }

    [Fact]
    public void Build_RejectsNameThatLeavesNoTerminator() =>
        Assert.Throws<ArgumentException>(() => PairFile.Build(new string('x', 128), new byte[6], new byte[16], 1));
}
