using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// Measures the network path to the PSP while a session runs, independently of the streams: it pings the
/// PSP and the gateway of the network the PSP is on four times a second and logs a summary every five
/// seconds, together with the state of the host's own Wi-Fi link. The stream statistics only show that
/// data is late; this shows where: gateway slow too means the host's link to the access point, gateway
/// fine and PSP slow means the access point's link to the PSP (or the PSP itself).
/// </summary>
internal sealed class LinkProbe : IDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromMilliseconds(250), SummaryInterval = TimeSpan.FromSeconds(5);
    private const int PingTimeoutMs = 1000;

    /// <summary>Without a session the probe ends this long after the PSP last searched for the host.</summary>
    private const long IdleLifetimeMs = 60_000;

    private readonly CancellationTokenSource _stop = new();
    private readonly IPremoLog _log;
    private readonly Func<bool> _streaming;
    private readonly Guid? _wifiInterface;
    private long _wantedUntil;

    /// <param name="streaming">
    /// Whether a session is running. The probe starts when the PSP searches for the host, before anything is
    /// streamed: those lines are the link by itself, to compare with the lines during the session.
    /// </param>
    public LinkProbe(IPAddress psp, IPremoLog log, Func<bool> streaming)
    {
        Target = psp;
        _log = log;
        _streaming = streaming;
        StillWanted();
        (NetworkInterface? nic, IPAddress? local, IPAddress? gateway) = FindRoute(psp);
        if (nic is null)
        {
            log.Info($"net: cannot tell which network interface leads to the PSP ({psp}); probing the PSP only");
        }
        else
        {
            bool wifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            if (wifi && Guid.TryParse(nic.Id, out Guid id)) _wifiInterface = id;
            log.Info($"net: the PSP ({psp}) is reached through \"{nic.Description}\" ({(wifi ? "Wi-Fi" : nic.NetworkInterfaceType.ToString())}, " +
                $"link speed {nic.Speed / 1_000_000} Mbps), local address {local}, gateway {gateway?.ToString() ?? "none"}" +
                (WifiState() is { } state ? $"; {state}" : ""));
        }

        var pspStats = new PingStats();
        PingStats? gatewayStats = gateway is null ? null : new PingStats();
        _ = Task.Run(() => PingLoopAsync(psp, pspStats, _stop.Token));
        if (gateway is not null) _ = Task.Run(() => PingLoopAsync(gateway, gatewayStats!, _stop.Token));
        _ = Task.Run(() => SummaryLoopAsync(psp, pspStats, gateway, gatewayStats, _stop.Token));
    }

    public IPAddress Target { get; }

    /// <summary>False once the probe has ended (disposed, or no session came).</summary>
    public bool Running => !_stop.IsCancellationRequested;

    /// <summary>The PSP searched again or a session started: keep going.</summary>
    public void StillWanted() => Volatile.Write(ref _wantedUntil, Environment.TickCount64 + IdleLifetimeMs);

    public void Dispose() => _stop.Cancel();

    private async Task SummaryLoopAsync(IPAddress psp, PingStats pspStats, IPAddress? gateway, PingStats? gatewayStats, CancellationToken ct)
    {
        bool pspEverAnswered = false;
        try
        {
            while (true)
            {
                await Task.Delay(SummaryInterval, ct).ConfigureAwait(false);
                bool streaming = _streaming();
                if (!streaming && Environment.TickCount64 > Volatile.Read(ref _wantedUntil))
                {
                    _stop.Cancel();
                    return;
                }
                (int sent, int lost, string text) = pspStats.Take();
                pspEverAnswered |= sent > lost;
                string line = $"net probe{(streaming ? "" : " (nothing streamed yet)")}: psp {text}" +
                    (pspEverAnswered || sent == 0 ? "" : " (the PSP may not answer pings)");
                if (gatewayStats is not null) line += $" | gateway {gatewayStats.Take().Text}";
                if (WifiState() is { } state) line += $" | {state}";
                _log.Info(line);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _log.Info($"net probe: stopped: {e.Message}"); // a pool thread: nothing may escape
        }
    }

    private static async Task PingLoopAsync(IPAddress target, PingStats stats, CancellationToken ct)
    {
        var payload = new byte[32];
        try
        {
            using var ping = new Ping();
            while (!ct.IsCancellationRequested)
            {
                long started = Stopwatch.GetTimestamp();
                long rtt = -1;
                try
                {
                    PingReply reply = await ping.SendPingAsync(target, PingTimeoutMs, payload).ConfigureAwait(false);
                    if (reply.Status == IPStatus.Success) rtt = reply.RoundtripTime;
                }
                catch (PingException) { }
                stats.Add(rtt);
                TimeSpan rest = PingInterval - Stopwatch.GetElapsedTime(started);
                if (rest > TimeSpan.Zero) await Task.Delay(rest, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is InvalidOperationException or SocketException or PlatformNotSupportedException) { }
    }

    /// <summary>The interface Windows sends packets for <paramref name="remote"/> through, its address and its IPv4 gateway.</summary>
    private static (NetworkInterface? Nic, IPAddress? Local, IPAddress? Gateway) FindRoute(IPAddress remote)
    {
        if (remote.AddressFamily != AddressFamily.InterNetwork) return (null, null, null);
        try
        {
            // Connecting a UDP socket sends nothing; it only makes Windows pick the route and with it the local address.
            IPAddress? local;
            using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                socket.Connect(remote, 9);
                local = (socket.LocalEndPoint as IPEndPoint)?.Address;
            }
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                IPInterfaceProperties properties = nic.GetIPProperties();
                if (!properties.UnicastAddresses.Any(a => a.Address.Equals(local))) continue;
                IPAddress? gateway = properties.GatewayAddresses
                    .Select(g => g.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                return (nic, local, gateway);
            }
        }
        catch (Exception e) when (e is SocketException or NetworkInformationException) { }
        return (null, null, null);
    }

    /// <summary>Signal, rates, standard and channel of the host's Wi-Fi link; null when the PSP is not reached over Wi-Fi.</summary>
    private string? WifiState()
    {
        if (_wifiInterface is not { } id) return null;
        try
        {
            return QueryWifi(id);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null; // no WLAN service on this Windows edition
        }
    }

    private static string? QueryWifi(Guid id)
    {
        if (WlanOpenHandle(2, IntPtr.Zero, out _, out IntPtr client) != 0) return null;
        try
        {
            if (WlanQueryInterface(client, ref id, OpcodeCurrentConnection, IntPtr.Zero, out int size, out IntPtr data, IntPtr.Zero) != 0) return "wifi: not connected";
            string text;
            try
            {
                if (size < 588) return null;
                int phy = Marshal.ReadInt32(data, 568), signal = Marshal.ReadInt32(data, 576);
                int rxKbps = Marshal.ReadInt32(data, 580), txKbps = Marshal.ReadInt32(data, 584);
                string standard = phy switch { 4 => "802.11a", 5 => "802.11b", 6 => "802.11g", 7 => "802.11n", 8 => "802.11ac", 10 => "802.11ax", 11 => "802.11be", _ => $"phy {phy}" };
                text = string.Create(CultureInfo.InvariantCulture, $"wifi: signal {signal}%, tx {txKbps / 1000.0:0.#} / rx {rxKbps / 1000.0:0.#} Mbps, {standard}");
            }
            finally
            {
                WlanFreeMemory(data);
            }
            if (WlanQueryInterface(client, ref id, OpcodeChannelNumber, IntPtr.Zero, out size, out data, IntPtr.Zero) == 0)
            {
                int channel = size >= 4 ? Marshal.ReadInt32(data) : 0;
                WlanFreeMemory(data);
                if (channel > 0) text += $", channel {channel} ({(channel <= 14 ? "2.4" : "5/6")} GHz)";
            }
            return text;
        }
        finally
        {
            WlanCloseHandle(client, IntPtr.Zero);
        }
    }

    private sealed class PingStats
    {
        private int _sent, _lost;
        private long _total, _max;

        public void Add(long rttMs)
        {
            lock (this)
            {
                _sent++;
                if (rttMs < 0) _lost++;
                else
                {
                    _total += rttMs;
                    _max = Math.Max(_max, rttMs);
                }
            }
        }

        /// <summary>The figures since the last call, and resets them.</summary>
        public (int Sent, int Lost, string Text) Take()
        {
            lock (this)
            {
                int answered = _sent - _lost;
                string text = answered == 0
                    ? $"{_sent} sent, {_lost} lost"
                    : $"{_sent} sent, {_lost} lost, rtt avg {_total / answered} / max {_max} ms";
                var result = (_sent, _lost, text);
                _sent = _lost = 0;
                _total = _max = 0;
                return result;
            }
        }
    }

    private const int OpcodeCurrentConnection = 7, OpcodeChannelNumber = 8;

    [DllImport("wlanapi.dll")]
    private static extern int WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);

    [DllImport("wlanapi.dll")]
    private static extern int WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern int WlanQueryInterface(IntPtr clientHandle, ref Guid interfaceGuid, int opCode, IntPtr reserved,
        out int dataSize, out IntPtr data, IntPtr opcodeValueType);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);
}
