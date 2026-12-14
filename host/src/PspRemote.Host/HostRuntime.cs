using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Nefarius.ViGEm.Client;
using PspRemote.Premo;

namespace PspRemote.Host;

internal enum VideoSourceKind { Desktop, Test }

/// <param name="Interactive">Tray mode: dialogs are allowed.</param>
internal sealed record RuntimeOptions(VideoSourceKind Source, bool NoPad, bool NoSteam, int Port, bool Interactive);

/// <summary>The running host: discovery responder, PREMO server, capture sources and the virtual pad.</summary>
internal sealed class HostRuntime : IAsyncDisposable
{
    private readonly HostConfig _config;
    private readonly HostLog _log;
    private readonly RuntimeOptions _options;
    private readonly PremoOptions _premo;
    private readonly ViGEmClient? _vigem;
    private readonly ViGEmPadSink _pad;
    private readonly IVideoSource _video;
    private readonly IAudioSource _audio;
    private readonly DiscoveryResponder _discovery;
    private readonly PremoHttpServer _server;
    private WanGateway? _wan;     // behind Tailscale Funnel: plain, on loopback
    private WanGateway? _wanOwn;  // self-hosted route: the gateway's own TLS, on every address
    private readonly object _wanGate = new();
    private readonly ExecutionStateKeeper _executionState = new();
    private readonly object _screenGate = new();
    private SessionScreen? _screen;
    private SessionSpeaker? _speaker;
    private bool _bigPictureOpened;
    private LinkProbe? _probe;
    private readonly object _probeGate = new();
    private readonly CancellationTokenSource _shutdown = new();

    public HostRuntime(HostConfig config, HostLog log, string ffmpegPath, RuntimeOptions options)
    {
        _config = config;
        _log = log;
        _options = options;
        _premo = config.ToPremoOptions();

        _vigem = options.NoPad ? null : ViGEmCheck.TryCreateClient(options.Interactive, log);
        _pad = new ViGEmPadSink(_vigem, () => _config.Pad, () => _config.ShiftLayer, log);
        _video = options.Source == VideoSourceKind.Test
            ? new TestPatternVideoSource(ffmpegPath, config.Compat.VideoAud, log)
            : new FfmpegVideoSource(ffmpegPath, CaptureDevice, config.Compat.VideoAud, log);
        _audio = options.Source == VideoSourceKind.Test
            ? new SilentAudioSource(ffmpegPath, log)
            : new WasapiAacAudioSource(ffmpegPath, () => _config.Compat.AudioViaFfmpeg, () => _config.AudioBitrateKbps * 1000,
                () => _config.AudioIgnoresPcVolume, CaptureSpeaker, log);
        _discovery = new DiscoveryResponder(_premo, log, options.Port);
        _server = new PremoHttpServer(_premo, _video, _audio, _pad, log, options.Port);

        SessionManager sessions = _server.Sessions;
        sessions.SessionCreated += OnSessionCreated;
        sessions.SessionStarted += OnSessionStarted;
        sessions.VideoAuthenticated += OnVideoAuthenticated;
        sessions.SessionChanged += _ => StatusChanged?.Invoke();
        sessions.SessionEnded += OnSessionEnded;
        _discovery.Searched += Probe;
    }

    /// <summary>Raised on a worker thread whenever <see cref="GetStatus"/> would return something new.</summary>
    public event Action? StatusChanged;

    /// <summary>Raised on a worker thread with a one-line message (Chinese) worth a tray balloon.</summary>
    public event Action<string>? Notice;

    public bool PadAvailable => _pad.Available;

    public bool Connected => _server.Sessions.Current is not null;

    /// <summary>Binds TCP and UDP and starts serving.</summary>
    /// <exception cref="SocketException">The port is in use.</exception>
    public void Start()
    {
        if (_options.Source == VideoSourceKind.Desktop) SessionSpeaker.RecoverAfterCrash(StateDirectory, _log);
        _server.Start();
        _discovery.Start();
        if (EnsureWanGateway() && _config.Wan is { Mode: WanMode.PublicAddress, Upnp: true, PublicPort: > 0 }) _ = Task.Run(RenewPortMappingAsync);
        _log.Info($"host: listening on TCP {_server.Port} and UDP {_discovery.Port} as \"{_config.Nickname}\" (MAC {_config.HostMac}), " +
            $"source {_options.Source.ToString().ToLowerInvariant()}, pad {(_pad.Available ? "on" : "off")}");
        _ = Task.Run(WarmUpAsync);
    }

    /// <summary>Applies a new video bitrate limit; a running stream follows within a second.</summary>
    public void SetMaxBitrateKbps(int kbps) => _premo.MaxBitrateBps = kbps * 1000;

    public void SetAdaptiveBitrate(bool enabled) => _premo.AdaptiveBitrate = enabled;

    /// <summary>Low-latency mode applies from the next audio stream (the next connection).</summary>
    public void SetLowLatency(bool enabled) => _premo.AudioLeadMs = enabled ? HostConfig.LowLatencyAudioLeadMs : 0;

    /// <summary>Tray status line.</summary>
    public string GetStatus()
    {
        PremoSession? s = _server.Sessions.Current;
        if (s is null) return L.T("空闲", "Idle");
        VideoParams v = s.Video;
        string psp = s.PspMac is { } mac ? "PSP " + string.Join(':', mac.Select(b => b.ToString("X2"))) : L.T("PSP 认证中", "PSP authenticating");
        return L.T($"已连接：{psp}，{v.BitrateBps / 1000} kbps，{v.FpsText} fps", $"Connected: {psp}, {v.BitrateBps / 1000} kbps, {v.FpsText} fps");
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _discovery.Dispose();
        if (_wan is not null) await _wan.DisposeAsync().ConfigureAwait(false);
        if (_wanOwn is not null) await _wanOwn.DisposeAsync().ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
        await _video.DisposeAsync().ConfigureAwait(false);
        await _audio.DisposeAsync().ConfigureAwait(false);
        _pad.Dispose();
        _vigem?.Dispose();
        StopProbe();
        StopSpeaker();
        CloseScreen();
        _executionState.Dispose();
        _log.Info("host: stopped");
    }

    private async Task WarmUpAsync()
    {
        try
        {
            await _server.WarmUpAsync(_shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _log.Info($"host: encoder warm-up failed (sessions will be refused until it works): {e.Message}");
        }
    }

    /// <summary>Routers forget UPnP mappings when they restart: map the public port again, in the background.</summary>
    private async Task RenewPortMappingAsync()
    {
        try
        {
            UpnpMapResult result = await Upnp.AddPortMappingAsync(null, _config.Wan.PublicPort, _config.Wan.ListenPort, _log, _shutdown.Token).ConfigureAwait(false);
            if (result.Outcome == UpnpMapOutcome.NoRouter)
                _log.Info($"upnp: no router answered at startup; TCP {_config.Wan.PublicPort} must be forwarded to this PC by hand");
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Opens the WAN gateways (docs/09-wan.md) if a key exists: the loopback one for Tailscale Funnel always, and in
    /// tunnel and public address modes the one with its own TLS on every address (docs/10-self-hosted.md), restarted
    /// when its port changed and closed when the mode is Funnel again. Failing is not fatal: the PSP can still connect
    /// over the local network.
    /// </summary>
    /// <returns>True when the gateway of the configured mode is listening.</returns>
    public bool EnsureWanGateway()
    {
        lock (_wanGate)
        {
            byte[]? token;
            try
            {
                token = WanSetup.LoadToken(_config);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                _log.Info($"wan: {e.Message}");
                return false;
            }
            if (token is null) return false;
            try
            {
                _wan ??= StartGateway(token, new IPEndPoint(IPAddress.Loopback, WanGateway.DefaultPort), null,
                    $"for Tailscale Funnel ({WanSetup.FunnelCommand})");

                bool own = _config.Wan.Mode is WanMode.SelfHosted or WanMode.PublicAddress;
                if (_wanOwn is not null && (!own || _wanOwn.Port != _config.Wan.ListenPort))
                {
                    _ = _wanOwn.DisposeAsync().AsTask(); // its listener closes at once; open streams finish in the background
                    _wanOwn = null;
                    _log.Info("wan: self-hosted gateway closed");
                }
                if (own && _wanOwn is null)
                {
                    X509Certificate2 certificate;
                    try
                    {
                        certificate = WanSetup.EnsureCertificate(_config);
                    }
                    catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
                    {
                        _log.Info($"wan: the PC's certificate is unusable ({e.Message}); delete {WanSetup.CertificatePath(_config)} and import to the PSP again");
                        return false;
                    }
                    _wanOwn = StartGateway(token, new IPEndPoint(IPAddress.Any, _config.Wan.ListenPort), certificate,
                        $"with its own TLS for {_config.Wan.PublicHost}:{_config.Wan.PublicPort} (certificate {WanSetup.Fingerprint(certificate)})");
                    if (_wanOwn is null) certificate.Dispose();
                }
                return own ? _wanOwn is not null : _wan is not null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(token);
            }
        }
    }

    private WanGateway? StartGateway(byte[] token, IPEndPoint listen, X509Certificate2? certificate, string what)
    {
        var gateway = new WanGateway(token, listen, new IPEndPoint(IPAddress.Loopback, _options.Port), _log, certificate);
        try
        {
            gateway.Start();
        }
        catch (SocketException e)
        {
            _log.Info($"wan: cannot listen on {listen} ({e.SocketErrorCode}); this way in is off");
            return null;
        }
        _log.Info($"wan: gateway on {listen.Address}:{gateway.Port} {what}");
        return gateway;
    }

    /// <summary>The Funnel gateway is listening.</summary>
    public bool WanGatewayRunning
    {
        get { lock (_wanGate) return _wan is not null; }
    }

    /// <summary>The port of the gateway with its own TLS (tunnel / public address), or null when it is not listening.</summary>
    public int? SelfHostedGatewayPort
    {
        get { lock (_wanGate) return _wanOwn?.Port; }
    }

    /// <summary>Monitor the video source captures: the session's virtual monitor, else the configured one.</summary>
    private string? CaptureDevice()
    {
        lock (_screenGate) return _screen?.DeviceName ?? DisplayModes.MonitorDevice(_config.MonitorIndex);
    }

    /// <summary>Where state that must survive a crash of the host is kept: next to config.json.</summary>
    private string StateDirectory => Path.GetDirectoryName(_config.FilePath)!;

    /// <summary>Playback device the audio source captures: the session's virtual speaker, else (null) the default device.</summary>
    private string? CaptureSpeaker()
    {
        lock (_screenGate) return _speaker?.DeviceId;
    }

    /// <summary>Runs before the session response, so sound and capture start on the virtual speaker and the virtual monitor.</summary>
    private void OnSessionCreated(PremoSession s)
    {
        if (_options.Source != VideoSourceKind.Desktop) return;
        if (_config.VirtualSpeaker)
        {
            lock (_screenGate) _speaker ??= SessionSpeaker.TryStart(StateDirectory, _log); // a reconnect keeps it
        }
        if (!_config.Display.Virtual) return;
        SessionScreen? screen;
        lock (_screenGate)
        {
            if (_screen is not null) return; // a reconnect replaces the session but keeps the monitor
            screen = _screen = SessionScreen.TryStart(_config.Display, _log, OnVirtualMonitorLate, text => Notice?.Invoke(text));
        }
        if (screen is null)
        {
            Notice?.Invoke(VirtualDisplay.DriverInstalled
                ? L.T("虚拟显示器没有创建成功（详见日志），这次直接采集你的显示器。", "The virtual display could not be created (see the log); capturing your monitor directly this time.")
                : L.T("没有安装虚拟显示器驱动，这次直接采集你的显示器。托盘菜单「虚拟显示器」里可以安装。", "The virtual display driver is not installed; capturing your monitor directly this time. You can install it from the tray menu \"Virtual display\"."));
        }
    }

    /// <summary>The virtual monitor came up after the stream had started on the capture monitor: restart the capture on it.</summary>
    private void OnVirtualMonitorLate()
    {
        if (_server.Sessions.Current is { } session)
            _server.Sessions.RestartVideo(session, session.Video.BitrateBps, "the virtual monitor is ready");
    }

    private void OnSessionStarted(PremoSession s)
    {
        _log.BeginSessionLog();
        _log.Info($"session {s.IdText}: started for {s.Remote}");
        if (s.Remote is { } remote) Probe(remote);
        _executionState.SetAwake(true);
        StatusChanged?.Invoke();
    }

    private void OnVideoAuthenticated(PremoSession s)
    {
        StatusChanged?.Invoke();
        if (_options.NoSteam) return;
        SessionScreen? screen;
        lock (_screenGate) screen = _screen;
        if (SteamLauncher.ShowGameOrBigPicture(_config.LaunchBigPicture, screen, _log)) _bigPictureOpened = true;
    }

    private void OnSessionEnded(PremoSession s)
    {
        // A replaced session ends after its successor became current; that one keeps the host awake.
        if (_server.Sessions.Current is null)
        {
            StopProbe();
            StopSpeaker();
            CloseScreen();
            _executionState.SetAwake(false);
            _log.EndSessionLog();
        }
        StatusChanged?.Invoke();
    }

    /// <summary>
    /// Starts measuring the link to the PSP, or keeps a running measurement going. Called when the PSP
    /// searches for the host (usually well before it connects) and again when the session starts.
    /// </summary>
    private void Probe(System.Net.IPAddress psp)
    {
        if (System.Net.IPAddress.IsLoopback(psp)) return;
        lock (_probeGate)
        {
            if (_shutdown.IsCancellationRequested) return;
            if (_probe is { Running: true } running && running.Target.Equals(psp))
            {
                running.StillWanted();
                return;
            }
            _probe?.Dispose();
            _probe = new LinkProbe(psp, _log, () => _server.Sessions.Current is not null);
        }
    }

    private void StopProbe()
    {
        lock (_probeGate)
        {
            _probe?.Dispose();
            _probe = null;
        }
    }

    private void StopSpeaker()
    {
        SessionSpeaker? speaker;
        lock (_screenGate)
        {
            speaker = _speaker;
            _speaker = null;
        }
        speaker?.Dispose();
    }

    private void CloseScreen()
    {
        SessionScreen? screen;
        bool closeBigPicture;
        lock (_screenGate)
        {
            screen = _screen;
            _screen = null;
            closeBigPicture = _bigPictureOpened;
            _bigPictureOpened = false;
        }
        screen?.Close(closeBigPicture);
    }
}
