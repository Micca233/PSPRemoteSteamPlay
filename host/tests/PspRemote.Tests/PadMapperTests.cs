using System.Diagnostics;
using PspRemote.Host;
using PspRemote.Premo;

namespace PspRemote.Tests;

public class PadMapperTests
{
    private static PadSnapshot Pad(PadButtons buttons = PadButtons.None, byte lx = 128, byte ly = 128, byte rx = 128, byte ry = 128, bool home = false) =>
        new(buttons, home, false, false, lx, ly, rx, ry, 0, 0);

    private static readonly PadConfig Defaults = new();

    [Theory]
    [InlineData(PadButtons.Cross, PadTarget.Circle)]   // ○ confirms, as on the PSP itself
    [InlineData(PadButtons.Circle, PadTarget.Cross)]
    [InlineData(PadButtons.Square, PadTarget.Square)]
    [InlineData(PadButtons.Triangle, PadTarget.Triangle)]
    [InlineData(PadButtons.L1, PadTarget.L1)]
    [InlineData(PadButtons.R1, PadTarget.R1)]
    [InlineData(PadButtons.L3, PadTarget.L3)]
    [InlineData(PadButtons.R3, PadTarget.R3)]
    [InlineData(PadButtons.Start, PadTarget.Options)]
    [InlineData(PadButtons.Up, PadTarget.Up)]
    public void DefaultMap_SendsTheSameButtonOnADualShock4_ExceptThatCrossAndCircleAreExchanged(PadButtons psp, PadTarget expected)
    {
        GamepadReport r = new PadMapper().Map(Pad(psp), Defaults, shiftLayer: true, nowMs: 0);
        Assert.Equal(Enum.Parse<VirtualButtons>(expected.ToString()), r.Buttons);
        Assert.Equal((0, 0), (r.LeftTrigger, r.RightTrigger));
    }

    [Fact]
    public void PspSynthesizedTriggers_SetButtonAndFullTrigger()
    {
        GamepadReport r = new PadMapper().Map(Pad(PadButtons.L2 | PadButtons.R2), Defaults, true, 0);
        Assert.Equal(VirtualButtons.L2 | VirtualButtons.R2, r.Buttons);
        Assert.Equal((255, 255), (r.LeftTrigger, r.RightTrigger));
    }

    [Fact]
    public void HomeButton_IsPs()
    {
        Assert.Equal(VirtualButtons.PS, new PadMapper().Map(Pad(home: true), Defaults, true, 0).Buttons);
    }

    [Fact]
    public void Sticks_PassThroughInPspConvention()
    {
        GamepadReport r = new PadMapper().Map(Pad(lx: 10, ly: 250, rx: 40, ry: 50), Defaults, true, 0);
        Assert.Equal((10, 250, 40, 50), (r.LX, r.LY, r.RX, r.RY));
    }

    [Fact]
    public void ShiftLayer_HoldingSelect_UsesShiftMapAndMovesTheNubToTheRightStick()
    {
        var mapper = new PadMapper();
        GamepadReport r = mapper.Map(Pad(PadButtons.Select | PadButtons.L1 | PadButtons.Start | PadButtons.Square, lx: 0, ly: 255), Defaults, true, 0);

        Assert.Equal(VirtualButtons.L2 | VirtualButtons.PS | VirtualButtons.Square, r.Buttons); // Square has no shift entry
        Assert.Equal(255, r.LeftTrigger);
        Assert.Equal((128, 128, 0, 255), (r.LX, r.LY, r.RX, r.RY));
        Assert.DoesNotContain("Share", r.Buttons.ToString());
    }

    [Fact]
    public void SelectTap_SendsSelectMappingForAShortPulse()
    {
        var mapper = new PadMapper();
        Assert.Equal(VirtualButtons.None, mapper.Map(Pad(PadButtons.Select), Defaults, true, 1000).Buttons);

        GamepadReport released = mapper.Map(Pad(), Defaults, true, 1200);
        Assert.Equal(VirtualButtons.Share, released.Buttons);
        Assert.True(mapper.TapPulseActive(1250));
        Assert.Equal(1200 + PadMapper.TapPulseMs, mapper.TapPulseEnd);

        Assert.Equal(VirtualButtons.None, mapper.Map(Pad(), Defaults, true, 1200 + PadMapper.TapPulseMs).Buttons);
    }

    [Fact]
    public void SelectHeldTooLongOrUsedForACombo_SendsNoTap()
    {
        var mapper = new PadMapper();
        mapper.Map(Pad(PadButtons.Select), Defaults, true, 0);
        Assert.Equal(VirtualButtons.None, mapper.Map(Pad(), Defaults, true, PadMapper.TapMaxMs + 1).Buttons);

        mapper.Map(Pad(PadButtons.Select), Defaults, true, 5000);
        mapper.Map(Pad(PadButtons.Select, lx: 255), Defaults, true, 5050); // nub used as right stick
        Assert.Equal(VirtualButtons.None, mapper.Map(Pad(), Defaults, true, 5100).Buttons);
    }

    [Fact]
    public void WithoutShiftLayer_SelectIsHeldDirectly()
    {
        var mapper = new PadMapper();
        GamepadReport r = mapper.Map(Pad(PadButtons.Select | PadButtons.L1, lx: 0), Defaults, shiftLayer: false, 0);
        Assert.Equal(VirtualButtons.Share | VirtualButtons.L1, r.Buttons);
        Assert.Equal(0, r.LX);
    }

    [Fact]
    public void CustomMap_IsApplied_AndNoneSendsNothing()
    {
        var config = new PadConfig();
        config.Map[PspInput.Cross] = PadTarget.Circle;
        config.Map[PspInput.Circle] = PadTarget.None;
        config.ShiftMap[PspInput.Triangle] = PadTarget.Touchpad;
        var mapper = new PadMapper();

        Assert.Equal(VirtualButtons.Circle, mapper.Map(Pad(PadButtons.Cross | PadButtons.Circle), config, true, 0).Buttons);
        Assert.Equal(VirtualButtons.Touchpad, mapper.Map(Pad(PadButtons.Select | PadButtons.Triangle), config, true, 10).Buttons);
    }

    [Fact]
    public void Normalize_FillsMissingInputsAndDropsSelectFromTheShiftMap()
    {
        var config = new PadConfig
        {
            Map = new() { [PspInput.Cross] = PadTarget.Square },
            ShiftMap = new() { [PspInput.Select] = PadTarget.PS },
        };
        config.Normalize();

        Assert.Equal(PadTarget.Square, config.Map[PspInput.Cross]);
        Assert.Equal(PadTarget.Options, config.Map[PspInput.Start]);
        Assert.Equal(Enum.GetValues<PspInput>().Length, config.Map.Count);
        Assert.Empty(config.ShiftMap);
    }

    [Fact]
    public void ConfigFromBeforeTheExchange_GetsCrossAndCircleExchangedOnce()
    {
        // What every config.json up to v0.2.3 contains: ✕ and ○ send themselves, no map version.
        var old = new PadConfig { Map = new() { [PspInput.Cross] = PadTarget.Cross, [PspInput.Circle] = PadTarget.Circle } };
        old.Normalize();
        Assert.True(old.CircleConfirms);

        // The user turns it off in the tray; loading the file again must not turn it back on.
        old.SwapCrossAndCircle();
        old.Normalize();
        Assert.False(old.CircleConfirms);
        Assert.Equal(PadTarget.Cross, old.Map[PspInput.Cross]);
    }

    [Fact]
    public void ConfigFromBeforeTheExchange_WithTheUsersOwnChoiceForCross_IsLeftAlone()
    {
        var old = new PadConfig { Map = new() { [PspInput.Cross] = PadTarget.Square, [PspInput.Circle] = PadTarget.Circle } };
        old.Normalize();
        Assert.Equal(PadTarget.Square, old.Map[PspInput.Cross]);
        Assert.Equal(PadTarget.Circle, old.Map[PspInput.Circle]);
    }
}

public class HostConfigTests
{
    [Fact]
    public void OlderConfigWithoutNewSections_LoadsWithDefaults_AndPadSectionRoundTrips()
    {
        string dir = Path.Combine(Path.GetTempPath(), "psprsp-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // v0.1.2 wrote "display" with scaleOnConnect and width/height 0 (automatic).
            File.WriteAllText(Path.Combine(dir, "config.json"), """
                { "nickname": "Steam-OLD", "hostMac": "020000000001", "pkey": "00112233445566778899AABBCCDDEEFF",
                  "keyType": 1, "maxBitrateKbps": 512, "shiftLayer": true, "compat": { "audioAdts": false, "videoAud": false },
                  "display": { "scaleOnConnect": true, "width": 0, "height": 0 } }
                """);
            HostConfig config = HostConfig.Load(dir);
            Assert.True(config.LowLatency);
            Assert.Equal(HostConfig.LowLatencyAudioLeadMs, config.ToPremoOptions().AudioLeadMs);
            Assert.True(config.Display.Virtual);
            Assert.Equal((960, 544), (config.Display.Width, config.Display.Height));
            Assert.False(config.Display.MakePrimary);
            Assert.Equal(PadType.DualShock4, config.Pad.Type);
            Assert.Equal(PadTarget.Share, config.Pad.Map[PspInput.Select]);

            config.Pad.Type = PadType.Xbox360;
            config.Pad.Map[PspInput.Cross] = PadTarget.Touchpad;
            config.LowLatency = false;
            config.Save();
            string json = File.ReadAllText(config.FilePath);
            Assert.Contains("\"Xbox360\"", json);
            Assert.Contains("\"Cross\": \"Touchpad\"", json);

            HostConfig again = HostConfig.Load(dir);
            Assert.Equal(PadType.Xbox360, again.Pad.Type);
            Assert.Equal(PadTarget.Touchpad, again.Pad.Map[PspInput.Cross]);
            Assert.Equal(0, again.ToPremoOptions().AudioLeadMs);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public class AacEncoderPipelineTests
{
    [Theory]
    [InlineData(64000, 96000)]
    [InlineData(128000, 128000)]
    [InlineData(144000, 128000)]
    [InlineData(500000, 192000)]
    public void WindowsEncoderBitrate_IsTheLargestSupportedNotAboveTheRequest(int requested, int expected) =>
        Assert.Equal(expected, MfAacEncoder.ChooseBitrateBps(requested));

    [Fact]
    public async Task InProcessEncoder_EmitsOneAdtsFramePerBlock_WithContiguousTimestamps()
    {
        const int Blocks = 50;
        static Task Feed(Stream input, CancellationToken ct)
        {
            var pcm = new byte[MfAacEncoder.BlockBytes * Blocks];
            for (int i = 0; i < pcm.Length / 4; i++)
            {
                short v = (short)(8000 * Math.Sin(2 * Math.PI * 440 * i / 48000.0));
                BitConverter.TryWriteBytes(pcm.AsSpan(i * 4), v);
                BitConverter.TryWriteBytes(pcm.AsSpan(i * 4 + 2), v);
            }
            input.Write(pcm);
            return Task.CompletedTask;
        }

        var log = new TestLog();
        var frames = new List<EncodedFrame>();
        await foreach (EncodedFrame frame in AacEncoderPipeline.RunAsync("unused-ffmpeg.exe", new AudioParams(128000), Stopwatch.StartNew(),
            Feed, "audio(test)", log, CancellationToken.None))
        {
            frames.Add(frame);
        }

        Assert.Contains(log.Lines, l => l.Contains("in-process"));
        Assert.InRange(frames.Count, Blocks - 3, Blocks);
        Assert.All(frames, f => Assert.True(AdtsReader.IsSync(f.Data) && f.Data.Length > 7));
        for (int i = 1; i < frames.Count; i++) Assert.Equal(AdtsReader.TicksPerFrame, frames[i].Pts90k - frames[i - 1].Pts90k);
    }
}
