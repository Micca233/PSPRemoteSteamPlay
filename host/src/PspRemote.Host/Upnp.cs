using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>A home router's WAN connection service, found over UPnP.</summary>
/// <param name="LocalAddress">This PC's address on the network the router answered on: the target of port mappings.</param>
/// <param name="ExternalAddress">The router's WAN address as it reports it; null when it did not say.</param>
internal sealed record UpnpGateway(Uri ControlUrl, string ServiceType, IPAddress LocalAddress, IPAddress? ExternalAddress);

internal enum UpnpMapOutcome { Ok, NoRouter, Refused, Failed }

/// <param name="Gateway">The router that was asked; null when none answered.</param>
/// <param name="Detail">Refused: the router's error code and description; Failed: what went wrong.</param>
internal sealed record UpnpMapResult(UpnpMapOutcome Outcome, UpnpGateway? Gateway, string? Detail);

/// <summary>
/// UPnP Internet Gateway Device client (docs/10-self-hosted.md): SSDP search, device description, and the SOAP
/// actions GetExternalIPAddress, AddPortMapping and DeletePortMapping of WANIPConnection / WANPPPConnection.
/// Parsing is separate from the network so it can be tested without a router.
/// </summary>
internal static class Upnp
{
    public const string MappingDescription = HostConfig.AppName;

    public static readonly string[] SearchTargets =
    [
        "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
        "urn:schemas-upnp-org:service:WANIPConnection:1",
        "urn:schemas-upnp-org:service:WANIPConnection:2",
        "urn:schemas-upnp-org:service:WANPPPConnection:1",
    ];

    /// <summary>Service type prefixes that can map ports, in order of preference.</summary>
    private static readonly string[] WanServices = ["urn:schemas-upnp-org:service:WANIPConnection:", "urn:schemas-upnp-org:service:WANPPPConnection:"];
    private static readonly IPEndPoint Multicast = new(IPAddress.Parse("239.255.255.250"), 1900);
    private static readonly TimeSpan SearchTime = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);

    // ---------------------------------------------------------------- parsing

    public static byte[] SearchRequest(string target) => Encoding.ASCII.GetBytes(
        $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {target}\r\n\r\n");

    /// <summary>The LOCATION of an SSDP search answer; null when the text is not a 200 answer with an http:// location.</summary>
    public static Uri? ParseSearchResponse(string response)
    {
        string[] lines = response.Split('\n');
        string status = lines[0].Trim();
        if (!status.StartsWith("HTTP/1.", StringComparison.OrdinalIgnoreCase) || status.Split(' ', StringSplitOptions.RemoveEmptyEntries) is not [_, "200", ..])
            return null;
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].Trim().Equals("LOCATION", StringComparison.OrdinalIgnoreCase)) continue;
            return Uri.TryCreate(line[(colon + 1)..].Trim(), UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttp ? uri : null;
        }
        return null;
    }

    /// <summary>
    /// The WAN connection services of a device description with absolute control URLs (relative to URLBase when
    /// present, else to the description's own location); WANIPConnection before WANPPPConnection.
    /// </summary>
    /// <exception cref="XmlException">Not XML.</exception>
    public static IReadOnlyList<(Uri ControlUrl, string ServiceType)> ParseDescription(string xml, Uri location)
    {
        XDocument document = XDocument.Parse(xml);
        string urlBase = Find(document, "URLBase")?.Value.Trim() ?? "";
        Uri root = Uri.TryCreate(urlBase, UriKind.Absolute, out Uri? declared) && declared.Scheme == Uri.UriSchemeHttp ? declared : location;
        var found = new List<(Uri ControlUrl, string ServiceType, int Rank)>();
        foreach (XElement service in document.Descendants().Where(e => e.Name.LocalName == "service"))
        {
            string type = Child(service, "serviceType");
            int rank = Array.FindIndex(WanServices, prefix => type.StartsWith(prefix, StringComparison.Ordinal));
            string control = Child(service, "controlURL");
            if (rank < 0 || control.Length == 0 || !Uri.TryCreate(root, control, out Uri? url) || url.Scheme != Uri.UriSchemeHttp) continue;
            found.Add((url, type, rank));
        }
        return found.OrderBy(f => f.Rank).Select(f => (f.ControlUrl, f.ServiceType)).ToList();
    }

    /// <summary>NewExternalIPAddress of a GetExternalIPAddress answer; null when missing, not IPv4, or 0.0.0.0 (WAN not connected).</summary>
    public static IPAddress? ParseExternalAddress(string xml)
    {
        string? text = Value(xml, "NewExternalIPAddress");
        return text is not null && PublicAddressProbe.TryParseIPv4(text, out IPAddress? ip) && !ip.Equals(IPAddress.Any) ? ip : null;
    }

    /// <summary>"errorCode errorDescription" of a UPnP SOAP fault; null when the text is not one.</summary>
    public static string? ParseFault(string xml)
    {
        string? code = Value(xml, "errorCode");
        string? description = Value(xml, "errorDescription");
        return code is null && description is null ? null : $"{code} {description}".Trim();
    }

    public static string SoapEnvelope(string serviceType, string action, IEnumerable<(string Name, string Value)> arguments)
    {
        var body = new StringBuilder();
        foreach ((string name, string value) in arguments) body.Append($"<{name}>{SecurityElement.Escape(value)}</{name}>");
        return "<?xml version=\"1.0\"?>\r\n" +
               "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
               $"<s:Body><u:{action} xmlns:u=\"{SecurityElement.Escape(serviceType)}\">{body}</u:{action}></s:Body></s:Envelope>";
    }

    /// <summary>A permanent TCP mapping (lease 0) of <paramref name="externalPort"/> on every remote host.</summary>
    public static (string Name, string Value)[] AddPortMappingArguments(int externalPort, IPAddress internalClient, int internalPort) =>
    [
        ("NewRemoteHost", ""),
        ("NewExternalPort", externalPort.ToString()),
        ("NewProtocol", "TCP"),
        ("NewInternalPort", internalPort.ToString()),
        ("NewInternalClient", internalClient.ToString()),
        ("NewEnabled", "1"),
        ("NewPortMappingDescription", MappingDescription),
        ("NewLeaseDuration", "0"),
    ];

    public static (string Name, string Value)[] DeletePortMappingArguments(int externalPort) =>
        [("NewRemoteHost", ""), ("NewExternalPort", externalPort.ToString()), ("NewProtocol", "TCP")];

    private static XElement? Find(XContainer root, string name) => root.Descendants().FirstOrDefault(e => e.Name.LocalName == name);

    private static string Child(XElement parent, string name) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";

    private static string? Value(string xml, string name)
    {
        try
        {
            return Find(XDocument.Parse(xml), name)?.Value.Trim();
        }
        catch (XmlException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- network

    /// <summary>
    /// Searches for the router from each LAN address at once and returns the first that answers, preferring one that
    /// reports its WAN address; null when none answers within a few seconds. Never throws except on cancellation.
    /// </summary>
    public static async Task<UpnpGateway?> DiscoverAsync(IReadOnlyList<IPAddress> lanAddresses, IPremoLog log, CancellationToken ct)
    {
        if (lanAddresses.Count == 0)
        {
            log.Info("upnp: no network interface with a gateway to search from");
            return null;
        }
        using HttpClient http = PublicAddressProbe.CreateHttpClient();
        UpnpGateway?[] found = await Task.WhenAll(lanAddresses.Select(a => DiscoverFromAsync(a, http, log, ct))).ConfigureAwait(false);
        UpnpGateway? gateway = found.FirstOrDefault(g => g?.ExternalAddress is not null) ?? found.FirstOrDefault(g => g is not null);
        if (gateway is null) log.Info($"upnp: no router answered from {string.Join(", ", lanAddresses)}");
        return gateway;
    }

    /// <summary>Maps <paramref name="externalPort"/> on the router to this PC's <paramref name="internalPort"/>; searches for the router unless given one.</summary>
    public static async Task<UpnpMapResult> AddPortMappingAsync(UpnpGateway? gateway, int externalPort, int internalPort, IPremoLog log, CancellationToken ct)
    {
        gateway ??= await DiscoverAsync(PublicAddressProbe.LanAddresses(log), log, ct).ConfigureAwait(false);
        if (gateway is null) return new UpnpMapResult(UpnpMapOutcome.NoRouter, null, null);
        UpnpMapResult result = await CallAsync(gateway, "AddPortMapping",
            AddPortMappingArguments(externalPort, gateway.LocalAddress, internalPort), log, ct).ConfigureAwait(false);
        log.Info(result.Outcome == UpnpMapOutcome.Ok
            ? $"upnp: router maps TCP {externalPort} to {gateway.LocalAddress}:{internalPort}"
            : $"upnp: AddPortMapping TCP {externalPort} -> {gateway.LocalAddress}:{internalPort} {result.Outcome}: {result.Detail}");
        return result;
    }

    /// <summary>Removes the mapping of <paramref name="externalPort"/>; searches for the router unless given one.</summary>
    public static async Task<UpnpMapResult> DeletePortMappingAsync(UpnpGateway? gateway, int externalPort, IPremoLog log, CancellationToken ct)
    {
        gateway ??= await DiscoverAsync(PublicAddressProbe.LanAddresses(log), log, ct).ConfigureAwait(false);
        if (gateway is null) return new UpnpMapResult(UpnpMapOutcome.NoRouter, null, null);
        UpnpMapResult result = await CallAsync(gateway, "DeletePortMapping", DeletePortMappingArguments(externalPort), log, ct).ConfigureAwait(false);
        log.Info(result.Outcome == UpnpMapOutcome.Ok
            ? $"upnp: router no longer maps TCP {externalPort}"
            : $"upnp: DeletePortMapping TCP {externalPort} {result.Outcome}: {result.Detail}");
        return result;
    }

    private static async Task<UpnpMapResult> CallAsync(UpnpGateway gateway, string action, (string, string)[] arguments, IPremoLog log, CancellationToken ct)
    {
        using HttpClient http = PublicAddressProbe.CreateHttpClient();
        try
        {
            (bool ok, string body) = await SoapAsync(http, gateway, action, arguments, ct).ConfigureAwait(false);
            return ok
                ? new UpnpMapResult(UpnpMapOutcome.Ok, gateway, null)
                : new UpnpMapResult(UpnpMapOutcome.Refused, gateway, ParseFault(body) ?? "HTTP error");
        }
        catch (Exception e) when (PublicAddressProbe.IsNetworkFailure(e, ct))
        {
            return new UpnpMapResult(UpnpMapOutcome.Failed, gateway, e.Message);
        }
    }

    private static async Task<UpnpGateway?> DiscoverFromAsync(IPAddress local, HttpClient http, IPremoLog log, CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            udp.Client.Bind(new IPEndPoint(local, 0));
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
            foreach (string target in SearchTargets) await udp.SendAsync(SearchRequest(target), Multicast, ct).ConfigureAwait(false);
        }
        catch (SocketException e)
        {
            log.Info($"upnp: cannot search from {local} ({e.SocketErrorCode})");
            return null;
        }

        var tried = new HashSet<Uri>();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(SearchTime);
        while (true)
        {
            UdpReceiveResult answer;
            try
            {
                answer = await udp.ReceiveAsync(window.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null; // the search window is over
            }
            catch (SocketException e)
            {
                log.Info($"upnp: search from {local} failed ({e.SocketErrorCode})");
                return null;
            }
            Uri? location = ParseSearchResponse(Encoding.ASCII.GetString(answer.Buffer));
            if (location is null || !tried.Add(location)) continue;
            UpnpGateway? gateway = await ReadDeviceAsync(location, local, http, log, ct).ConfigureAwait(false);
            if (gateway is not null) return gateway;
        }
    }

    /// <summary>Reads a device description and picks its first WAN service that reports a WAN address (else its first one).</summary>
    private static async Task<UpnpGateway?> ReadDeviceAsync(Uri location, IPAddress local, HttpClient http, IPremoLog log, CancellationToken ct)
    {
        IReadOnlyList<(Uri ControlUrl, string ServiceType)> services;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            string xml = await http.GetStringAsync(location, timeout.Token).ConfigureAwait(false);
            services = ParseDescription(xml, location);
        }
        catch (Exception e) when (PublicAddressProbe.IsNetworkFailure(e, ct))
        {
            log.Info($"upnp: cannot read {location}: {e.Message}");
            return null;
        }
        if (services.Count == 0)
        {
            log.Info($"upnp: {location} has no WAN connection service");
            return null;
        }
        UpnpGateway? first = null;
        foreach ((Uri control, string type) in services)
        {
            var gateway = new UpnpGateway(control, type, local, null);
            first ??= gateway;
            try
            {
                (bool ok, string body) = await SoapAsync(http, gateway, "GetExternalIPAddress", [], ct).ConfigureAwait(false);
                if (ok && ParseExternalAddress(body) is IPAddress wan)
                {
                    log.Info($"upnp: router {control} ({type}) reports WAN address {wan}; this PC is {local} there");
                    return gateway with { ExternalAddress = wan };
                }
            }
            catch (Exception e) when (PublicAddressProbe.IsNetworkFailure(e, ct))
            {
                log.Info($"upnp: GetExternalIPAddress at {control} failed: {e.Message}");
            }
        }
        log.Info($"upnp: router {first!.ControlUrl} does not report a WAN address; this PC is {local} there");
        return first;
    }

    private static async Task<(bool Ok, string Body)> SoapAsync(HttpClient http, UpnpGateway gateway, string action, (string, string)[] arguments, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, gateway.ControlUrl)
        {
            Content = new StringContent(SoapEnvelope(gateway.ServiceType, action, arguments), Encoding.UTF8, "text/xml"),
        };
        request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{gateway.ServiceType}#{action}\"");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        using HttpResponseMessage response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        return (response.IsSuccessStatusCode, body);
    }
}
