using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using PspRemote.Premo;
using PspRemote.Premo.Testing;

namespace PspRemote.Host;

/// <param name="Advice">One sentence (Chinese) on what to do; shown for failed rows.</param>
internal sealed record SelfTestRow(string Name, bool Pass, string Detail, string Advice);

/// <param name="Source">Video source; anything but the test pattern is only meant for <paramref name="DumpDirectory"/> runs.</param>
/// <param name="CaptureAudio">Capture the playback device instead of encoding silence.</param>
/// <param name="DumpDirectory">When set: record about five seconds to video.h264 and audio.aac there.</param>
internal sealed record SelfTestRequest(HostConfig Config, IPremoLog Log, string? FfmpegPath,
    VideoSourceKind Source, bool CaptureAudio, bool NoPad, string? DumpDirectory);

/// <summary>
/// End-to-end check against a private server stack on ephemeral ports, driven by the
/// Open-RP style test client. It never touches the stack that serves real PSPs.
/// </summary>
internal static class SelfTest
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private const int VideoFrames = 60;
    private const int AudioFrames = 20;
    private static readonly TimeSpan DumpDuration = TimeSpan.FromSeconds(5);

    private const string RowFfmpeg = "ffmpeg", RowDiscovery = "UDP discovery", RowSession = "session", RowAuth = "auth video/audio",
        RowVideo = "video frames", RowAudio = "audio frames", RowPad = "pad batch", RowXInput = "virtual pad (XInput)", RowFirewall = "firewall rule",
        RowVirtualDisplay = "virtual display";

    private static (string Name, string Advice)[] Rows =>
    [
        (RowFfmpeg, L.T("请确认程序目录下有 ffmpeg\\ffmpeg.exe（重新解压完整的发布包）。", "Make sure ffmpeg\\ffmpeg.exe is in the program folder (extract the complete release package again).")),
        (RowDiscovery, L.T("请检查是否有安全软件拦截了本机 UDP 通信，然后重新运行自检。", "Check whether security software is blocking local UDP traffic, then run the self-test again.")),
        (RowSession, L.T("请查看日志里的 ffmpeg 报错；多半是视频编码器无法启动。", "Check the ffmpeg errors in the log; most likely the video encoder could not start.")),
        (RowAuth, L.T("配置文件里的 pkey 可能已损坏；删除 config.json 后重新启动并重新配对。", "The pkey in the config file may be corrupt; delete config.json, restart and pair again.")),
        (RowVideo, L.T("请查看日志里的 ffmpeg 报错，确认 ffmpeg 带有 libx264 编码器。", "Check the ffmpeg errors in the log and make sure ffmpeg includes the libx264 encoder.")),
        (RowAudio, L.T("请查看日志里 audio 开头的行：Windows 自带的 AAC 编码器不可用时会改用 ffmpeg 的 aac 编码器。", "Check the log lines starting with audio: if the built-in Windows AAC encoder is unavailable, ffmpeg's aac encoder is used instead.")),
        (RowPad, L.T("请导出诊断包并反馈；手柄通道没有按协议应答。", "Please export a diagnostics package and report it; the pad channel did not respond per the protocol.")),
        (RowXInput, L.T("请安装 ViGEmBus 驱动（drivers 目录里的安装程序）后重新启动本程序。", "Install the ViGEmBus driver (installer in the drivers folder), then restart this program.")),
        (RowFirewall, L.T("请以托盘方式启动一次本程序并同意防火墙提示，或手动放行 TCP/UDP 9293 入站。", "Start this program once in tray mode and accept the firewall prompt, or manually allow inbound TCP/UDP 9293.")),
        (RowVirtualDisplay, L.T("托盘菜单「虚拟显示器」→「安装虚拟显示器驱动…」；不装也能用，但连接时会直接采集你的显示器。", "Tray menu \"Virtual display\" > \"Install virtual display driver…\". It works without it, but your monitor is captured directly when connected.")),
    ];

    public static async Task<IReadOnlyList<SelfTestRow>> RunAsync(SelfTestRequest request, CancellationToken ct)
    {
        var results = new Dictionary<string, (bool Pass, string Detail)>();
        string? aborted = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            await RunChecksAsync(request, results, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            request.Log.Info($"selftest: timed out after {Timeout.TotalSeconds:0} s");
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or InvalidOperationException)
        {
            aborted = e.Message;
            request.Log.Info($"selftest: aborted: {e}");
        }
        // Not part of the server stack, so it is checked even when everything else failed.
        results[RowFirewall] = FirewallHelper.RuleExists()
            ? (true, $"inbound rule {FirewallHelper.RuleName} exists")
            : (false, $"no inbound rule named {FirewallHelper.RuleName}");
        string driver = VirtualDisplay.Probe();
        results[RowVirtualDisplay] = !request.Config.Display.Virtual ? (true, "off in the settings")
            : driver == "ok" ? (true, "SudoVDA driver ready")
            : (false, $"SudoVDA driver {driver}");

        var rows = new List<SelfTestRow>(Rows.Length);
        foreach ((string name, string advice) in Rows)
        {
            (bool pass, string detail) = results.TryGetValue(name, out var r) ? r
                : timeout.IsCancellationRequested ? (false, "not finished: self-test timed out")
                : (false, aborted is null ? "not run: an earlier check failed" : "not run: " + aborted);
            rows.Add(new SelfTestRow(name, pass, detail, advice));
            request.Log.Info($"selftest: {name}: {(pass ? "PASS" : "FAIL")} - {detail}");
        }
        return rows;
    }

    /// <summary>Fixed-width table for the console.</summary>
    public static string FormatTable(IReadOnlyList<SelfTestRow> rows)
    {
        int width = rows.Max(r => r.Name.Length);
        var sb = new StringBuilder();
        foreach (SelfTestRow row in rows)
        {
            sb.Append(row.Name.PadRight(width)).Append("  ").Append(row.Pass ? "PASS" : "FAIL").Append("  ").AppendLine(row.Detail);
            if (!row.Pass) sb.Append(' ', width + 8).Append("-> ").AppendLine(row.Advice);
        }
        int failed = rows.Count(r => !r.Pass);
        sb.Append(failed == 0 ? "RESULT: all checks passed" : $"RESULT: {failed} of {rows.Count} checks failed");
        return sb.ToString();
    }

    private static async Task RunChecksAsync(SelfTestRequest request, Dictionary<string, (bool Pass, string Detail)> results, CancellationToken ct)
    {
        IPremoLog log = request.Log;
        HostConfig config = request.Config;

        // ---- ffmpeg
        if (request.FfmpegPath is not { } ffmpeg)
        {
            results[RowFfmpeg] = (false, $"ffmpeg.exe not found (looked in {Path.Combine(AppContext.BaseDirectory, "ffmpeg")}, {FfmpegLocator.EnvironmentVariable}, PATH)");
            return;
        }
        results[RowFfmpeg] = await CheckFfmpegAsync(ffmpeg, ct).ConfigureAwait(false);
        if (!results[RowFfmpeg].Pass) return;

        // ---- private server stack
        PremoOptions premo = config.ToPremoOptions();
        using ViGEmClient? vigem = request.NoPad ? null : ViGEmCheck.TryCreateClient(interactive: false, log);
        // The XInput check needs an Xbox 360 pad with the default map, whatever the user configured.
        var selfTestPad = new PadConfig { Type = PadType.Xbox360 };
        using var pad = new ViGEmPadSink(vigem, () => selfTestPad, () => false, log);
        await using IVideoSource video = request.Source == VideoSourceKind.Test
            ? new TestPatternVideoSource(ffmpeg, config.Compat.VideoAud, log)
            : new FfmpegVideoSource(ffmpeg, () => DisplayModes.MonitorDevice(config.MonitorIndex), config.Compat.VideoAud, log);
        await using IAudioSource audio = request.CaptureAudio
            ? new WasapiAacAudioSource(ffmpeg, () => config.Compat.AudioViaFfmpeg, () => config.AudioBitrateKbps * 1000, () => config.AudioIgnoresPcVolume, () => null, log)
            : new SilentAudioSource(ffmpeg, log);
        using var discovery = new DiscoveryResponder(premo, log, port: 0);
        await using var server = new PremoHttpServer(premo, video, audio, pad, log, port: 0);
        server.Start();
        discovery.Start();
        log.Info($"selftest: private stack on TCP {server.Port} / UDP {discovery.Port}");
        var client = new PremoTestClient(IPAddress.Loopback, server.Port, discovery.Port, premo.Pkey);

        // ---- discovery
        DiscoveryInfo? found = await client.DiscoverAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        results[RowDiscovery] = found switch
        {
            null => (false, "no RESP within 3 s"),
            { Raw.Length: not DiscoveryResponder.RespSize } => (false, $"RESP is {found.Raw.Length} bytes, expected {DiscoveryResponder.RespSize}"),
            _ when !found.Mac.AsSpan().SequenceEqual(premo.HostMac) => (false, $"RESP carries MAC {Convert.ToHexString(found.Mac)}, expected {config.HostMac}"),
            _ => (true, $"RESP {found.Raw.Length} bytes, MAC {Convert.ToHexString(found.Mac)}, \"{found.Nickname}\""),
        };

        // ---- session
        SessionReply session = await client.OpenSessionAsync(ct).ConfigureAwait(false);
        if (session.Status != 200)
        {
            results[RowSession] = (false, $"HTTP {session.Status}, reason {session.Get("PREMO-Application-Reason") ?? "(none)"}");
            return;
        }
        results[RowSession] = (true, $"200, SessionID {client.SessionId}, {session.Get("PREMO-Video-Bitrate")} bps, {session.Get("PREMO-Video-Framerate")} fps");

        // ---- auth
        using PremoTestStream videoStream = await client.OpenStreamAsync(StreamKind.Video, ct: ct).ConfigureAwait(false);
        using PremoTestStream audioStream = await client.OpenStreamAsync(StreamKind.Audio, ct: ct).ConfigureAwait(false);
        bool authOk = videoStream.Status == 200 && audioStream.Status == 200;
        results[RowAuth] = (authOk, $"/video {videoStream.Status}, /audio {audioStream.Status}");
        if (!authOk) return;

        // ---- video and audio, read concurrently like a real client
        byte[] configSps = H264Tools.FindNal(Convert.FromHexString(session.Get("PREMO-Video-Config") ?? ""), H264Tools.NalSps).ToArray();
        Task<(bool, string)> videoCheck = CheckVideoAsync(videoStream, configSps, request.DumpDirectory, ct);
        Task<(bool, string)> audioCheck = CheckAudioAsync(audioStream, premo.AudioAdts, request.DumpDirectory, ct);
        results[RowVideo] = await Guard(videoCheck).ConfigureAwait(false);
        results[RowAudio] = await Guard(audioCheck).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // ---- pad
        using PremoTestPad testPad = await client.OpenPadAsync(ct).ConfigureAwait(false);
        byte[] state = PremoTestPad.IdleState();
        PremoTestPad.SetButton(state, PadButtons.Circle, down: true);
        for (int i = 0; i < PadState.BatchCount; i++) await testPad.SendAsync(state, ct).ConfigureAwait(false);
        results[RowPad] = testPad.Acks == 1
            ? (true, $"{PadState.BatchCount} states sent, 80-byte reply received")
            : (false, $"{testPad.Acks} replies after {PadState.BatchCount} states");

        // ---- XInput: ○ is still held, which the default map sends as A
        if (request.NoPad) results[RowXInput] = (true, "skipped (--no-pad)");
        else if (!pad.Available) results[RowXInput] = (false, "ViGEmBus driver not available");
        else results[RowXInput] = CheckDualShock4(vigem!, await CheckXInputAsync(pad, ct).ConfigureAwait(false));

        PremoTestPad.SetButton(state, PadButtons.Circle, down: false);
        await testPad.SendAsync(state, ct).ConfigureAwait(false);
        int term = await client.CtrlAsync("session-term", ct: ct).ConfigureAwait(false);
        log.Info($"selftest: session-term answered {term}");
    }

    private static async Task<(bool, string)> Guard(Task<(bool, string)> check)
    {
        try
        {
            return await check.ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException)
        {
            return (false, e.Message);
        }
    }

    private static async Task<(bool, string)> CheckFfmpegAsync(string ffmpeg, CancellationToken ct)
    {
        try
        {
            using Process process = Process.Start(new ProcessStartInfo(ffmpeg, "-hide_banner -version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            })!;
            string output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            string firstLine = output.Split('\n', 2)[0].Trim();
            return process.ExitCode == 0
                ? (true, $"{ffmpeg}: {firstLine}")
                : (false, $"{ffmpeg} -version exited with code {process.ExitCode}");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return (false, $"{ffmpeg} cannot be started: {e.Message}");
        }
    }

    private static async Task<(bool, string)> CheckVideoAsync(PremoTestStream stream, byte[] configSps, string? dumpDirectory, CancellationToken ct)
    {
        await using FileStream? dump = dumpDirectory is null ? null : File.Create(Path.Combine(dumpDirectory, "video.h264"));
        var elapsed = Stopwatch.StartNew();
        string? problem = null;
        int count = 0, keyFrames = 0;
        uint lastTimestamp = 0;
        while (count < VideoFrames || (dump is not null && elapsed.Elapsed < DumpDuration))
        {
            StreamPacket packet = await stream.ReadAsync(ct).ConfigureAwait(false);
            if (count == 0)
            {
                if (!packet.Encrypted || !packet.KeyFrame) problem ??= "first frame is not an encrypted key frame";
                else if (!packet.Payload.AsSpan().StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 1])) problem ??= "decrypted key frame does not start with 00 00 00 01";
                else if (configSps.Length == 0 || !H264Tools.FindNal(packet.Payload, H264Tools.NalSps).SequenceEqual(configSps))
                    problem ??= "in-band SPS differs from PREMO-Video-Config";
            }
            else if (packet.Timestamp < lastTimestamp)
            {
                problem ??= $"timestamp went backwards at frame {count}";
            }
            lastTimestamp = packet.Timestamp;
            if (packet.KeyFrame) keyFrames++;
            count++;
            if (dump is not null) await dump.WriteAsync(packet.Payload, ct).ConfigureAwait(false);
        }
        return problem is null
            ? (true, $"{count} frames in {elapsed.Elapsed.TotalSeconds:0.0} s, {keyFrames} key; first is an encrypted key frame with the announced SPS")
            : (false, problem);
    }

    private static async Task<(bool, string)> CheckAudioAsync(PremoTestStream stream, bool adts, string? dumpDirectory, CancellationToken ct)
    {
        await using FileStream? dump = dumpDirectory is null ? null : File.Create(Path.Combine(dumpDirectory, "audio.aac"));
        var elapsed = Stopwatch.StartNew();
        var header = new byte[7];
        string? problem = null;
        int count = 0;
        while (count < AudioFrames || (dump is not null && elapsed.Elapsed < DumpDuration))
        {
            StreamPacket packet = await stream.ReadAsync(ct).ConfigureAwait(false);
            if (!packet.Encrypted) problem ??= $"frame {count} is not flagged as encrypted";
            else if (packet.Payload.Length == 0) problem ??= $"frame {count} is empty";
            else if (adts && !AdtsReader.IsSync(packet.Payload)) problem ??= $"frame {count} does not start with the ADTS sync word";
            count++;
            if (dump is null) continue;
            if (!adts)
            {
                // Raw AAC-LC frames: add the ADTS header a player needs (48 kHz, stereo).
                AdtsReader.WriteHeader(header, packet.Payload.Length, AdtsReader.SampleRateIndex48000, 2);
                await dump.WriteAsync(header, ct).ConfigureAwait(false);
            }
            await dump.WriteAsync(packet.Payload, ct).ConfigureAwait(false);
        }
        return problem is null
            ? (true, $"{count} encrypted {(adts ? "ADTS" : "raw AAC")} frames in {elapsed.Elapsed.TotalSeconds:0.0} s")
            : (false, problem);
    }

    /// <summary>The default controller type is a DualShock 4; XInput cannot see one, so only creating and feeding it is checked.</summary>
    private static (bool, string) CheckDualShock4(ViGEmClient client, (bool Pass, string Detail) xinput)
    {
        if (!xinput.Pass) return xinput;
        try
        {
            IDualShock4Controller ds4 = client.CreateDualShock4Controller();
            ds4.Connect();
            ds4.SubmitReport();
            ds4.Disconnect();
            return (true, xinput.Detail + "; a virtual DualShock 4 can be created");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (false, xinput.Detail + $"; creating a virtual DualShock 4 failed: {e.Message}");
        }
    }

    private static async Task<(bool, string)> CheckXInputAsync(ViGEmPadSink pad, CancellationToken ct)
    {
        const ushort XInputGamepadA = 0x1000;
        var waited = Stopwatch.StartNew();
        string last = "the driver did not report an XInput slot for the virtual pad";
        while (waited.ElapsedMilliseconds < 3000)
        {
            if (pad.UserIndex is int index)
            {
                uint error = XInputGetState((uint)index, out XInputState xinput);
                if (error == 0 && (xinput.Buttons & XInputGamepadA) != 0) return (true, $"XInput slot {index} reports A while the PSP's ○ is held");
                last = error == 0 ? $"XInput slot {index} reports buttons 0x{xinput.Buttons:X4}, A is not set" : $"XInputGetState({index}) failed with error {error}";
            }
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        return (false, last);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short ThumbLX, ThumbLY, ThumbRX, ThumbRY;
    }

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(uint userIndex, out XInputState state);
}
