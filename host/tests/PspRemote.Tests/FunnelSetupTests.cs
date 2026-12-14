using System.Text;
using PspRemote.Host;

namespace PspRemote.Tests;

public sealed class TailscaleFunnelTests
{
    private const string Name = "mypc-01.tail1234.ts.net";

    [Fact]
    public void StatusGivesTheNameAndWhetherFunnelIsAllowed()
    {
        // Shape of `tailscale status --json` (1.104), trimmed.
        const string json = """
            {"Version":"1.104.6","BackendState":"Running","Self":{"DNSName":"MyPC-01.tail1234.ts.net.",
             "Capabilities":["https","funnel"],"CapMap":{"funnel":null,"https":null}},"CertDomains":["mypc-01.tail1234.ts.net"]}
            """;
        TailscaleStatus s = TailscaleFunnel.ParseStatus(json);
        Assert.Equal(new TailscaleStatus(true, Name, true, "Running"), s);
    }

    [Fact]
    public void StatusWhenLoggedOut()
    {
        TailscaleStatus s = TailscaleFunnel.ParseStatus("""{"BackendState":"NeedsLogin","Self":{"DNSName":""}}""");
        Assert.False(s.Running);
        Assert.Null(s.DnsName);
        Assert.False(s.FunnelAllowed);
    }

    // Shape of `tailscale funnel status --json` (ipn.ServeConfig); NAME stands for this PC's name.
    public static TheoryData<string, string> Funnels => new()
    {
        { "{}", "Off" },
        { """{"TCP":{"443":{"TCPForward":"127.0.0.1:19294","TerminateTLS":"NAME"}},"AllowFunnel":{"NAME:443":true}}""", "Ours" },
        { """{"TCP":{"443":{"TCPForward":"127.0.0.1:19294","TerminateTLS":"NAME"}}}""", "Off" },
        { """{"TCP":{"443":{"TCPForward":"127.0.0.1:22","TerminateTLS":"NAME"}},"AllowFunnel":{"NAME:443":true}}""", "OtherUse" },
        { """{"TCP":{"443":{"HTTPS":true}},"Web":{"NAME:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:3000"}}}}}""", "OtherUse" },
        { """{"TCP":{"8443":{"HTTPS":true}},"Web":{"NAME:8443":{}},"AllowFunnel":{"NAME:8443":true}}""", "Off" },
    };

    [Theory]
    [MemberData(nameof(Funnels))]
    public void FunnelStateOfPort443(string json, string expected) =>
        Assert.Equal(expected, TailscaleFunnel.ParseFunnel(json.Replace("NAME", Name), Name, out _).ToString());

    [Theory]
    [InlineData("To enable, visit:", null)]
    [InlineData("    https://login.tailscale.com/f/funnel?node=nXyz123CNTRL", "https://login.tailscale.com/f/funnel?node=nXyz123CNTRL")]
    [InlineData("see https://tailscale.com/kb/1223/funnel. Then https://login.tailscale.com/f/https?node=n1.", "https://login.tailscale.com/f/https?node=n1")]
    [InlineData("Available on the internet: https://" + Name, null)]
    public void ApprovalLinks(string line, string? expected) =>
        Assert.Equal(expected, TailscaleFunnel.FindApprovalUrl(line)?.AbsoluteUri);
}

public sealed class PspStorageTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "psprsp-psp-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Main => Path.Combine(_root, "SEPLUGINS", "PLUGINS.TXT");
    private string ArkFile => Path.Combine(_root, "PSP", "SAVEDATA", "ARK_01234", "PLUGINS.TXT");

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, Encoding.Latin1);
    }

    [Fact]
    public void CreatesThePluginsFile()
    {
        PluginLineResult r = PspStorage.EnsurePluginLine(_root, PspDevice.Ef0);
        Assert.Equal(PluginLineChange.Added, r.Change);
        Assert.Equal("vsh, ef0:/seplugins/premo_direct/premo_direct.prx, on\r\n", File.ReadAllText(Main));
    }

    [Fact]
    public void AddsTheMemoryStickLine()
    {
        PluginLineResult r = PspStorage.EnsurePluginLine(_root, PspDevice.Ms0);
        Assert.Equal(PluginLineChange.Added, r.Change);
        Assert.Equal("vsh, ms0:/seplugins/premo_direct/premo_direct.prx, on", r.Line);
        Assert.Equal(r.Line + "\r\n", File.ReadAllText(Main));
    }

    [Fact]
    public void AppendsAfterTheUsersLinesAndKeepsTheirBytes()
    {
        // No final newline, LF endings and a non-ASCII path must survive unchanged.
        byte[] original = [.. "game, ms0:/seplugins/cwcheat/cwcheat.prx, on\nvsh, ms0:/seplugins/"u8, 0xE4, 0xB8, 0xAD, .. ".prx, 1"u8];
        Directory.CreateDirectory(Path.GetDirectoryName(Main)!);
        File.WriteAllBytes(Main, original);

        Assert.Equal(PluginLineChange.Added, PspStorage.EnsurePluginLine(_root, PspDevice.Ms0).Change);

        byte[] expected = [.. original, (byte)'\n', .. Encoding.ASCII.GetBytes(PspStorage.PluginLine(PspDevice.Ms0) + "\n")];
        Assert.Equal(expected, File.ReadAllBytes(Main));
        Assert.Equal(original, File.ReadAllBytes(Main + ".bak"));
    }

    [Fact]
    public void LeavesAnEnabledLineAlone()
    {
        string text = "VSH, EF0:/SEPLUGINS/PREMO_DIRECT/premo_direct.prx, enabled\r\n";
        Write(Main, text);
        Assert.Equal(PluginLineChange.AlreadyEnabled, PspStorage.EnsurePluginLine(_root, PspDevice.Ef0).Change);
        Assert.Equal(text, File.ReadAllText(Main));
        Assert.False(File.Exists(Main + ".bak"));
    }

    [Fact]
    public void SwitchesOnADisabledLineInPlace()
    {
        Write(Main, "game, ms0:/a.prx, on\r\nvsh, ef0:/seplugins/premo_direct/premo_direct.prx, off\r\nvsh, ms0:/b.prx, on\r\n");
        Assert.Equal(PluginLineChange.Enabled, PspStorage.EnsurePluginLine(_root, PspDevice.Ef0).Change);
        Assert.Equal($"game, ms0:/a.prx, on\r\n{PspStorage.PluginLine(PspDevice.Ef0)}\r\nvsh, ms0:/b.prx, on\r\n", File.ReadAllText(Main));
    }

    [Fact]
    public void SwitchesALineForTheOtherDeviceInPlace()
    {
        string original = "game, ms0:/a.prx, on\nvsh, ef0:/seplugins/premo_direct/premo_direct.prx, on\nvsh, ms0:/b.prx, on\n";
        Write(Main, original);
        PluginLineResult r = PspStorage.EnsurePluginLine(_root, PspDevice.Ms0);
        Assert.Equal(PluginLineChange.Enabled, r.Change);
        Assert.Equal("game, ms0:/a.prx, on\nvsh, ms0:/seplugins/premo_direct/premo_direct.prx, on\nvsh, ms0:/b.prx, on\n", File.ReadAllText(Main));
        Assert.Equal(original, File.ReadAllText(Main + ".bak"));
    }

    [Fact]
    public void ALineInArksOwnCopyCounts()
    {
        Write(ArkFile, "vsh, ef0:/seplugins/premo_direct/premo_direct.prx, on\n");
        PluginLineResult r = PspStorage.EnsurePluginLine(_root, PspDevice.Ef0);
        Assert.Equal(PluginLineChange.AlreadyEnabled, r.Change);
        Assert.Equal(ArkFile, r.File);
        Assert.False(File.Exists(Main), "a second line would make ARK load the plugin twice");
    }

    [Fact]
    public void TheDriveThatHadThePluginComesFirst()
    {
        var plain = new PspDrive(@"E:\", "", 32_000_000_000, false, false, PspDevice.Ms0);
        var ark = new PspDrive(@"F:\", "", 16_000_000_000, false, true, PspDevice.Ms0);
        var plugin = new PspDrive(@"G:\", "", 16_000_000_000, true, true, PspDevice.Ef0);
        Assert.Equal([plugin, ark, plain], PspStorage.Rank([plain, plugin, ark]));
    }

    [Theory]
    [InlineData("vsh, ef0:/seplugins/a.prx, on\r\ngame, ef0:/seplugins/b.prx, on\r\n", "", "ef0")]
    [InlineData("vsh, ms0:/seplugins/a.prx, on\ngame, ms0:/seplugins/b.prx, 1\n", "", "ms0")]
    [InlineData("vsh, ms0:/seplugins/a.prx, on\n", "game, ef0:/seplugins/b.prx, on\nvsh, ef0:/seplugins/c.prx, on\n", "ef0")]
    [InlineData("vsh, ef0:/seplugins/a.prx, on\nvsh, ef0:/seplugins/b.prx, on\nvsh, MS0:/SEPLUGINS/PREMO_DIRECT/premo_direct.prx, off\n", "", "ms0")]
    [InlineData("game, ms0:/a.prx, on\n", "vsh, ef0:/seplugins/premo_direct/premo_direct.prx, on\n", "ef0")]
    [InlineData("", "", "ms0")]
    [InlineData("# vsh, ef0:/seplugins/a.prx, on\n", "", "ms0")]
    public void GuessesTheDeviceFromThePluginPaths(string seplugins, string ark, string expected) =>
        Assert.Equal(expected, PspStorage.Name(PspStorage.GuessDevice([seplugins, ark])));

    [Fact]
    public void ProbeReadsBothPluginsFiles()
    {
        Write(ArkFile, "vsh, ef0:/seplugins/x.prx, on\n");
        Assert.Equal(PspDevice.Ef0, PspStorage.Probe(_root, "", 0).GuessedDevice);
        Assert.Equal(PspDevice.Ms0, PspStorage.Probe(Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName, "", 0).GuessedDevice);
    }
}
