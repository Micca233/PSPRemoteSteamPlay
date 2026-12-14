using PspRemote.Premo;

namespace PspRemote.Tests;

public class H264ToolsTests
{
    private static readonly byte[] Sps = [0x67, 0x4D, 0x40, 0x15, 0x96, 0x52];
    private static readonly byte[] Pps = [0x68, 0xEE, 0x38, 0x80];

    private static byte[] AvcC() =>
    [
        0x01, 0x4D, 0x40, 0x15, 0xFF,           // version, profile, compat, level, 4-byte NAL lengths
        0xE1, 0x00, (byte)Sps.Length, .. Sps,   // one SPS
        0x01, 0x00, (byte)Pps.Length, .. Pps,   // one PPS
    ];

    private static byte[] Avcc(params byte[][] nals) =>
        nals.SelectMany(n => new byte[] { 0, 0, (byte)(n.Length >> 8), (byte)n.Length }.Concat(n)).ToArray();

    [Fact]
    public void ParseAvcC_ReturnsSpsPpsAndLengthSize()
    {
        var (sps, pps, nalLengthSize) = H264Tools.ParseAvcC(AvcC());
        Assert.Equal(Sps, sps);
        Assert.Equal(Pps, pps);
        Assert.Equal(4, nalLengthSize);
    }

    [Fact]
    public void ParseAvcC_RejectsGarbage() =>
        Assert.Throws<InvalidDataException>(() => H264Tools.ParseAvcC([0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06]));

    [Fact]
    public void KeyFrame_GetsParameterSetsInFront_AndSeiIsDropped()
    {
        byte[] sei = [0x06, 0x05, 0x01, 0xAA, 0x80];
        byte[] idr = [0x65, 0x88, 0x84, 0x00, 0x10];
        byte[] annexB = H264Tools.AvccToAnnexB(Avcc(sei, idr), 4, isKey: true, Sps, Pps);

        byte[] expected = [0, 0, 0, 1, .. Sps, 0, 0, 0, 1, .. Pps, 0, 0, 0, 1, .. idr];
        Assert.Equal(expected, annexB);
    }

    [Fact]
    public void DeltaFrame_IsOnlyTheSlice_AndAudAndInbandParameterSetsAreDropped()
    {
        byte[] aud = [0x09, 0xF0];
        byte[] slice = [0x41, 0x9A, 0x00, 0x20];
        byte[] annexB = H264Tools.AvccToAnnexB(Avcc(aud, Sps, Pps, slice), 4, isKey: false, Sps, Pps);
        Assert.Equal([0, 0, 0, 1, .. slice], annexB);
    }

    [Fact]
    public void AddAud_PutsDelimiterFirst()
    {
        byte[] idr = [0x65, 0x88];
        byte[] annexB = H264Tools.AvccToAnnexB(Avcc(idr), 4, isKey: true, Sps, Pps, addAud: true);
        Assert.Equal([0, 0, 0, 1, 0x09, 0xF0, 0, 0, 0, 1, .. Sps, 0, 0, 0, 1, .. Pps, 0, 0, 0, 1, .. idr], annexB);
    }

    [Fact]
    public void TwoByteNalLengths_AreSupported()
    {
        byte[] slice = [0x41, 0x01, 0x02];
        byte[] frame = [0x00, 0x03, .. slice];
        Assert.Equal([0, 0, 0, 1, .. slice], H264Tools.AvccToAnnexB(frame, 2, false, Sps, Pps));
    }

    [Fact]
    public void BadNalLength_Throws() =>
        Assert.Throws<InvalidDataException>(() => H264Tools.AvccToAnnexB([0, 0, 0, 9, 0x41], 4, false, Sps, Pps));

    [Fact]
    public void ConfigHex_IsLowercaseAnnexBOfSpsAndPps() =>
        Assert.Equal("00000001674d4015965200000001" + "68ee3880", H264Tools.BuildConfigHex(Sps, Pps));

    [Fact]
    public void FindNal_LocatesSpsInsideAKeyFrame_WithThreeAndFourByteStartCodes()
    {
        byte[] frame = [0, 0, 1, 0x09, 0xF0, 0, 0, 0, 1, .. Sps, 0, 0, 0, 1, .. Pps, 0, 0, 1, 0x65, 0x11];
        Assert.Equal(Sps, H264Tools.FindNal(frame, H264Tools.NalSps).ToArray());
        Assert.Equal(Pps, H264Tools.FindNal(frame, H264Tools.NalPps).ToArray());
        Assert.Equal([0x65, 0x11], H264Tools.FindNal(frame, H264Tools.NalIdr).ToArray());
        Assert.True(H264Tools.FindNal(frame, H264Tools.NalSei).IsEmpty);
    }
}

public class FlvReaderTests
{
    private static byte[] Tag(byte type, uint timestampMs, byte[] body)
    {
        byte[] head =
        [
            type,
            (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length,
            (byte)(timestampMs >> 16), (byte)(timestampMs >> 8), (byte)timestampMs, (byte)(timestampMs >> 24),
            0, 0, 0,
        ];
        int size = head.Length + body.Length;
        return [.. head, .. body, (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size];
    }

    private static byte[] Sample()
    {
        byte[] header = [(byte)'F', (byte)'L', (byte)'V', 1, 0x01, 0, 0, 0, 9, 0, 0, 0, 0];
        byte[] script = Tag(18, 0, [0x02, 0x00, 0x0A, 0x6F, 0x6E]);
        byte[] seq = Tag(9, 0, [0x17, 0x00, 0, 0, 0, 0x01, 0x4D, 0x40]);
        byte[] key = Tag(9, 0, [0x17, 0x01, 0, 0, 0, 0xAA, 0xBB]);
        byte[] inter = Tag(9, 0x01000021, [0x27, 0x01, 0, 0, 0x10, 0xCC]);
        byte[] nonAvc = Tag(9, 50, [0x22, 0x01, 0, 0, 0, 0xDD]);
        byte[] end = Tag(9, 66, [0x17, 0x02, 0, 0, 0]);
        return [.. header, .. script, .. seq, .. key, .. inter, .. nonAvc, .. end];
    }

    [Fact]
    public async Task ReadsSequenceHeaderKeyAndInterFrames_SkippingEverythingElse()
    {
        var tags = new List<FlvVideoTag>();
        await foreach (FlvVideoTag t in FlvReader.ReadAsync(new MemoryStream(Sample()))) tags.Add(t);

        Assert.Equal(3, tags.Count);
        Assert.True(tags[0].IsSeqHeader);
        Assert.Equal([0x01, 0x4D, 0x40], tags[0].Data);

        Assert.False(tags[1].IsSeqHeader);
        Assert.True(tags[1].IsKey);
        Assert.Equal([0xAA, 0xBB], tags[1].Data);

        Assert.False(tags[2].IsKey);
        Assert.Equal(0x01000021u + 0x10, tags[2].PtsMs); // extended timestamp byte + composition time
        Assert.Equal([0xCC], tags[2].Data);
    }

    [Fact]
    public async Task TruncatedStream_EndsWithoutThrowing()
    {
        byte[] sample = Sample();
        var tags = new List<FlvVideoTag>();
        await foreach (FlvVideoTag t in FlvReader.ReadAsync(new MemoryStream(sample, 0, sample.Length - 30))) tags.Add(t);
        Assert.InRange(tags.Count, 1, 3);
    }

    [Fact]
    public async Task NonFlvInput_Throws()
    {
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (FlvVideoTag _ in FlvReader.ReadAsync(new MemoryStream(new byte[32]))) { }
        });
    }
}

public class AdtsReaderTests
{
    private static byte[] Frame(int rawLength, byte fill)
    {
        var f = new byte[7 + rawLength];
        AdtsReader.WriteHeader(f, rawLength, AdtsReader.SampleRateIndex48000, 2);
        f.AsSpan(7).Fill(fill);
        return f;
    }

    [Fact]
    public async Task SplitsFramesByHeaderLength_AndResyncsAfterGarbage()
    {
        byte[] a = Frame(100, 0x11), b = Frame(3, 0x22), c = Frame(300, 0x33);
        byte[] stream = [0x00, 0x12, 0xFF, 0x00, .. a, .. b, .. c, 0xFF, 0xF1, 0x4C]; // trailing partial header
        var frames = new List<byte[]>();
        await foreach (byte[] f in AdtsReader.ReadFramesAsync(new MemoryStream(stream))) frames.Add(f);

        Assert.Equal(3, frames.Count);
        Assert.Equal(a, frames[0]);
        Assert.Equal(b, frames[1]);
        Assert.Equal(c, frames[2]);
    }

    [Fact]
    public void Header_Describes48kStereoLc_AndIdBitCanBeSet()
    {
        byte[] f = Frame(10, 0);
        Assert.True(AdtsReader.IsSync(f));
        Assert.Equal(7, AdtsReader.HeaderLength(f));
        Assert.Equal(0xF1, f[1]);                         // MPEG-4, layer 0, no CRC
        Assert.Equal(1, f[2] >> 6);                       // profile: AAC-LC
        Assert.Equal(3, (f[2] >> 2) & 0xF);               // 48000 Hz
        Assert.Equal(2, (f[2] & 1) << 2 | f[3] >> 6);     // stereo
        Assert.Equal(17, (f[3] & 3) << 11 | f[4] << 3 | f[5] >> 5);

        AdtsReader.SetMpeg2Id(f);
        Assert.Equal(0xF9, f[1]);
        Assert.True(AdtsReader.IsSync(f));
    }

    [Fact]
    public void HeaderLength_Is9WhenCrcPresent() => Assert.Equal(9, AdtsReader.HeaderLength([0xFF, 0xF0, 0, 0, 0, 0, 0]));
}
