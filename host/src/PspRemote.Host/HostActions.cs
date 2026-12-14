using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PspRemote.Host;

/// <summary>
/// What the main window can do: change a setting (applied, logged and saved), install drivers, export files,
/// set up access over the internet. Dialogs are owned by the window that asked.
/// </summary>
internal sealed class HostActions
{
    public static readonly int[] QualityChoicesKbps = [512, 768, 1024];
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PublicReportLifetime = TimeSpan.FromMinutes(2);

    private readonly HostConfig _config;
    private readonly HostLog _log;
    private readonly HostRuntime _runtime;
    private readonly string _ffmpegPath;
    private readonly bool _noPad;
    private readonly Action<string> _notify;
    private readonly SynchronizationContext _ui;
    private PublicAddressReport? _publicReport; // the last public address detection, touched on the UI thread only
    private DateTime _publicReportTime;
    private Task<PublicAddressReport>? _probing;

    /// <param name="notify">Shows a short message as a tray balloon.</param>
    public HostActions(HostConfig config, HostLog log, HostRuntime runtime, string ffmpegPath, bool noPad, Action<string> notify)
    {
        _config = config;
        _log = log;
        _runtime = runtime;
        _ffmpegPath = ffmpegPath;
        _noPad = noPad;
        _notify = notify;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    }

    public HostConfig Config => _config;
    public HostRuntime Runtime => _runtime;
    public string LogDirectory => _log.LogDirectory;
    public bool WanBusy { get; private set; }

    // ---------------------------------------------------------------- picture

    public void SetQuality(int kbps)
    {
        _config.MaxBitrateKbps = kbps;
        _runtime.SetMaxBitrateKbps(kbps);
        _log.Info($"config: video bitrate limit set to {kbps} kbps");
        Save();
    }

    public void SetAdaptiveBitrate(bool on)
    {
        _config.AdaptiveBitrate = on;
        _runtime.SetAdaptiveBitrate(on);
        _log.Info($"config: adaptive bitrate {(on ? "on" : "off")}");
        Save();
    }

    public void SetLowLatency(bool on)
    {
        _config.LowLatency = on;
        _runtime.SetLowLatency(on);
        _log.Info($"config: low-latency mode {(on ? "on" : "off")}; used from the next connection");
        Save();
    }

    public void SetBigPicture(bool on)
    {
        _config.LaunchBigPicture = on;
        Save();
    }

    public void SetMonitor(int index)
    {
        _config.MonitorIndex = index;
        _log.Info($"config: capture monitor set to {index}; used from the next encoder start");
        Save();
    }

    /// <summary>Settings apply from the next connection; the object is replaced because session threads read it without a lock.</summary>
    public void UpdateDisplay(Action<DisplayConfig> change, string description)
    {
        DisplayConfig current = _config.Display;
        var updated = new DisplayConfig
        {
            Virtual = current.Virtual,
            Width = current.Width,
            Height = current.Height,
            RefreshRate = current.RefreshRate,
            MoveGameWindows = current.MoveGameWindows,
            MakePrimary = current.MakePrimary,
        };
        change(updated);
        _config.Display = updated;
        _log.Info($"config: {description}; used from the next connection");
        Save();
    }

    public async Task RunDisplayDriverCommandAsync(IWin32Window owner, bool install)
    {
        string question = install
            ? L.T("将安装 SudoVDA 虚拟显示器驱动（开源，Apollo/Sunshine 也在用）。\n\n" +
              "它是自签名驱动：安装时会把它的证书（CN=sudovda@su.mk）加入本机「受信任的根证书颁发机构」和「受信任的发布者」。\n" +
              "以后可以在这里卸载，卸载会同时删除这张证书。\n\n接下来会弹出一次管理员权限确认。继续吗？",
              "This installs the SudoVDA virtual display driver (open source, also used by Apollo/Sunshine).\n\n" +
              "It is a self-signed driver: installing it adds its certificate (CN=sudovda@su.mk) to this PC's \"Trusted Root Certification Authorities\" and \"Trusted Publishers\".\n" +
              "You can uninstall it here later, which also removes the certificate.\n\nAn administrator prompt will appear next. Continue?")
            : L.T("将卸载 SudoVDA 虚拟显示器驱动并删除它的证书。\n\n如果你还装了 Apollo，它的虚拟显示器也会一起失效。继续吗？",
              "This uninstalls the SudoVDA virtual display driver and removes its certificate.\n\nIf you also use Apollo, its virtual display will stop working too. Continue?");
        if (!Ask(owner, question)) return;

        string argument = install ? VirtualDisplayDriver.InstallArgument : VirtualDisplayDriver.UninstallArgument;
        (int, string)? result = await Task.Run(() => VirtualDisplayDriver.RunElevated(argument));
        if (result is not (int code, string output))
        {
            _log.Info($"vdisplay: {argument} declined at the UAC prompt");
            return;
        }
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            _log.Info($"vdisplay: {line}");
        _log.Info($"vdisplay: {argument} exited with {code}");
        string done = install
            ? L.T("虚拟显示器驱动已安装，下次 PSP 连接时就会使用。", "Virtual display driver installed. It will be used the next time the PSP connects.")
            : L.T("虚拟显示器驱动已卸载。", "Virtual display driver uninstalled.");
        string failed = install
            ? L.T($"驱动安装失败（代码 {code}），详情见日志。", $"Driver installation failed (code {code}). See the log for details.")
            : L.T($"驱动卸载失败（代码 {code}），详情见日志。", $"Driver uninstallation failed (code {code}). See the log for details.");
        if (code == 0) Info(owner, done);
        else Warn(owner, failed);
    }

    // ---------------------------------------------------------------- sound

    public void SetVirtualSpeaker(bool on)
    {
        _config.VirtualSpeaker = on;
        _log.Info($"config: virtual speaker {(on ? "on" : "off")}; used from the next connection");
        Save();
    }

    public void SetAudioViaFfmpeg(bool on)
    {
        _config.Compat.AudioViaFfmpeg = on;
        _log.Info($"config: audio via ffmpeg {(on ? "on" : "off")}; used from the next connection");
        Save();
    }

    public async Task InstallVirtualSpeakerAsync(IWin32Window owner)
    {
        string question = L.T(
            "将安装 Steam 自带的虚拟扬声器「Steam Streaming Speakers」（Valve 签名的驱动，Steam 自己的远程畅玩也用它）。\n\n" +
            "安装后 Windows 的播放设备列表里会多出它；本程序只在 PSP 连接期间把它设成默认播放设备，断开后改回原来的设备。\n\n" +
            "接下来会弹出一次管理员权限确认。继续吗？",
            "This installs Steam's virtual speaker \"Steam Streaming Speakers\" (a Valve-signed driver, also used by Steam Remote Play).\n\n" +
            "It will appear in Windows' playback devices. This app makes it the default only while the PSP is connected and switches back afterwards.\n\n" +
            "An administrator prompt will appear next. Continue?");
        if (!Ask(owner, question)) return;

        (int, string)? result = await Task.Run(() => VirtualDisplayDriver.RunElevated(VirtualSpeakerDriver.InstallArgument));
        if (result is not (int code, string output))
        {
            _log.Info("speaker: installation declined at the UAC prompt");
            return;
        }
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            _log.Info($"speaker: {line}");
        _log.Info($"speaker: installation exited with {code}");
        if (code == 0) Info(owner, L.T("虚拟扬声器已安装，下次 PSP 连接时就会使用。", "Virtual speaker installed. It will be used the next time the PSP connects."));
        else Warn(owner, L.T($"虚拟扬声器安装失败（代码 {code}），详情见日志。连接时会继续采集电脑自己的扬声器。",
            $"Virtual speaker installation failed (code {code}). See the log for details. The PC's own speakers will still be captured."));
    }

    // ---------------------------------------------------------------- controller

    public void SetPadType(PadType type)
    {
        if (_config.Pad.Type == type) return;
        PadConfig updated = _config.Pad.Clone();
        updated.Type = type;
        _config.Pad = updated;
        _log.Info($"config: virtual controller type set to {type}; used from the next connection");
        Save();
        if (_runtime.Connected) _notify(L.T("手柄类型会在下次连接时生效。", "The controller type takes effect on the next connection."));
    }

    /// <summary>○ confirms and ✕ cancels (the two buttons swapped) when <paramref name="on"/>.</summary>
    public void SetCircleConfirms(bool on)
    {
        if (_config.Pad.CircleConfirms == on) return;
        PadConfig updated = _config.Pad.Clone();
        updated.SwapCrossAndCircle();
        _config.Pad = updated; // the map is read on every pad state: takes effect at once
        _log.Info($"config: ✕ now sends {updated.Map[PspInput.Cross]}, ○ sends {updated.Map[PspInput.Circle]}");
        Save();
    }

    public void SetShiftLayer(bool on)
    {
        _config.ShiftLayer = on;
        Save();
    }

    public void EditPadMapping(IWin32Window owner)
    {
        using var form = new PadMappingForm(_config.Pad);
        if (form.ShowDialog(owner) != DialogResult.OK) return;
        // Replace the whole object: the pad thread reads it without a lock.
        _config.Pad = form.Result;
        _log.Info("config: button map changed: " + string.Join(", ", _config.Pad.Map.Select(kv => $"{kv.Key}->{kv.Value}")) +
            "; with SELECT: " + string.Join(", ", _config.Pad.ShiftMap.Select(kv => $"{kv.Key}->{kv.Value}")));
        Save();
    }

    // ---------------------------------------------------------------- pairing, diagnostics, start-up

    public void ExportPairing(IWin32Window owner)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = L.T("选择 PSP 的盘符（Memory Stick 的根目录；PSP Go 选主机内存的盘符）", "Choose the PSP drive (the Memory Stick root; on PSP Go, the System Storage drive)"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK) return;
        try
        {
            PairingExportResult result = new PairingExporter(_config).Export(dialog.SelectedPath);
            _log.Info($"pairing: exported to {result.Directory} (EBOOT.PBP {(result.EbootCopied ? "copied" : "MISSING")})");
            if (result.EbootCopied)
                Info(owner, L.T($"配对文件已写入：\n{result.Directory}\n\n接下来在 PSP 上退出 USB 连接，到「游戏」→「Memory Stick」（PSP Go 选「主机内存」）运行 PSP Remote Pair，按 ✕ 写入配对信息。",
                    $"Pairing files written to:\n{result.Directory}\n\nNow exit USB Connection on the PSP, go to \"Game\" → \"Memory Stick\" (on PSP Go, \"System Storage\"), run PSP Remote Pair and press ✕ to write the pairing data."));
            else
                Warn(owner, L.T($"只写入了 pair.dat：\n{result.Directory}\n\n随包的 PSP 配对程序不存在：\n{result.BundledEbootPath}\n\n请把发布包里的 EBOOT.PBP 手动复制到上面的目录，否则 PSP 上看不到 PSP Remote Pair。",
                    $"Only pair.dat was written:\n{result.Directory}\n\nThe bundled PSP pairing app is missing:\n{result.BundledEbootPath}\n\nCopy EBOOT.PBP from the release package into the folder above, or PSP Remote Pair won't show up on the PSP."));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Info($"pairing: export to {dialog.SelectedPath} failed: {e.Message}");
            Error(owner, L.T($"写入失败：{e.Message}\n\n请确认选的是 PSP 的盘符，并且 Memory Stick 没有写保护。",
                $"Write failed: {e.Message}\n\nMake sure you chose the PSP drive and the Memory Stick isn't write-protected."));
        }
    }

    /// <returns>False when the setting could not be changed.</returns>
    public bool SetAutoStart(IWin32Window owner, bool on)
    {
        try
        {
            AutoStart.Set(on);
            _config.AutoStart = on;
            Save();
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            _log.Info($"config: cannot change the Run registry value: {e.Message}");
            Error(owner, L.T($"无法修改开机自启设置：{e.Message}", $"Can't change the start-with-Windows setting: {e.Message}"));
            return false;
        }
    }

    public async Task RunSelfTestAsync(IWin32Window owner)
    {
        var request = new SelfTestRequest(_config, _log.Scoped("selftest"), _ffmpegPath,
            VideoSourceKind.Test, CaptureAudio: false, _noPad, DumpDirectory: null);
        IReadOnlyList<SelfTestRow> rows = await Task.Run(() => SelfTest.RunAsync(request, CancellationToken.None));
        using var form = new SelfTestForm(rows);
        form.ShowDialog(owner);
    }

    public void OpenLogDirectory(IWin32Window owner)
    {
        try
        {
            using Process? explorer = Process.Start(new ProcessStartInfo(_log.LogDirectory) { UseShellExecute = true });
        }
        catch (Win32Exception e)
        {
            Error(owner, L.T($"打不开日志目录 {_log.LogDirectory}：{e.Message}", $"Can't open the log folder {_log.LogDirectory}: {e.Message}"));
        }
    }

    public void ExportDiagnostics(IWin32Window owner)
    {
        try
        {
            string zip = _log.ExportDiagnostics(_config, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            _log.Info($"diagnostics: written to {zip}");
            Info(owner, L.T($"诊断包已保存到桌面：\n{zip}\n\n其中的配置文件已去掉配对密钥。",
                $"Diagnostics package saved to the desktop:\n{zip}\n\nThe pairing key has been removed from the included config file."));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Info($"diagnostics: export failed: {e.Message}");
            Error(owner, L.T($"导出诊断包失败：{e.Message}", $"Failed to export diagnostics: {e.Message}"));
        }
    }

    // ---------------------------------------------------------------- access over the internet (docs/09-wan.md)

    /// <summary>One line for the window: whether Funnel forwards to the gateway. Never throws.</summary>
    public async Task<(string Text, bool Ok)> DescribeFunnelAsync()
    {
        string? cli = TailscaleFunnel.FindCli();
        if (cli is null) return (L.T("没有安装 Tailscale", "Tailscale is not installed"), false);
        try
        {
            (_, string json, _) = await TailscaleFunnel.RunAsync(cli, TailscaleFunnel.StatusArguments, null, CliTimeout);
            TailscaleStatus status = TailscaleFunnel.ParseStatus(json);
            if (!status.Running || status.DnsName is null) return (L.T($"Tailscale 没有登录（{status.BackendState}）", $"Tailscale is not signed in ({status.BackendState})"), false);
            (_, string funnel, _) = await TailscaleFunnel.RunAsync(cli, TailscaleFunnel.FunnelStatusArguments, null, CliTimeout);
            return TailscaleFunnel.ParseFunnel(funnel, status.DnsName, out string? other) switch
            {
                FunnelState.Ours => (L.T($"已开启：{status.DnsName}", $"On: {status.DnsName}"), true),
                FunnelState.OtherUse => (L.T($"未开启（443 端口在做别的：{other}）", $"Off (port 443 is used for something else: {other})"), false),
                _ => (L.T($"未开启（这台电脑的名字：{status.DnsName}）", $"Off (this PC's name: {status.DnsName})"), false),
            };
        }
        catch (Exception e) when (e is JsonException or TimeoutException or Win32Exception)
        {
            return (L.T($"查询失败：{e.Message}", $"Query failed: {e.Message}"), false);
        }
    }

    public async Task SetUpWanAsync(IWin32Window owner, bool enableFunnel)
    {
        if (WanBusy) return;
        WanBusy = true;
        try
        {
            string? cli = TailscaleFunnel.FindCli();
            if (cli is null)
            {
                if (Ask(owner, L.T("没有找到 Tailscale。经由互联网连接要靠它把这台电脑接到公网（家里不需要公网 IP）。\n\n打开 Tailscale 的下载页面吗？装好并登录后再点一次。",
                    "Tailscale was not found. Connecting via the internet uses it to put this PC on the internet (no public IP needed at home).\n\nOpen the Tailscale download page? Install it, sign in, then click again.")))
                    OpenUrl("https://tailscale.com/download/windows");
                return;
            }
            (_, string statusJson, string statusErrors) = await RunCliAsync(cli, TailscaleFunnel.StatusArguments, null, CliTimeout);
            TailscaleStatus status;
            try
            {
                status = TailscaleFunnel.ParseStatus(statusJson);
            }
            catch (JsonException)
            {
                throw new WanSetupError(L.T($"读不懂 tailscale status 的输出：{Shorten(statusJson + statusErrors)}", $"Can't understand the output of tailscale status: {Shorten(statusJson + statusErrors)}"));
            }
            if (!status.Running || status.DnsName is null)
            {
                Warn(owner, L.T($"Tailscale 没有在运行或者没有登录（状态：{status.BackendState}）。在任务栏的 Tailscale 图标里登录后再点一次。",
                    $"Tailscale isn't running or isn't signed in (state: {status.BackendState}). Sign in from the Tailscale icon in the taskbar, then click again."));
                return;
            }
            string name = status.DnsName;
            if (enableFunnel && !await EnableFunnelAsync(owner, cli, name, status.FunnelAllowed)) return;

            if (_config.Wan.Mode != WanMode.Funnel)
            {
                _config.Wan.Mode = WanMode.Funnel;
                _log.Info("config: access over the internet through Tailscale Funnel");
                Save();
            }
            var text = new StringBuilder();
            if (enableFunnel) text.AppendLine(L.T($"Funnel 已开启：{name}", $"Funnel is on: {name}"));
            CryptographicOperations.ZeroMemory(WanSetup.EnsureToken(_config, out _));
            text.AppendLine(GatewayLine(_runtime.EnsureWanGateway()));
            ExportToPsp(owner, WanTarget.Funnel(name), text, L.T("只导入到 PSP", "Import to PSP only"));
        }
        catch (WanSetupError e)
        {
            _log.Info($"wan: setup: {e.Message}");
            Warn(owner, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            _log.Info($"wan: setup: {e.Message}");
            Warn(owner, L.T($"写入失败：{e.Message}\n\n请确认 PSP 处于 USB 连接模式。", $"Write failed: {e.Message}\n\nMake sure the PSP is in USB Connection mode."));
        }
        finally
        {
            WanBusy = false;
        }
    }

    /// <summary>
    /// Saves the tunnel route (frp, SSH reverse tunnel, tunnel service; docs/10-self-hosted.md), opens the gateway with
    /// its own TLS, offers the firewall rule and imports the route and the PC's certificate to the PSP.
    /// </summary>
    public void SetUpSelfHosted(IWin32Window owner, string host, string publicPort, string listenPort)
    {
        if (WanBusy || !ReadRoute(owner, ref host, publicPort, listenPort, out int outside, out int listen)) return;
        WanBusy = true;
        try
        {
            WanTarget target = SaveRoute(WanMode.SelfHosted, host, outside, listen, _config.Wan.Upnp, "a TCP tunnel");
            var text = new StringBuilder();
            text.AppendLine(OwnGatewayLine(_runtime.EnsureWanGateway(), listen));
            if (Ask(owner, L.T($"在 Windows 防火墙里放行 TCP {listen} 吗？\n\n隧道客户端（frpc、ssh）装在这台电脑上、连的是 127.0.0.1:{listen} 时不需要；" +
                           "装在局域网里另一台设备（路由器、NAS）上时需要。",
                           $"Allow TCP {listen} through Windows Firewall?\n\nNot needed when the tunnel client (frpc, ssh) runs on this PC and connects to 127.0.0.1:{listen}; " +
                           "needed when it runs on another device on your network (router, NAS).")))
                text.AppendLine(FirewallLine(listen));
            ExportToPsp(owner, target, text, L.T("保存并导入到 PSP", "Save and import to PSP"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or CryptographicException)
        {
            _log.Info($"wan: tunnel setup: {e.Message}");
            Warn(owner, L.T($"没有完成：{e.Message}", $"Not completed: {e.Message}"));
        }
        finally
        {
            WanBusy = false;
        }
    }

    /// <summary>
    /// Whether this PC has a public IPv4 address (docs/10-self-hosted.md). A result from the last two minutes is reused
    /// unless <paramref name="again"/>; a detection already running is shared. Never throws.
    /// </summary>
    public Task<PublicAddressReport> ProbePublicAddressAsync(bool again)
    {
        if (_probing is { IsCompleted: false }) return _probing;
        if (!again && _publicReport is { } recent && DateTime.UtcNow - _publicReportTime < PublicReportLifetime) return Task.FromResult(recent);
        return _probing = ProbeAndKeepAsync();

        async Task<PublicAddressReport> ProbeAndKeepAsync()
        {
            PublicAddressReport report = await PublicAddressProbe.ProbeAsync(_log, CancellationToken.None);
            _publicReport = report;
            _publicReportTime = DateTime.UtcNow;
            return report;
        }
    }

    /// <summary>
    /// Saves the public address route (this PC or the router has a public IPv4), opens the gateway with its own TLS,
    /// maps the port on the router over UPnP when asked, offers the firewall rule and imports to the PSP.
    /// </summary>
    public async Task SetUpPublicAddressAsync(IWin32Window owner, string host, string publicPort, string listenPort, bool upnp)
    {
        if (WanBusy || !ReadRoute(owner, ref host, publicPort, listenPort, out int outside, out int listen)) return;
        WanBusy = true;
        try
        {
            PublicAddressReport report = await ProbePublicAddressAsync(again: false);
            bool privateHost = IPAddress.TryParse(host, out IPAddress? literal) && PublicAddressProbe.Classify(literal) != AddressKind.Public;
            if (privateHost && !Ask(owner, L.T($"{host} 不是公网地址（是局域网或运营商内部的地址），在外面连不到。仍然保存吗？",
                    $"{host} is not a public address (it is a local or carrier-internal one), so it can't be reached from outside. Save anyway?")))
                return;
            if (!privateHost && report.Verdict == PublicVerdict.BehindCgnat &&
                !Ask(owner, L.T($"检测结果：{report.Summary()}\n\n{report.Explanation()}\n\n这样保存的话在外面多半连不上。仍然保存吗？",
                    $"Detection: {report.Summary()}\n\n{report.Explanation()}\n\nSaved like this it most likely won't work from outside. Save anyway?")))
                return;

            WanConfig before = _config.Wan;
            int? stale = before is { Mode: WanMode.PublicAddress, Upnp: true, PublicPort: > 0 } && (!upnp || before.PublicPort != outside) ? before.PublicPort : null;
            WanTarget target = SaveRoute(WanMode.PublicAddress, host, outside, listen, upnp, "a public address");
            var text = new StringBuilder();
            text.AppendLine(OwnGatewayLine(_runtime.EnsureWanGateway(), listen));
            if (stale is int old) await Upnp.DeletePortMappingAsync(report.Router, old, _log, CancellationToken.None);
            text.AppendLine(upnp ? await MapPortAsync(report, outside, listen) : ForwardByHandLine(report, outside, listen));
            if (Ask(owner, L.T($"在 Windows 防火墙里放行 TCP {listen} 吗？\n\n公网地址方式是从外面直接连到这台电脑，需要放行（会弹出一次管理员确认）。",
                           $"Allow TCP {listen} through Windows Firewall?\n\nWith a public address, connections come straight to this PC from outside, so this is needed (one administrator prompt).")))
                text.AppendLine(FirewallLine(listen));
            ExportToPsp(owner, target, text, L.T("保存并导入到 PSP", "Save and import to PSP"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or CryptographicException)
        {
            _log.Info($"wan: public address setup: {e.Message}");
            Warn(owner, L.T($"没有完成：{e.Message}", $"Not completed: {e.Message}"));
        }
        finally
        {
            WanBusy = false;
        }
    }

    /// <summary>Maps the port over UPnP; a failure becomes a warning line with what to do by hand.</summary>
    private async Task<string> MapPortAsync(PublicAddressReport report, int outside, int listen)
    {
        if (report.Verdict == PublicVerdict.PcIsPublic)
            return L.T("这台电脑自己就有公网 IP，不需要在路由器上映射端口。", "This PC has a public IP itself; no router port mapping is needed.");
        UpnpMapResult result = await Upnp.AddPortMappingAsync(report.Router, outside, listen, _log, CancellationToken.None);
        string lan = (result.Gateway?.LocalAddress ?? report.LanAddress)?.ToString() ?? L.T("这台电脑", "this PC");
        return result.Outcome switch
        {
            UpnpMapOutcome.Ok => L.T($"已用 UPnP 在路由器上把 TCP {outside} 映射到 {lan}:{listen}（每次启动本程序会再映射一次）。",
                $"UPnP mapped TCP {outside} on the router to {lan}:{listen} (mapped again at every start of this app)."),
            UpnpMapOutcome.NoRouter => L.T($"注意：路由器没有回应 UPnP（没开或不支持）。请在路由器管理页面把 TCP {outside} 转发到 {lan}:{listen}。",
                $"Note: the router didn't answer UPnP (off or unsupported). Forward TCP {outside} to {lan}:{listen} on the router's admin page."),
            UpnpMapOutcome.Refused => L.T($"注意：路由器拒绝了 UPnP 映射（{result.Detail}），端口可能已被别的设备占用。请换一个公网端口，或在路由器管理页面把 TCP {outside} 转发到 {lan}:{listen}。",
                $"Note: the router refused the UPnP mapping ({result.Detail}); the port may be taken by another device. Choose another public port, or forward TCP {outside} to {lan}:{listen} on the router's admin page."),
            _ => L.T($"注意：UPnP 映射没有完成（{result.Detail}）。请在路由器管理页面把 TCP {outside} 转发到 {lan}:{listen}。",
                $"Note: the UPnP mapping didn't complete ({result.Detail}). Forward TCP {outside} to {lan}:{listen} on the router's admin page."),
        };
    }

    private static string ForwardByHandLine(PublicAddressReport report, int outside, int listen)
    {
        if (report.Verdict == PublicVerdict.PcIsPublic)
            return L.T("这台电脑自己就有公网 IP，不需要在路由器上转发端口。", "This PC has a public IP itself; no router port forwarding is needed.");
        string lan = report.LanAddress?.ToString() ?? L.T("这台电脑", "this PC");
        return L.T($"没有用 UPnP：请在路由器管理页面把 TCP {outside} 转发到 {lan}:{listen}。", $"UPnP is off: forward TCP {outside} to {lan}:{listen} on the router's admin page.");
    }

    /// <summary>Checks the three fields of a tunnel / public address route; warns and returns false when one is unusable.</summary>
    private static bool ReadRoute(IWin32Window owner, ref string host, string publicPort, string listenPort, out int outside, out int listen)
    {
        listen = 0;
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (!WanSetup.IsServerAddress(host))
        {
            outside = 0;
            Warn(owner, L.T("公网地址填域名（如 psp.example.com）或 IPv4 地址（如 203.0.113.7），不要带 http:// 和端口。",
                "Enter the public address as a domain (e.g. psp.example.com) or IPv4 address (e.g. 203.0.113.7), without http:// or a port."));
            return false;
        }
        if (!int.TryParse(publicPort.Trim(), out outside) || outside is < 1 or > 65535)
        {
            Warn(owner, L.T("公网端口填 1–65535 之间的数字：PSP 连的是服务器（或路由器）上的这个端口。",
                "Enter a public port from 1 to 65535: the port on the server (or router) that the PSP connects to."));
            return false;
        }
        if (!int.TryParse(listenPort.Trim(), out listen) || listen is < 1 or > 65535 ||
            listen == PspRemote.Premo.PremoOptions.DefaultPort || listen == PspRemote.Premo.WanGateway.DefaultPort)
        {
            Warn(owner, L.T($"本机端口填 1–65535 之间的数字，不能用 {PspRemote.Premo.PremoOptions.DefaultPort} 和 {PspRemote.Premo.WanGateway.DefaultPort}（本程序自己在用）。",
                $"Enter a local port from 1 to 65535, other than {PspRemote.Premo.PremoOptions.DefaultPort} and {PspRemote.Premo.WanGateway.DefaultPort} (used by this app)."));
            return false;
        }
        return true;
    }

    /// <summary>Saves the route, creates the key and certificate on first use and returns what the PSP gets.</summary>
    private WanTarget SaveRoute(WanMode mode, string host, int outside, int listen, bool upnp, string what)
    {
        _config.Wan = new WanConfig { Mode = mode, PublicHost = host, PublicPort = outside, ListenPort = listen, Upnp = upnp };
        _log.Info($"config: access over the internet through {what} {host}:{outside} -> this PC's TCP {listen}{(mode == WanMode.PublicAddress ? $", UPnP {(upnp ? "on" : "off")}" : "")}");
        Save();
        CryptographicOperations.ZeroMemory(WanSetup.EnsureToken(_config, out _));
        return WanSetup.SelfHostedTarget(_config);
    }

    private string OwnGatewayLine(bool running, int listen) => running
        ? L.T($"电脑端网关已在 TCP {listen} 上监听（自己做加密，证书指纹 {CertificateFingerprint()}）。",
            $"PC gateway is listening on TCP {listen} (own encryption, certificate fingerprint {CertificateFingerprint()}).")
        : L.T($"电脑端网关没有开起来（TCP {listen} 被别的程序占用？详见日志）。",
            $"The PC gateway didn't start (is TCP {listen} used by another program? See the log).");

    private string FirewallLine(int listen) => FirewallHelper.SetWanRule(listen, _log) switch
    {
        FirewallResult.Added => L.T($"Windows 防火墙已放行 TCP {listen}。", $"Windows Firewall now allows TCP {listen}."),
        FirewallResult.Declined => L.T("没有放行防火墙（取消了管理员确认）。", "Firewall not changed (administrator prompt cancelled)."),
        _ => L.T("防火墙规则没有加上，详见日志。", "The firewall rule wasn't added. See the log."),
    };

    /// <summary>The PC's own certificate, to compare by eye; null before it exists.</summary>
    public string? CertificateFingerprint()
    {
        if (!File.Exists(WanSetup.CertificatePath(_config))) return null;
        try
        {
            using var certificate = WanSetup.EnsureCertificate(_config);
            return WanSetup.Fingerprint(certificate);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    /// Finds the PSP drives and asks which one gets the plugin and what the PSP calls it. No drive: tells the user to
    /// connect the PSP and click <paramref name="retryButton"/> again (after <paramref name="text"/>).
    /// </summary>
    /// <returns>Null when no PSP was found or the user cancelled.</returns>
    private static (PspDrive Drive, PspDevice Device)? ChoosePsp(IWin32Window owner, StringBuilder text, string retryButton)
    {
        IReadOnlyList<PspDrive> drives = PspStorage.Find();
        if (drives.Count > 0) return PspDrivePicker.Ask(owner, drives);
        if (text.Length > 0) text.AppendLine();
        text.Append(L.T($"没有找到 PSP。把 PSP 用 USB 连上电脑（PSP 上「设定 → USB 连接」），然后再点一次「{retryButton}」。",
            $"No PSP found. Connect the PSP to the PC by USB (on the PSP: \"Settings → USB Connection\"), then click \"{retryButton}\" again."));
        Info(owner, text.ToString());
        return null;
    }

    /// <summary>Finds the PSP (asking which storage), writes the route to it and tells the user what happened.</summary>
    private void ExportToPsp(IWin32Window owner, WanTarget target, StringBuilder text, string retryButton)
    {
        if (ChoosePsp(owner, text, retryButton) is not (PspDrive drive, PspDevice device)) return;

        WanExportResult r = WanSetup.Export(_config, target, drive.Root, device);
        bool own = target.CertificatePem is not null;
        _log.Info($"wan: exported to {r.Directory} for {target.Host}:{target.Port} with {(own ? "the PC's own certificate" : "public certificates")} " +
                  $"({(r.NewKey ? "new key" : "existing key")}; copied {string.Join(", ", r.Copied)};" +
                  $"{(r.Missing.Count > 0 ? $" missing {string.Join(", ", r.Missing)};" : "")} PLUGINS.TXT {r.Plugins.Change} in {r.Plugins.File} for {PspStorage.Name(device)})");
        string written = string.Join(L.T("、", ", "), new[] { WanSetup.PspConfigFileName }.Concat(own ? [WanSetup.PspCertificateFileName] : []).Concat(r.Copied));
        text.AppendLine(L.T($"已写入 PSP（{drive.Root}，{PspStorage.Name(device)}）：{written}", $"Written to the PSP ({drive.Root}, {PspStorage.Name(device)}): {written}"));
        if (r.Missing.Count > 0) text.AppendLine(L.T($"发布包里缺少 {string.Join("、", r.Missing)}，需要手动复制到 {r.Directory}",
            $"The release package is missing {string.Join(", ", r.Missing)}; copy it to {r.Directory} manually"));
        text.AppendLine(WanSetup.Describe(r.Plugins));
        text.AppendLine();
        text.AppendLine(L.T("PSP 上：退出 USB 连接，重启一次 PSP（或在 ARK 里重启 VSH），连上外面的 Wi-Fi，选「远程遥控 → 经由互联网连接」。",
            "On the PSP: exit USB Connection, restart the PSP (or restart VSH in ARK), connect to an outside Wi-Fi, and choose \"Remote Play → Via Internet\"."));
        text.Append(L.T("在家里请继续用「经由私人网络连接」。", "At home, keep using \"Via Private Network\"."));
        Info(owner, text.ToString());
    }

    /// <summary>
    /// Copies premo_direct.prx to the chosen PSP storage and enables it in ARK's PLUGINS.TXT: Remote Play's button connection
    /// then sends every press and release at once (Nagle off). Leaves wan.txt, pc.pem and host.txt alone.
    /// </summary>
    public void InstallPspPlugin(IWin32Window owner)
    {
        string retry = L.T("安装或更新 PSP 插件…", "Install or update PSP plugin…");
        string source = Path.Combine(WanSetup.BundledDirectory, PspStorage.PluginFileName);
        if (!File.Exists(source))
        {
            _log.Info($"psp plugin: {source} is missing");
            Warn(owner, L.T($"发布包里缺少 PSP 插件：\n{source}\n\n请重新下载完整的发布包。", $"The PSP plugin is missing from the release package:\n{source}\n\nDownload the complete release package again."));
            return;
        }
        if (ChoosePsp(owner, new StringBuilder(), retry) is not (PspDrive drive, PspDevice device)) return;
        try
        {
            string directory = Path.Combine(drive.Root, WanSetup.PspRelativeDirectory);
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, PspStorage.PluginFileName);
            File.Copy(source, target, overwrite: true);
            PluginLineResult plugins = PspStorage.EnsurePluginLine(drive.Root, device);
            _log.Info($"psp plugin: copied to {target}; PLUGINS.TXT {plugins.Change} in {plugins.File} for {PspStorage.Name(device)}");
            Info(owner, L.T($"已写入 PSP（{drive.Root}，{PspStorage.Name(device)}）：{target}\n{WanSetup.Describe(plugins)}\n\n" +
                            "接下来：\n1. 在 PSP 上退出 USB 连接。\n2. 重启 PSP（或在 ARK 菜单里重启 VSH），让插件生效。\n" +
                            "3. 打开一次「远程遥控」后，seplugins/premo_direct/status.txt 的第二行应是 Pad: Nagle off：按键会立刻送到电脑。",
                            $"Written to the PSP ({drive.Root}, {PspStorage.Name(device)}): {target}\n{WanSetup.Describe(plugins)}\n\n" +
                            "Next:\n1. Exit USB Connection on the PSP.\n2. Restart the PSP (or restart VSH from the ARK menu) so the plugin loads.\n" +
                            "3. After opening \"Remote Play\" once, the second line of seplugins/premo_direct/status.txt should read Pad: Nagle off: button presses reach the PC at once."));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Info($"psp plugin: install to {drive.Root} failed: {e.Message}");
            Error(owner, L.T($"写入失败：{e.Message}\n\n请确认 PSP 处于 USB 连接模式，并且记忆棒没有写保护。",
                $"Write failed: {e.Message}\n\nMake sure the PSP is in USB Connection mode and the Memory Stick isn't write-protected."));
        }
    }

    /// <returns>False when the user declined.</returns>
    private async Task<bool> EnableFunnelAsync(IWin32Window owner, string cli, string name, bool allowed)
    {
        (FunnelState state, string? other) = await ReadFunnelAsync(cli, name);
        if (state == FunnelState.Ours)
        {
            _log.Info($"wan: Funnel already forwards {name}:443 to the gateway");
            return true;
        }
        if (state == FunnelState.OtherUse &&
            !Ask(owner, L.T($"这台电脑 Tailscale 的 443 端口已经在用（{other}）。换成 PSP 用的转发吗？原来的那项配置会被替换。",
                $"Port 443 of this PC's Tailscale is already in use ({other}). Switch it to forwarding for the PSP? The existing configuration will be replaced.")))
            return false;
        string approval = allowed ? "" : L.T("\n\n你的 tailnet 还没有允许这台电脑使用 Funnel：Tailscale 会打开一个网页，在里面确认即可，之后自动继续。",
            "\n\nYour tailnet doesn't allow Funnel on this PC yet: Tailscale will open a web page; approve it there and setup continues automatically.");
        if (!Ask(owner, L.T($"将运行：tailscale {string.Join(' ', TailscaleFunnel.EnableArguments)}\n\n" +
                        $"这会让 {name} 的 443 端口在公网上可以访问。进来的连接只到本程序的网关，没有密钥的连接会被直接断开；局域网使用不受影响。" +
                        $"{approval}\n\n继续吗？",
                        $"This will run: tailscale {string.Join(' ', TailscaleFunnel.EnableArguments)}\n\n" +
                        $"It makes port 443 of {name} reachable from the internet. Incoming connections only reach this app's gateway, and connections without the key are dropped; local network use is unaffected." +
                        $"{approval}\n\nContinue?")))
            return false;

        _notify(L.T("正在开启 Tailscale Funnel…", "Turning on Tailscale Funnel…"));
        int opened = 0;
        (int code, string output, string errors) = await RunCliAsync(cli, TailscaleFunnel.EnableArguments, line =>
        {
            if (TailscaleFunnel.FindApprovalUrl(line) is not Uri url || Interlocked.Exchange(ref opened, 1) == 1) return;
            _ui.Post(_ =>
            {
                OpenUrl(url.AbsoluteUri);
                _notify(L.T("在打开的网页里允许这台电脑使用 Funnel，确认后会自动继续。", "Allow Funnel for this PC on the opened web page; setup continues after you approve."));
            }, null);
        }, ApprovalTimeout);
        _log.Info($"wan: tailscale {string.Join(' ', TailscaleFunnel.EnableArguments)} exited with {code}: {Shorten(output + errors)}");
        if ((await ReadFunnelAsync(cli, name)).State == FunnelState.Ours) return true;
        throw new WanSetupError(L.T($"Funnel 没有开起来（退出码 {code}）。Tailscale 的输出：\n{Shorten(output + errors)}", $"Funnel didn't turn on (exit code {code}). Tailscale output:\n{Shorten(output + errors)}"));
    }

    private static async Task<(FunnelState State, string? Other)> ReadFunnelAsync(string cli, string name)
    {
        (_, string json, string errors) = await RunCliAsync(cli, TailscaleFunnel.FunnelStatusArguments, null, CliTimeout);
        try
        {
            FunnelState state = TailscaleFunnel.ParseFunnel(json, name, out string? other);
            return (state, other);
        }
        catch (JsonException)
        {
            throw new WanSetupError(L.T($"读不懂 tailscale funnel status 的输出：{Shorten(json + errors)}", $"Can't understand the output of tailscale funnel status: {Shorten(json + errors)}"));
        }
    }

    public async Task DisableFunnelAsync(IWin32Window owner)
    {
        if (WanBusy) return;
        string? cli = TailscaleFunnel.FindCli();
        if (cli is null)
        {
            Info(owner, L.T("没有找到 Tailscale，也就没有 Funnel 需要关闭。", "Tailscale was not found, so there is no Funnel to turn off."));
            return;
        }
        if (!Ask(owner, L.T("将关闭这台电脑 443 端口上的 Funnel。之后 PSP 不能经由互联网连接，局域网使用不受影响。继续吗？",
            "This turns off Funnel on port 443 of this PC. The PSP will no longer connect via the internet; local network use is unaffected. Continue?"))) return;
        WanBusy = true;
        try
        {
            (int code, string output, string errors) = await RunCliAsync(cli, TailscaleFunnel.DisableArguments, null, CliTimeout);
            _log.Info($"wan: tailscale {string.Join(' ', TailscaleFunnel.DisableArguments)} exited with {code}: {Shorten(output + errors)}");
            if (code == 0) Info(owner, L.T("Funnel 已关闭。", "Funnel is off."));
            else Warn(owner, L.T($"关闭失败（退出码 {code}）：{Shorten(output + errors)}", $"Failed to turn off (exit code {code}): {Shorten(output + errors)}"));
        }
        catch (WanSetupError e)
        {
            Warn(owner, e.Message);
        }
        finally
        {
            WanBusy = false;
        }
    }

    private static async Task<(int Code, string Output, string Errors)> RunCliAsync(string cli, string[] arguments, Action<string>? onLine, TimeSpan timeout)
    {
        try
        {
            return await TailscaleFunnel.RunAsync(cli, arguments, onLine, timeout);
        }
        catch (TimeoutException)
        {
            throw new WanSetupError(timeout >= ApprovalTimeout
                ? L.T("等了 5 分钟还没有完成。如果打开了确认网页，确认之后再点一次「一键设置」。",
                    "Still not done after 5 minutes. If an approval page opened, approve it and click \"One-click setup\" again.")
                : L.T($"tailscale {string.Join(' ', arguments)} 没有响应。Tailscale 在运行吗？", $"tailscale {string.Join(' ', arguments)} isn't responding. Is Tailscale running?"));
        }
        catch (Win32Exception e)
        {
            throw new WanSetupError(L.T($"无法运行 {cli}：{e.Message}", $"Can't run {cli}: {e.Message}"));
        }
    }

    private static string GatewayLine(bool running) =>
        running ? L.T("电脑端网关已开启。", "PC gateway is on.")
            : L.T($"电脑端网关没有开起来（127.0.0.1:{PspRemote.Premo.WanGateway.DefaultPort} 被占用？详见日志）。",
                $"The PC gateway didn't start (is 127.0.0.1:{PspRemote.Premo.WanGateway.DefaultPort} in use? See the log).");

    private static string Shorten(string text)
    {
        text = text.Trim();
        return text.Length <= 600 ? text : text[..600] + "…";
    }

    /// <summary>A setup step failed; the message is for the user.</summary>
    private sealed class WanSetupError(string message) : Exception(message);

    // ---------------------------------------------------------------- helpers

    public static void OpenUrl(string url)
    {
        try
        {
            using Process? browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Win32Exception) { }
    }

    private void Save()
    {
        try
        {
            _config.Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Info($"config: cannot save {_config.FilePath}: {e.Message}");
            _notify(L.T($"设置没有保存：{e.Message}", $"Settings were not saved: {e.Message}"));
        }
    }

    private static bool Ask(IWin32Window owner, string text) =>
        MessageBox.Show(owner, text, HostConfig.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;

    private static void Info(IWin32Window owner, string text) =>
        MessageBox.Show(owner, text, HostConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);

    private static void Warn(IWin32Window owner, string text) =>
        MessageBox.Show(owner, text, HostConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private static void Error(IWin32Window owner, string text) =>
        MessageBox.Show(owner, text, HostConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
}
