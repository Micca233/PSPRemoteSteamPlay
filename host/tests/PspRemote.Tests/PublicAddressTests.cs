using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PspRemote.Host;

namespace PspRemote.Tests;

public sealed class PublicAddressTests
{
    [Theory]
    [InlineData("8.8.8.8", AddressKind.Public)]
    [InlineData("223.5.5.5", AddressKind.Public)]
    [InlineData("10.1.2.3", AddressKind.Private)]
    [InlineData("172.16.0.1", AddressKind.Private)]
    [InlineData("172.31.255.255", AddressKind.Private)]
    [InlineData("172.32.0.1", AddressKind.Public)]
    [InlineData("192.168.1.10", AddressKind.Private)]
    [InlineData("100.64.0.1", AddressKind.Shared)]
    [InlineData("100.101.102.103", AddressKind.Shared)] // a Tailscale address
    [InlineData("100.127.255.255", AddressKind.Shared)]
    [InlineData("100.128.0.1", AddressKind.Public)]
    [InlineData("169.254.3.4", AddressKind.LinkLocal)]
    [InlineData("127.0.0.1", AddressKind.Loopback)]
    [InlineData("0.0.0.0", AddressKind.Reserved)]
    [InlineData("198.18.0.5", AddressKind.Reserved)] // proxies' fake IPs
    [InlineData("203.0.113.7", AddressKind.Reserved)]
    [InlineData("239.255.255.250", AddressKind.Reserved)]
    public void AddressesAreClassified(string address, object kind) => Assert.Equal(kind, PublicAddressProbe.Classify(IPAddress.Parse(address)));

    [Fact]
    public void IPv6IsNotAnIPv4Kind() => Assert.Equal(AddressKind.Reserved, PublicAddressProbe.Classify(IPAddress.Parse("2001:db8::1")));

    [Theory]
    [InlineData("1.2.3.4\n", "1.2.3.4")]
    [InlineData("  58.32.1.200\r\n", "58.32.1.200")]
    [InlineData("255.255.255.255", "255.255.255.255")]
    [InlineData("1.2.3", null)]
    [InlineData("1.2.3.4.5", null)]
    [InlineData("1.2.3.256", null)]
    [InlineData("01.2.3.4", null)]
    [InlineData("1.2.3.-4", null)]
    [InlineData("1.2.3.4 extra", null)]
    [InlineData("2001:db8::1", null)]
    [InlineData("<html>1.2.3.4</html>", null)]
    [InlineData("", null)]
    public void EchoAnswersAreParsedStrictly(string text, string? expected)
    {
        bool ok = PublicAddressProbe.TryParseIPv4(text, out IPAddress? address);
        Assert.Equal(expected is not null, ok);
        Assert.Equal(expected, address?.ToString());
    }

    [Fact]
    public void NoOutsideAddressMeansOffline() =>
        Assert.Equal(PublicVerdict.Offline, PublicAddressProbe.Judge([Ip("192.168.1.5")], null, Ip("58.32.1.2")));

    [Fact]
    public void AnInterfaceWithTheOutsideAddressMeansThePcIsPublic() =>
        Assert.Equal(PublicVerdict.PcIsPublic, PublicAddressProbe.Judge([Ip("192.168.1.5"), Ip("58.32.1.2")], Ip("58.32.1.2"), null));

    [Fact]
    public void ARouterWithThePublicOutsideAddressMeansTheRouterIsPublic() =>
        Assert.Equal(PublicVerdict.RouterIsPublic, PublicAddressProbe.Judge([Ip("192.168.1.5")], Ip("58.32.1.2"), Ip("58.32.1.2")));

    [Theory]
    [InlineData("100.70.1.2")] // carrier-grade NAT
    [InlineData("10.20.30.40")] // carrier NAT with a private range
    [InlineData("58.32.9.9")] // public, but not what the internet sees
    public void ARouterWanAddressThatIsNotTheOutsideOneMeansCarrierNat(string routerWan) =>
        Assert.Equal(PublicVerdict.BehindCgnat, PublicAddressProbe.Judge([Ip("192.168.1.5")], Ip("58.32.1.2"), Ip(routerWan)));

    [Fact]
    public void NoRouterAnswerMeansUnknown() =>
        Assert.Equal(PublicVerdict.Unknown, PublicAddressProbe.Judge([Ip("192.168.1.5")], Ip("58.32.1.2"), null));

    [Fact]
    public void TheReportExplainsWhereTheRouterForwardsTo()
    {
        var router = new UpnpGateway(new Uri("http://192.168.1.1:5000/ctl/IPConn"), "urn:schemas-upnp-org:service:WANIPConnection:1", Ip("192.168.1.5"), Ip("58.32.1.2"));
        var report = new PublicAddressReport([new LocalAddress(Ip("192.168.1.5"), AddressKind.Private, true)], Ip("58.32.1.2"), router, PublicVerdict.RouterIsPublic);

        Assert.True(report.Usable);
        Assert.Equal(Ip("192.168.1.5"), report.LanAddress);
        Assert.Contains("58.32.1.2", report.Summary());
        Assert.Contains("192.168.1.5", report.Explanation());
    }

    // ---------------------------------------------------------------- UPnP

    [Fact]
    public void SsdpAnswersGiveTheDescriptionLocation()
    {
        const string answer = "HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=120\r\nST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n" +
                              "USN: uuid:abc::urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\nEXT:\r\nSERVER: Linux UPnP/1.1 MiniUPnPd/2.2\r\n" +
                              "location: http://192.168.1.1:5000/rootDesc.xml\r\n\r\n";
        Assert.Equal(new Uri("http://192.168.1.1:5000/rootDesc.xml"), Upnp.ParseSearchResponse(answer));
    }

    [Theory]
    [InlineData("NOTIFY * HTTP/1.1\r\nLOCATION: http://192.168.1.1/desc.xml\r\n\r\n")] // an announcement, not an answer
    [InlineData("HTTP/1.1 404 Not Found\r\nLOCATION: http://192.168.1.1/desc.xml\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nLOCATION: https://192.168.1.1/desc.xml\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nST: upnp:rootdevice\r\n\r\n")]
    [InlineData("")]
    public void OtherSsdpTrafficIsIgnored(string text) => Assert.Null(Upnp.ParseSearchResponse(text));

    [Fact]
    public void TheDescriptionGivesTheWanServiceWithAnAbsoluteControlUrl()
    {
        const string xml = """
            <?xml version="1.0"?>
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:1</deviceType>
                <serviceList>
                  <service><serviceType>urn:schemas-upnp-org:service:Layer3Forwarding:1</serviceType><controlURL>/ctl/L3F</controlURL></service>
                </serviceList>
                <deviceList><device><deviceList><device>
                  <deviceType>urn:schemas-upnp-org:device:WANConnectionDevice:1</deviceType>
                  <serviceList>
                    <service><serviceType>urn:schemas-upnp-org:service:WANPPPConnection:1</serviceType><controlURL>/ctl/PPPConn</controlURL></service>
                    <service><serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType><controlURL>ctl/IPConn</controlURL></service>
                  </serviceList>
                </device></deviceList></device></deviceList>
              </device>
            </root>
            """;

        var services = Upnp.ParseDescription(xml, new Uri("http://192.168.1.1:5000/rootDesc.xml"));

        Assert.Equal(
            [
                (new Uri("http://192.168.1.1:5000/ctl/IPConn"), "urn:schemas-upnp-org:service:WANIPConnection:1"),
                (new Uri("http://192.168.1.1:5000/ctl/PPPConn"), "urn:schemas-upnp-org:service:WANPPPConnection:1"),
            ], services);
    }

    [Fact]
    public void UrlBaseOverridesTheDescriptionLocation()
    {
        const string xml = """
            <root xmlns="urn:schemas-upnp-org:device-1-0"><URLBase>http://192.168.0.1:1780/</URLBase><device><serviceList>
            <service><serviceType>urn:schemas-upnp-org:service:WANIPConnection:2</serviceType><controlURL>/upnp/control/WANIPConn1</controlURL></service>
            </serviceList></device></root>
            """;
        Assert.Equal(new Uri("http://192.168.0.1:1780/upnp/control/WANIPConn1"),
            Upnp.ParseDescription(xml, new Uri("http://192.168.0.1:49152/desc.xml")).Single().ControlUrl);
    }

    [Fact]
    public void ADescriptionWithoutWanServiceGivesNothingAndBrokenXmlIsReported()
    {
        Assert.Empty(Upnp.ParseDescription("<root><device><deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType></device></root>",
            new Uri("http://192.168.1.20/desc.xml")));
        Assert.Throws<XmlException>(() => Upnp.ParseDescription("<root>", new Uri("http://192.168.1.1/")));
    }

    [Theory]
    [InlineData("58.32.1.2", "58.32.1.2")]
    [InlineData("100.70.1.2", "100.70.1.2")]
    [InlineData("0.0.0.0", null)] // WAN not connected
    [InlineData("", null)]
    public void TheExternalAddressAnswerIsParsed(string value, string? expected)
    {
        string xml = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>" +
                     "<u:GetExternalIPAddressResponse xmlns:u=\"urn:schemas-upnp-org:service:WANIPConnection:1\">" +
                     $"<NewExternalIPAddress>{value}</NewExternalIPAddress></u:GetExternalIPAddressResponse></s:Body></s:Envelope>";
        Assert.Equal(expected, Upnp.ParseExternalAddress(xml)?.ToString());
    }

    [Fact]
    public void SoapFaultsAreParsed()
    {
        const string fault = """
            <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring>
            <detail><UPnPError xmlns="urn:schemas-upnp-org:control-1-0"><errorCode>718</errorCode><errorDescription>ConflictInMappingEntry</errorDescription></UPnPError></detail>
            </s:Fault></s:Body></s:Envelope>
            """;
        Assert.Equal("718 ConflictInMappingEntry", Upnp.ParseFault(fault));
        Assert.Null(Upnp.ParseFault("not xml"));
        Assert.Null(Upnp.ParseExternalAddress("not xml"));
    }

    [Fact]
    public void AddPortMappingRequestsAPermanentTcpMappingToThisPc()
    {
        string envelope = Upnp.SoapEnvelope("urn:schemas-upnp-org:service:WANIPConnection:1", "AddPortMapping",
            Upnp.AddPortMappingArguments(19295, Ip("192.168.1.5"), 19296));

        XElement action = XDocument.Parse(envelope).Descendants().Single(e => e.Name.LocalName == "AddPortMapping");
        Assert.Equal("urn:schemas-upnp-org:service:WANIPConnection:1", action.Name.NamespaceName);
        Assert.Equal(
            ["NewRemoteHost=", "NewExternalPort=19295", "NewProtocol=TCP", "NewInternalPort=19296", "NewInternalClient=192.168.1.5",
             "NewEnabled=1", "NewPortMappingDescription=PSPRemoteSteamPlay", "NewLeaseDuration=0"],
            action.Elements().Select(e => $"{e.Name.LocalName}={e.Value}"));
        Assert.Equal(["NewRemoteHost=", "NewExternalPort=19295", "NewProtocol=TCP"],
            Upnp.DeletePortMappingArguments(19295).Select(a => $"{a.Name}={a.Value}"));
    }

    [Fact]
    public void SearchRequestsAskForTheGatewayServices()
    {
        string request = Encoding.ASCII.GetString(Upnp.SearchRequest(Upnp.SearchTargets[0]));
        Assert.StartsWith("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\n", request);
        Assert.Contains("ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n", request);
        Assert.EndsWith("\r\n\r\n", request);
        Assert.Contains("urn:schemas-upnp-org:service:WANPPPConnection:1", Upnp.SearchTargets);
    }

    private static IPAddress Ip(string text) => IPAddress.Parse(text);
}
