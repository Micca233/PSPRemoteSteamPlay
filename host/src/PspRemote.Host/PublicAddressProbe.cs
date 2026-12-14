using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Xml;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>What kind of IPv4 address something is.</summary>
internal enum AddressKind
{
    Public,
    /// <summary>10/8, 172.16/12, 192.168/16: a home or office network.</summary>
    Private,
    /// <summary>100.64/10: carrier-grade NAT (also Tailscale's addresses).</summary>
    Shared,
    LinkLocal,
    Loopback,
    /// <summary>Not usable on the internet: 0/8, documentation and benchmark ranges (also proxies' fake IPs), multicast and above.</summary>
    Reserved,
}

internal enum PublicVerdict
{
    /// <summary>A local interface has the address the internet sees: this PC itself is on the internet.</summary>
    PcIsPublic,
    /// <summary>The router's WAN address is public and is what the internet sees: forward a port on the router.</summary>
    RouterIsPublic,
    /// <summary>The router's WAN address is private / shared or not what the internet sees: carrier NAT, forwarding cannot work.</summary>
    BehindCgnat,
    /// <summary>No UPnP answer: compare the outside address with the router's WAN address by hand.</summary>
    Unknown,
    /// <summary>No echo service answered.</summary>
    Offline,
}

/// <param name="HasGateway">The interface has an IPv4 default gateway, i.e. it leads to a router.</param>
internal sealed record LocalAddress(IPAddress Address, AddressKind Kind, bool HasGateway);

/// <summary>The outcome of <see cref="PublicAddressProbe.ProbeAsync"/>.</summary>
/// <param name="Outside">This PC's IPv4 address as the internet sees it; null when offline.</param>
/// <param name="Router">The router found over UPnP; null when none answered.</param>
internal sealed record PublicAddressReport(IReadOnlyList<LocalAddress> Local, IPAddress? Outside, UpnpGateway? Router, PublicVerdict Verdict)
{
    public IPAddress? RouterWan => Router?.ExternalAddress;

    /// <summary>This PC's address on the home network, where the router forwards to; null when unknown.</summary>
    public IPAddress? LanAddress => Router?.LocalAddress ?? Local.FirstOrDefault(a => a.HasGateway && a.Kind == AddressKind.Private)?.Address;

    public bool Usable => Verdict is PublicVerdict.PcIsPublic or PublicVerdict.RouterIsPublic;

    /// <summary>One short line: the addresses and the verdict.</summary>
    public string Summary()
    {
        if (Outside is null) return L.T("没有查到公网 IP", "No public IP found");
        string wan = RouterWan is null ? "" : L.T($"　路由器 WAN：{RouterWan}", $"  router WAN: {RouterWan}");
        string verdict = Verdict switch
        {
            PublicVerdict.PcIsPublic => L.T("这台电脑有公网 IP", "this PC has a public IP"),
            PublicVerdict.RouterIsPublic => L.T("家里有公网 IP", "your home has a public IP"),
            PublicVerdict.BehindCgnat => L.T("没有公网 IP（运营商 NAT）", "no public IP (carrier NAT)"),
            _ => L.T("判断不了，请对照路由器", "can't tell; check the router"),
        };
        return L.T($"外网 IP：{Outside}{wan}　→ {verdict}", $"Outside IP: {Outside}{wan}  → {verdict}");
    }

    /// <summary>What the verdict means for the user, in plain words.</summary>
    public string Explanation() => Verdict switch
    {
        PublicVerdict.Offline => L.T("连不上查询 IP 的网站（ip.3322.net、4.ipw.cn、api.ipify.org、icanhazip.com）。电脑联网了吗？开着代理或 VPN 时查到的也不准。",
            "Couldn't reach the IP lookup sites (ip.3322.net, 4.ipw.cn, api.ipify.org, icanhazip.com). Is this PC online? With a proxy or VPN on, the result is not reliable either."),
        PublicVerdict.PcIsPublic => L.T($"外网看到的 {Outside} 就是这台电脑自己的地址（例如电脑直接拨号上网）：不用管路由器，放行防火墙即可。",
            $"The internet sees {Outside}, which is this PC's own address (e.g. the PC dials up itself): no router setup needed, just allow the firewall."),
        PublicVerdict.RouterIsPublic => L.T($"路由器的 WAN 地址就是外网看到的 {Outside}：在路由器上把公网端口转发到这台电脑（{LanAddress}）的本机端口即可，开着 UPnP 时本程序自动做。",
            $"The router's WAN address is what the internet sees ({Outside}): forward the public port on the router to this PC ({LanAddress}) at the local port; with UPnP on, this app does it."),
        PublicVerdict.BehindCgnat => L.T($"路由器的 WAN 地址 {RouterWan} 不是外网看到的 {Outside}：运营商在外面又做了一层 NAT，在路由器上转发端口也连不进来。" +
                                         "可以打电话让运营商改成公网 IP，或者改用「内网穿透」或 Tailscale Funnel。",
            $"The router's WAN address {RouterWan} is not what the internet sees ({Outside}): the carrier adds another NAT outside, so forwarding a port on the router can't work. " +
            "Ask your ISP for a public IP, or use \"TCP tunnel\" or Tailscale Funnel instead."),
        _ => L.T($"路由器没有回应 UPnP，判断不了。打开路由器管理页面看 WAN 口的 IP：和 {Outside} 一样就是公网 IP；不一样（或是 10.、100.64–127.、172.16–31.、192.168. 开头）就没有。",
            $"The router didn't answer UPnP, so this can't be told automatically. Look up the WAN IP on the router's admin page: if it equals {Outside}, you have a public IP; " +
            "if it differs (or starts with 10., 100.64–127., 172.16–31. or 192.168.), you don't."),
    };
}

/// <summary>
/// Whether this PC can be reached at a public IPv4 address (docs/10-self-hosted.md): its own addresses, the address
/// echo services see, and the router's WAN address over UPnP. Classification and the verdict are pure functions.
/// </summary>
internal static class PublicAddressProbe
{
    /// <summary>Plain-text IPv4 echo services, tried in order; the first two are in mainland China.</summary>
    public static readonly string[] EchoServices = ["https://ip.3322.net", "https://4.ipw.cn", "https://api.ipify.org", "https://ipv4.icanhazip.com"];
    private static readonly TimeSpan EchoTimeout = TimeSpan.FromSeconds(3);

    // ---------------------------------------------------------------- pure

    public static AddressKind Classify(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return AddressKind.Reserved;
        return address.GetAddressBytes() switch
        {
            [127, ..] => AddressKind.Loopback,
            [10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..] => AddressKind.Private,
            [100, >= 64 and <= 127, ..] => AddressKind.Shared,
            [169, 254, ..] => AddressKind.LinkLocal,
            [0, ..] or [>= 224, ..] or [192, 0, 0 or 2, _] or [198, 18 or 19, ..] or [198, 51, 100, _] or [203, 0, 113, _] => AddressKind.Reserved,
            _ => AddressKind.Public,
        };
    }

    /// <summary>Exactly four dot-separated decimal numbers 0–255 without leading zeros; surrounding whitespace is ignored.</summary>
    public static bool TryParseIPv4(string text, [NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        string[] parts = text.Trim().Split('.');
        if (parts.Length != 4) return false;
        var bytes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            string part = parts[i];
            if (part.Length is 0 or > 3 || !part.All(char.IsAsciiDigit) || (part.Length > 1 && part[0] == '0') || !byte.TryParse(part, out bytes[i]))
                return false;
        }
        address = new IPAddress(bytes);
        return true;
    }

    public static PublicVerdict Judge(IEnumerable<IPAddress> local, IPAddress? outside, IPAddress? routerWan)
    {
        if (outside is null) return PublicVerdict.Offline;
        if (local.Contains(outside)) return PublicVerdict.PcIsPublic;
        if (routerWan is null) return PublicVerdict.Unknown;
        return Classify(routerWan) == AddressKind.Public && routerWan.Equals(outside) ? PublicVerdict.RouterIsPublic : PublicVerdict.BehindCgnat;
    }

    // ---------------------------------------------------------------- network

    /// <summary>Looks at all three sources at once; takes a few seconds. Never throws except on cancellation.</summary>
    public static async Task<PublicAddressReport> ProbeAsync(IPremoLog log, CancellationToken ct)
    {
        IReadOnlyList<LocalAddress> local = LocalAddresses(log);
        Task<IPAddress?> outside = OutsideAddressAsync(log, ct);
        Task<UpnpGateway?> router = Upnp.DiscoverAsync(LanAddresses(local), log, ct);
        await Task.WhenAll(outside, router).ConfigureAwait(false);
        PublicVerdict verdict = Judge(local.Select(a => a.Address), outside.Result, router.Result?.ExternalAddress);
        log.Info($"public address: local {(local.Count == 0 ? "none" : string.Join(", ", local.Select(a => $"{a.Address} ({a.Kind})")))}, " +
                 $"outside {outside.Result?.ToString() ?? "unknown"}, router WAN {router.Result?.ExternalAddress?.ToString() ?? "unknown"} -> {verdict}");
        return new PublicAddressReport(local, outside.Result, router.Result, verdict);
    }

    /// <summary>
    /// IPv4 addresses of interfaces that are up and lead to the internet: those with a default gateway, dial-up (PPP)
    /// ones, and any holding a public address. Virtual adapters without a gateway (VMs, Hyper-V's default switch,
    /// Tailscale) are left out.
    /// </summary>
    public static IReadOnlyList<LocalAddress> LocalAddresses(IPremoLog log)
    {
        var found = new List<LocalAddress>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties properties = nic.GetIPProperties();
                bool gateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    AddressKind kind = Classify(unicast.Address);
                    if (gateway || nic.NetworkInterfaceType == NetworkInterfaceType.Ppp || kind == AddressKind.Public)
                        found.Add(new LocalAddress(unicast.Address, kind, gateway));
                }
            }
        }
        catch (NetworkInformationException e)
        {
            log.Info($"public address: cannot list network interfaces: {e.Message}");
        }
        return found;
    }

    /// <summary>The addresses to search for a UPnP router from: on an interface with a gateway, not loopback or link-local.</summary>
    public static IReadOnlyList<IPAddress> LanAddresses(IPremoLog log) => LanAddresses(LocalAddresses(log));

    private static IReadOnlyList<IPAddress> LanAddresses(IReadOnlyList<LocalAddress> local) =>
        local.Where(a => a.HasGateway && a.Kind is not (AddressKind.Loopback or AddressKind.LinkLocal)).Select(a => a.Address).Distinct().ToList();

    /// <summary>The first public IPv4 an echo service reports; null when none answers.</summary>
    private static async Task<IPAddress?> OutsideAddressAsync(IPremoLog log, CancellationToken ct)
    {
        using HttpClient http = CreateHttpClient();
        foreach (string service in EchoServices)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(EchoTimeout);
                string text = await http.GetStringAsync(service, timeout.Token).ConfigureAwait(false);
                if (TryParseIPv4(text, out IPAddress? ip) && Classify(ip) == AddressKind.Public) return ip;
                log.Info($"public address: {service} answered something else than a public IPv4: {text.Trim()[..Math.Min(text.Trim().Length, 60)]}");
            }
            catch (Exception e) when (IsNetworkFailure(e, ct))
            {
                log.Info($"public address: {service} failed: {e.Message}");
            }
        }
        return null;
    }

    /// <summary>
    /// HTTP without the system proxy (a proxy would report its own address) and over IPv4 only (the question is
    /// about IPv4), with small response limits.
    /// </summary>
    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            ConnectCallback = async (context, ct) =>
            {
                IPAddress[] addresses = IPAddress.TryParse(context.DnsEndPoint.Host, out IPAddress? literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        var http = new HttpClient(handler) { MaxResponseContentBufferSize = 256 * 1024, Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"{HostConfig.AppName}/1");
        return http;
    }

    /// <summary>Expected ways a request to the network fails; cancellation by <paramref name="ct"/> is not one of them.</summary>
    public static bool IsNetworkFailure(Exception e, CancellationToken ct) =>
        e is HttpRequestException or SocketException or IOException or XmlException or InvalidOperationException or UriFormatException
        || (e is OperationCanceledException && !ct.IsCancellationRequested);
}
