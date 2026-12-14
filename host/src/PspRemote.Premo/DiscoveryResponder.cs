using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PspRemote.Premo;

/// <summary>Answers "SRCH" datagrams with the 156-byte RESP (docs/03 section 1).</summary>
public sealed class DiscoveryResponder : IDisposable
{
    public const int RespSize = 156;

    private readonly IPremoLog _log;
    private readonly byte[] _resp;
    private readonly int _requestedPort;
    private readonly CancellationTokenSource _cts = new();
    private Socket? _socket;

    public DiscoveryResponder(PremoOptions options, IPremoLog log, int port = PremoOptions.DefaultPort)
    {
        options.Validate();
        _log = log;
        _resp = BuildResp(options);
        _requestedPort = port;
    }

    /// <summary>A PSP searched for the host and was answered; raised on a pool thread with the PSP's address.</summary>
    public event Action<IPAddress>? Searched;

    /// <summary>The bound UDP port (differs from the requested one when that was 0).</summary>
    public int Port { get; private set; }

    public static byte[] BuildResp(PremoOptions o)
    {
        var r = new byte[RespSize];
        "RESP"u8.CopyTo(r);
        r[4] = 1;
        r[5] = o.FirmwareMajor;
        r[6] = o.FirmwareMinor;
        r[7] = 1; // number of 12-byte entries at offset 144
        o.HostMac.CopyTo(r.AsSpan(10));
        Encoding.UTF8.GetBytes(o.Nickname, r.AsSpan(16, 128));
        "NPXS01003_00"u8.CopyTo(r.AsSpan(144));
        return r;
    }

    /// <exception cref="SocketException">The port is already in use.</exception>
    public void Start()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Ignore ICMP "port unreachable" from a PSP that already closed its socket.
                const int SioUdpConnReset = unchecked((int)0x9800000C);
                socket.IOControl(SioUdpConnReset, [0], null);
            }
            socket.Bind(new IPEndPoint(IPAddress.Any, _requestedPort));
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        _socket = socket;
        Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        _ = Task.Run(() => RunAsync(socket, _cts.Token));
    }

    private async Task RunAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[1500];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SocketReceiveFromResult r = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
                if (!buffer.AsSpan(0, r.ReceivedBytes).StartsWith("SRCH"u8)) continue;
                _log.Wire($"recv SRCH {r.RemoteEndPoint}", buffer.AsSpan(0, r.ReceivedBytes));
                await socket.SendToAsync(_resp, SocketFlags.None, r.RemoteEndPoint, ct).ConfigureAwait(false);
                _log.Info($"discovery: RESP sent to {r.RemoteEndPoint}");
                if (r.RemoteEndPoint is IPEndPoint psp) Searched?.Invoke(psp.Address);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e)
            {
                _log.Info($"discovery: socket error {e.SocketErrorCode}");
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _socket?.Dispose();
        _cts.Dispose();
    }
}
