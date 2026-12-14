using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PspRemote.Host;
using PspRemote.Premo;

namespace PspRemote.Tests;

/// <summary>The WAN gateway against a stand-in PREMO server, over real loopback sockets.</summary>
public sealed class WanGatewayTests : IAsyncLifetime
{
    private static readonly byte[] Key = Enumerable.Range(1, WanGateway.TokenLength).Select(i => (byte)i).ToArray();
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private readonly TestLog _log = new();
    private FakePremo _premo = null!;
    private WanGateway _gateway = null!;

    public Task InitializeAsync()
    {
        _premo = FakePremo.Start();
        // Short enough that "nothing at all" ends quickly, long enough for a busy thread pool under the full suite.
        _gateway = new WanGateway(Key, new IPEndPoint(IPAddress.Loopback, 0), _premo.EndPoint, _log, frameTimeout: TimeSpan.FromSeconds(3));
        _gateway.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _gateway.DisposeAsync();
        _premo.Dispose();
    }

    private static byte[] Frame(char op, string? hex = null, string magic = "PRW1", char end = '\n') =>
        Encoding.ASCII.GetBytes(magic + op + (hex ?? WanGateway.FormatToken(Key)) + end);

    public static TheoryData<string, byte[]> Refused => new()
    {
        { "another key", Frame('T', WanGateway.FormatToken(RandomNumberGenerator.GetBytes(32))) },
        { "uppercase hex", Frame('T', WanGateway.FormatToken(Key).ToUpperInvariant()) },
        { "unknown operation", Frame('X') },
        { "wrong magic", Frame('T', magic: "PRW2") },
        { "no line feed", Frame('D', end: '\r') },
        { "short frame", Frame('T')[..40] },
        { "nothing at all", [] },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task RefusesWithoutTouchingThePremoServer(string why, byte[] sent)
    {
        using Socket s = await ConnectAsync(_gateway.Port);
        if (sent.Length > 0) await s.SendAsync(sent);
        if (sent.Length is > 0 and < WanGateway.FrameLength) s.Shutdown(SocketShutdown.Send);

        byte[] answer = await ReadToEndAsync(s);

        Assert.True(answer.Length == 0, $"{why}: got {answer.Length} bytes");
        Assert.Equal(0, _premo.TcpAccepts);
        Assert.Equal(0, _premo.Searches);
    }

    [Fact]
    public async Task LogTellsAFailedHandshakeFromAWrongKey()
    {
        // Funnel connects here before its TLS handshake; when the PSP rejects the certificate, this closes without a byte.
        using (await ConnectAsync(_gateway.Port)) { }

        var deadline = DateTime.UtcNow + Patience;
        string? line = null;
        while (line is null && DateTime.UtcNow < deadline)
        {
            line = _log.Lines.FirstOrDefault(l => l.StartsWith("wan: refused", StringComparison.Ordinal));
            if (line is null) await Task.Delay(50);
        }
        Assert.NotNull(line);
        Assert.Contains("refused 0 connection(s) without the right key, 1 that closed before sending anything", line);
    }

    [Fact]
    public async Task SearchReturnsTheHostAnswer()
    {
        using Socket s = await ConnectAsync(_gateway.Port);
        await s.SendAsync(Frame('D'));

        Assert.Equal(FakePremo.Answer, await ReadToEndAsync(s));
        Assert.Equal(1, _premo.Searches);
    }

    [Fact]
    public async Task StreamRelaysBothWaysAndPassesTheHalfClose()
    {
        byte[] payload = RandomNumberGenerator.GetBytes(1024 * 1024);
        using Socket s = await OpenStreamAsync();
        Task<byte[]> reply = ReadToEndAsync(s);
        await s.SendAsync(payload);
        s.Shutdown(SocketShutdown.Send);

        // The stand-in echoes, and sends TAIL only once it saw the PSP side's half-close.
        Assert.Equal(payload.Concat("TAIL"u8.ToArray()).ToArray(), await reply);
    }

    [Fact]
    public async Task StreamsRunConcurrently()
    {
        async Task One()
        {
            byte[] payload = RandomNumberGenerator.GetBytes(64 * 1024);
            using Socket s = await OpenStreamAsync();
            Task<byte[]> reply = ReadToEndAsync(s);
            await s.SendAsync(payload);
            s.Shutdown(SocketShutdown.Send);
            Assert.Equal(payload.Concat("TAIL"u8.ToArray()).ToArray(), await reply);
        }

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => One()));
        Assert.Equal(6, _premo.TcpAccepts);
    }

    [Fact]
    public async Task ReadyConnectionStartsAStreamWithOneByteAndEarlyData()
    {
        using Socket s = await ConnectAsync(_gateway.Port);
        await s.SendAsync(Frame('P'));
        await Task.Delay(200);
        Assert.Equal(0, _premo.TcpAccepts); // waiting at the gateway, not connected to PREMO yet

        // The PSP sends its request right behind the start byte, without waiting for the go-ahead.
        byte[] start = [(byte)'T', .. "GET /sce/premo/session"u8];
        await s.SendAsync(start);
        s.Shutdown(SocketShutdown.Send);

        Assert.Equal([1, .. "GET /sce/premo/session"u8, .. "TAIL"u8], await ReadToEndAsync(s));
    }

    [Fact]
    public async Task DroppedReadyConnectionLeavesThePremoServerAlone()
    {
        using (Socket s = await ConnectAsync(_gateway.Port))
        {
            await s.SendAsync(Frame('P'));
            await Task.Delay(200);
        }
        await Task.Delay(300);
        Assert.Equal(0, _premo.TcpAccepts);
        Assert.Equal(0, _premo.Searches);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HostNotRunningClosesWithoutTheGoAhead()
    {
        int unused;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            unused = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }
        await using var gateway = new WanGateway(Key, new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, unused), _log);
        gateway.Start();

        using Socket stream = await ConnectAsync(gateway.Port);
        await stream.SendAsync(Frame('T'));
        Assert.Empty(await ReadToEndAsync(stream));

        using Socket search = await ConnectAsync(gateway.Port);
        await search.SendAsync(Frame('D'));
        Assert.Empty(await ReadToEndAsync(search));
    }

    [Theory]
    [InlineData("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f", true)]
    [InlineData("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F", false)]
    [InlineData("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1", false)]
    [InlineData("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f0", false)]
    [InlineData("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1g", false)]
    public void KeyTextIsExactly64LowercaseHexDigits(string text, bool valid)
    {
        Assert.Equal(valid, WanGateway.TryParseToken(text, out byte[] token));
        if (valid) Assert.Equal(text, WanGateway.FormatToken(token));
    }

    private async Task<Socket> OpenStreamAsync()
    {
        Socket s = await ConnectAsync(_gateway.Port);
        await s.SendAsync(Frame('T'));
        var go = new byte[1];
        using var cts = new CancellationTokenSource(Patience);
        int n = await s.ReceiveAsync(go, SocketFlags.None, cts.Token);
        Assert.True(n == 1 && go[0] == 1, $"no go-ahead from the gateway; its log:\n{string.Join("\n", _log.Lines)}");
        return s;
    }

    private static async Task<Socket> ConnectAsync(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await s.ConnectAsync(IPAddress.Loopback, port);
        return s;
    }

    private static async Task<byte[]> ReadToEndAsync(Socket s)
    {
        using var cts = new CancellationTokenSource(Patience);
        var data = new MemoryStream();
        var buffer = new byte[64 * 1024];
        try
        {
            int n;
            while ((n = await s.ReceiveAsync(buffer, SocketFlags.None, cts.Token)) > 0) data.Write(buffer, 0, n);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset) { }
        return data.ToArray();
    }
}

/// <summary>
/// The gateway with its own TLS (self-hosted route, docs/10-self-hosted.md), using the certificate PspRemoteHost makes,
/// against a client that pins it and speaks TLS 1.2 like the PSP's mbedTLS.
/// </summary>
public sealed class WanGatewayTlsTests : IAsyncLifetime
{
    private static readonly byte[] Key = Enumerable.Range(1, WanGateway.TokenLength).Select(i => (byte)i).ToArray();
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psprsp-tls-" + Guid.NewGuid().ToString("N"));
    private readonly TestLog _log = new();
    private X509Certificate2 _certificate = null!;
    private FakePremo _premo = null!;
    private WanGateway _gateway = null!;

    public Task InitializeAsync()
    {
        _certificate = WanSetup.EnsureCertificate(HostConfig.Load(_root));
        _premo = FakePremo.Start();
        _gateway = new WanGateway(Key, new IPEndPoint(IPAddress.Loopback, 0), _premo.EndPoint, _log, _certificate, TimeSpan.FromSeconds(5));
        _gateway.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _gateway.DisposeAsync();
        _premo.Dispose();
        _certificate.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task SearchOverTheGatewaysOwnTls()
    {
        await using SslStream tls = await ConnectAsync();
        await tls.WriteAsync(Frame('D'));

        Assert.Equal(FakePremo.Answer, await ReadToEndAsync(tls));
    }

    [Fact]
    public async Task StreamRelaysBothWays()
    {
        byte[] payload = RandomNumberGenerator.GetBytes(256 * 1024);
        await using SslStream tls = await ConnectAsync();
        await tls.WriteAsync(Frame('T'));
        await tls.WriteAsync(payload);

        // Windows' own TLS client cannot read after sending close_notify, so the half-close (the PSP's bridge sends
        // one and reads on) is covered by the interop run against the real bridge: WanInteropManualTests.
        var reply = new byte[1 + payload.Length];
        using var cts = new CancellationTokenSource(Patience);
        await tls.ReadExactlyAsync(reply, cts.Token);
        Assert.Equal([1, .. payload], reply);
    }

    [Fact]
    public async Task PlainConnectionsNeverReachThePremoServer()
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await s.ConnectAsync(IPAddress.Loopback, _gateway.Port);
        await s.SendAsync(Frame('D'));
        using var cts = new CancellationTokenSource(Patience);
        var buffer = new byte[4096];
        try
        {
            while (await s.ReceiveAsync(buffer, SocketFlags.None, cts.Token) > 0) { } // whatever TLS alert, then the end
        }
        catch (SocketException) { }
        Assert.Equal(0, _premo.Searches);
        Assert.Equal(0, _premo.TcpAccepts);
    }

    [Fact]
    public async Task PortProbeIsLoggedAsAFailedHandshake()
    {
        // What `Test-NetConnection host -Port n` does (docs/10-self-hosted.md §7): connect, then close at once.
        using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            await s.ConnectAsync(IPAddress.Loopback, _gateway.Port);

        var deadline = DateTime.UtcNow + Patience;
        string? line = null;
        while (line is null && DateTime.UtcNow < deadline)
        {
            line = _log.Lines.FirstOrDefault(l => l.StartsWith("wan: refused", StringComparison.Ordinal));
            if (line is null) await Task.Delay(50);
        }
        Assert.NotNull(line);
        Assert.Contains("1 that closed before sending anything", line);
    }

    private static byte[] Frame(char op) => Encoding.ASCII.GetBytes("PRW1" + op + WanGateway.FormatToken(Key) + "\n");

    private async Task<SslStream> ConnectAsync()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, _gateway.Port);
        byte[] pinned = _certificate.RawData;
        var tls = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false,
            (_, presented, _, _) => presented is not null && presented.GetRawCertData().AsSpan().SequenceEqual(pinned));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = WanSetup.CertificateName,
            EnabledSslProtocols = SslProtocols.Tls12,
        });
        return tls;
    }

    private static async Task<byte[]> ReadToEndAsync(SslStream tls)
    {
        using var cts = new CancellationTokenSource(Patience);
        var data = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int n;
        while ((n = await tls.ReadAsync(buffer, cts.Token)) > 0) data.Write(buffer, 0, n);
        return data.ToArray();
    }
}

/// <summary>
/// The PSP's bridge (its Linux build, psp/wan/test_interop.py, run from WSL) against this gateway with Windows' own TLS
/// and the certificate PspRemoteHost makes. Manual: set PSPREMOTE_MANUAL_TESTS=1 and PSPREMOTE_INTEROP_DIR to a
/// directory both sides can reach; the test serves on every address for up to two minutes (docs/06-build.md).
/// </summary>
public sealed class WanInteropManualTests
{
    private sealed class ManualFactAttribute : FactAttribute
    {
        public ManualFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("PSPREMOTE_MANUAL_TESTS") != "1" ||
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PSPREMOTE_INTEROP_DIR")))
                Skip = "manual: runs with psp/wan/test_interop.py (PSPREMOTE_MANUAL_TESTS=1, PSPREMOTE_INTEROP_DIR)";
        }
    }

    [ManualFact]
    public async Task ServesTheBridge()
    {
        string dir = Environment.GetEnvironmentVariable("PSPREMOTE_INTEROP_DIR")!;
        Directory.CreateDirectory(dir);
        foreach (string old in new[] { "ready.txt", "done.txt" }) File.Delete(Path.Combine(dir, old));
        byte[] key = RandomNumberGenerator.GetBytes(WanGateway.TokenLength);
        using X509Certificate2 certificate = WanSetup.EnsureCertificate(HostConfig.Load(Path.Combine(dir, "pc-config")));
        using var premo = FakePremo.Start();
        var log = new TestLog();
        await using var gateway = new WanGateway(key, new IPEndPoint(IPAddress.Any, 0), premo.EndPoint, log, certificate);
        gateway.Start();
        File.WriteAllText(Path.Combine(dir, "pc.pem"), certificate.ExportCertificatePem() + "\n");
        File.WriteAllText(Path.Combine(dir, "ready.txt"), $"{gateway.Port}\n{WanGateway.FormatToken(key)}\n");

        string done = Path.Combine(dir, "done.txt");
        for (int waited = 0; waited < 120_000 && !File.Exists(done); waited += 200) await Task.Delay(200);
        Assert.True(File.Exists(done), "the bridge side did not finish; gateway log:\n" + string.Join("\n", log.Lines));
        Assert.True(premo.Searches > 0 && premo.TcpAccepts > 0, "gateway log:\n" + string.Join("\n", log.Lines));
    }
}

/// <summary>PREMO stand-in on one loopback port: answers SRCH over UDP; over TCP echoes, then sends TAIL after EOF.</summary>
internal sealed class FakePremo : IDisposable
{
    public static readonly byte[] Answer = [.. "RESP"u8, 1, 4, 92, 1, 0, 0, 1, 2, 3, 4, 5, 6, .. new byte[128], .. "NPXS01003_00"u8];

    private readonly TcpListener _tcp;
    private readonly Socket _udp;
    private readonly CancellationTokenSource _cts = new();
    private int _accepts, _searches;

    private FakePremo(TcpListener tcp, Socket udp)
    {
        _tcp = tcp;
        _udp = udp;
        EndPoint = (IPEndPoint)tcp.LocalEndpoint;
    }

    public IPEndPoint EndPoint { get; }
    public int TcpAccepts => Volatile.Read(ref _accepts);
    public int Searches => Volatile.Read(ref _searches);

    /// <summary>
    /// Takes one random port number for both UDP and TCP. Ephemeral ports are handed out consecutively, and
    /// Windows reserves whole ranges for one protocol only (Hyper-V and WinNAT), so "UDP on the TCP port"
    /// retried on the next ephemeral port can fail many times in a row.
    /// </summary>
    public static FakePremo Start()
    {
        for (int attempt = 0; ; attempt++)
        {
            int port = Random.Shared.Next(20000, 60000);
            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var tcp = new TcpListener(IPAddress.Loopback, port);
            try
            {
                udp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                tcp.Start();
            }
            catch (SocketException) when (attempt < 500)
            {
                udp.Dispose();
                tcp.Stop();
                continue;
            }
            var premo = new FakePremo(tcp, udp);
            _ = Task.Run(premo.AcceptLoopAsync);
            _ = Task.Run(premo.SearchLoopAsync);
            return premo;
        }
    }

    private async Task SearchLoopAsync()
    {
        var buffer = new byte[64];
        try
        {
            while (true)
            {
                SocketReceiveFromResult r = await _udp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);
                if (!buffer.AsSpan(0, r.ReceivedBytes).StartsWith("SRCH"u8)) continue;
                Interlocked.Increment(ref _searches);
                await _udp.SendToAsync(Answer, SocketFlags.None, r.RemoteEndPoint, _cts.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                Socket s = await _tcp.AcceptSocketAsync(_cts.Token);
                Interlocked.Increment(ref _accepts);
                _ = Task.Run(() => EchoAsync(s));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task EchoAsync(Socket s)
    {
        using (s)
        {
            var buffer = new byte[16 * 1024];
            try
            {
                int n;
                while ((n = await s.ReceiveAsync(buffer, SocketFlags.None, _cts.Token)) > 0)
                    await s.SendAsync(buffer.AsMemory(0, n), SocketFlags.None, _cts.Token);
                await s.SendAsync("TAIL"u8.ToArray(), SocketFlags.None, _cts.Token);
                s.Shutdown(SocketShutdown.Both);
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException) { }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _tcp.Stop();
        _udp.Dispose();
        _cts.Dispose();
    }
}

public sealed class WanSetupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psprsp-wan-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void ExportCreatesTheKeyOnceAndWritesTheSameKeyForThePsp()
    {
        HostConfig config = HostConfig.Load(Path.Combine(_root, "config"));
        string psp = Directory.CreateDirectory(Path.Combine(_root, "psp")).FullName;
        string bundled = Directory.CreateDirectory(Path.Combine(_root, "bundled")).FullName;
        File.WriteAllText(Path.Combine(bundled, "premo_direct.prx"), "x");
        File.WriteAllText(Path.Combine(bundled, "roots.pem"), "y");

        WanExportResult first = WanSetup.Export(config, WanTarget.Funnel(" MyPC.Tail1234.TS.NET. "), psp, PspDevice.Ms0, bundled);
        string wanTxt = Path.Combine(psp, WanSetup.PspRelativeDirectory, WanSetup.PspConfigFileName);
        string[] lines = File.ReadAllText(wanTxt).Split('\n');
        byte[]? key = WanSetup.LoadToken(config);

        Assert.True(first.NewKey);
        Assert.Equal(["mypc.tail1234.ts.net", WanGateway.FormatToken(key!), "443", ""], lines);
        Assert.Equal(["premo_direct.prx", "roots.pem"], first.Copied);
        Assert.Equal(["premo_wan.prx"], first.Missing);
        Assert.Equal(PluginLineChange.Added, first.Plugins.Change);
        Assert.Equal("vsh, ms0:/seplugins/premo_direct/premo_direct.prx, on\r\n", File.ReadAllText(Path.Combine(psp, "SEPLUGINS", "PLUGINS.TXT")));

        WanExportResult second = WanSetup.Export(config, WanTarget.Funnel("mypc.tail1234.ts.net"), psp, PspDevice.Ef0, bundled);
        Assert.False(second.NewKey);
        Assert.Equal(key, WanSetup.LoadToken(config));
        Assert.Equal(PluginLineChange.Enabled, second.Plugins.Change);
        Assert.Equal("vsh, ef0:/seplugins/premo_direct/premo_direct.prx, on\r\n", File.ReadAllText(Path.Combine(psp, "SEPLUGINS", "PLUGINS.TXT")));
    }

    [Fact]
    public void SelfHostedExportPinsThePcsCertificateAndFunnelRemovesThePinAgain()
    {
        HostConfig config = HostConfig.Load(Path.Combine(_root, "config"));
        config.Wan.PublicHost = " PSP.Example.COM ";
        config.Wan.PublicPort = 7000;
        string psp = Directory.CreateDirectory(Path.Combine(_root, "psp")).FullName;
        string bundled = Directory.CreateDirectory(Path.Combine(_root, "bundled")).FullName;
        string directory = Path.Combine(psp, WanSetup.PspRelativeDirectory);

        WanSetup.Export(config, WanSetup.SelfHostedTarget(config), psp, PspDevice.Ef0, bundled);

        string[] lines = File.ReadAllText(Path.Combine(directory, WanSetup.PspConfigFileName)).Split('\n');
        Assert.Equal(["psp.example.com", WanGateway.FormatToken(WanSetup.LoadToken(config)!), "7000", WanSetup.CertificateName, ""], lines);
        using X509Certificate2 pc = WanSetup.EnsureCertificate(config);
        Assert.True(pc.HasPrivateKey);
        Assert.Equal(pc.RawData, X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(directory, WanSetup.PspCertificateFileName))).RawData);

        WanSetup.Export(config, WanTarget.Funnel("mypc.tail1234.ts.net"), psp, PspDevice.Ef0, bundled);
        Assert.False(File.Exists(Path.Combine(directory, WanSetup.PspCertificateFileName)), "with pc.pem the PSP would refuse Funnel's certificate");
    }

    [Fact]
    public void ThePcsCertificateIsMadeOnceForTheNameThePspChecks()
    {
        HostConfig config = HostConfig.Load(Path.Combine(_root, "config"));
        using X509Certificate2 first = WanSetup.EnsureCertificate(config);
        using X509Certificate2 again = WanSetup.EnsureCertificate(config);

        Assert.Equal(first.RawData, again.RawData);
        Assert.Equal(WanSetup.CertificateName, first.GetNameInfo(X509NameType.DnsName, forIssuer: false));
        Assert.NotNull(first.GetECDsaPublicKey());
        Assert.Contains(first.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>(),
            o => o.Value == "1.3.6.1.5.5.7.3.1");
    }

    [Theory]
    [InlineData("psp.example.com", true)]
    [InlineData("203.0.113.7", true)]
    [InlineData("frp-cn1.example.net", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("203.0.113", false)]
    [InlineData("http://psp.example.com", false)]
    [InlineData("psp.example.com:7000", false)]
    [InlineData("psp_example.com", false)]
    [InlineData("", false)]
    public void ServerAddresses(string host, bool valid) => Assert.Equal(valid, WanSetup.IsServerAddress(host));

    [Fact]
    public void DamagedKeyFileIsReported()
    {
        HostConfig config = HostConfig.Load(Path.Combine(_root, "config"));
        File.WriteAllText(WanSetup.KeyPath(config), "not a key");
        Assert.Throws<InvalidDataException>(() => WanSetup.LoadToken(config));
    }

    [Fact]
    public void AnOldSelfHostedConfigLoadsAsTheTunnelModeWithUpnpOn()
    {
        string directory = Directory.CreateDirectory(Path.Combine(_root, "config")).FullName;
        File.WriteAllText(Path.Combine(directory, HostConfig.FileName),
            """{ "wan": { "mode": "SelfHosted", "publicHost": "frp.example.com", "publicPort": 7000, "listenPort": 19295 } }""");

        WanConfig wan = HostConfig.Load(directory).Wan;

        Assert.Equal(WanMode.SelfHosted, wan.Mode);
        Assert.Equal("frp.example.com", wan.PublicHost);
        Assert.Equal(7000, wan.PublicPort);
        Assert.True(wan.Upnp);
    }

    [Fact]
    public void ThePublicAddressModeIsSavedAndLoadedByName()
    {
        HostConfig config = HostConfig.Load(Path.Combine(_root, "config"));
        config.Wan = new WanConfig { Mode = WanMode.PublicAddress, PublicHost = "203.0.113.7", PublicPort = 19295, Upnp = false };
        config.Save();

        Assert.Contains("\"PublicAddress\"", File.ReadAllText(config.FilePath));
        WanConfig wan = HostConfig.Load(config.ConfigDirectory).Wan;
        Assert.Equal(WanMode.PublicAddress, wan.Mode);
        Assert.False(wan.Upnp);
    }

    [Theory]
    [InlineData("mypc.tail1234.ts.net", true)]
    [InlineData("my-pc.tail-1234.ts.net", true)]
    [InlineData("ts.net", false)]
    [InlineData("mypc.ts.net.evil.com", false)]
    [InlineData("-mypc.tail1234.ts.net", false)]
    [InlineData("my_pc.tail1234.ts.net", false)]
    [InlineData("mypc..ts.net", false)]
    public void FunnelNames(string name, bool valid) => Assert.Equal(valid, WanSetup.IsFunnelName(name));
}
