using System.Net.Sockets;
using PspRemote.Premo;

namespace PspRemote.Host;

internal static class Program
{
    private const int ExitOk = 0, ExitSelfTestFailed = 1, ExitPortBusy = 2, ExitStartupFailed = 3, ExitUsage = 64;

    [STAThread]
    private static int Main(string[] args)
    {
        // The tray re-launches this program elevated just to install or remove a driver.
        if (args.Length == 2 && args[0] is VirtualDisplayDriver.InstallArgument or VirtualDisplayDriver.UninstallArgument)
            return VirtualDisplayDriver.RunElevatedCommand(args[0], args[1]);
        if (args.Length == 2 && args[0] == VirtualSpeakerDriver.InstallArgument)
            return VirtualSpeakerDriver.RunElevatedCommand(args[1]);
        if (args.Length > 0 && args[0] == WanSetup.PairArgument) return RunWanPair(args);

        bool wantsConsole = args.Contains("--console");
        TextWriter? console = wantsConsole ? ConsoleAttach.OpenOutput() : null;
        // Without --console the only way to tell the user anything is a dialog.
        bool dialogs = !wantsConsole && !args.Contains("--selftest");

        CommandLine command;
        try
        {
            command = CommandLine.Parse(args);
        }
        catch (ArgumentException e)
        {
            console?.WriteLine($"error: {e.Message}\nusage: {CommandLine.Usage}");
            if (dialogs) ShowError(L.T($"命令行参数有误：{e.Message}\n\n{CommandLine.Usage}", $"Invalid command-line arguments: {e.Message}\n\n{CommandLine.Usage}"));
            return ExitUsage;
        }

        if (dialogs) ApplicationConfiguration.Initialize();
        // A second launch only brings the running instance's window to the front.
        using var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ShowRequestName);
        using Mutex? singleInstance = dialogs ? AcquireSingleInstance() : null;
        if (dialogs && singleInstance is null)
        {
            showRequest.Set();
            return ExitOk;
        }

        HostConfig config;
        HostLog log;
        try
        {
            config = HostConfig.Load();
            L.Apply(config.Language);
            log = new HostLog(config.LogDirectory, console);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            console?.WriteLine($"error: {e.Message}");
            if (dialogs) ShowError(L.T($"配置文件无法使用：\n{e.Message}\n\n修正或删除该文件后重新启动（删除后需要重新配对 PSP）。", $"The configuration file cannot be used:\n{e.Message}\n\nFix or delete the file and restart (after deleting it you need to pair the PSP again)."));
            return ExitStartupFailed;
        }

        using (log)
        {
            log.Info($"host: PspRemoteHost {typeof(Program).Assembly.GetName().Version?.ToString(3)} starting, config {config.FilePath}{(config.IsNew ? " (created)" : "")}");
            string? ffmpeg = FfmpegLocator.Find();
            if (command.SelfTest) return RunSelfTest(command, config, log, ffmpeg, console);

            if (ffmpeg is null)
            {
                log.Info($"host: ffmpeg.exe not found (looked in {Path.Combine(AppContext.BaseDirectory, "ffmpeg")}, {FfmpegLocator.EnvironmentVariable}, PATH)");
                if (dialogs) ShowError(L.T("找不到 ffmpeg\\ffmpeg.exe。请重新解压完整的发布包，不要只复制 PspRemoteHost.exe。", "ffmpeg\\ffmpeg.exe not found. Extract the complete release package again; don't copy PspRemoteHost.exe alone."));
                return ExitStartupFailed;
            }
            log.Info($"host: using {ffmpeg}");
            return RunHost(command, config, log, ffmpeg, dialogs, showRequest);
        }
    }

    private static int RunSelfTest(CommandLine command, HostConfig config, HostLog log, string? ffmpeg, TextWriter? console)
    {
        // Without --dump the test pattern is forced so that the result does not depend on the desktop.
        bool dump = command.DumpDirectory is not null;
        VideoSourceKind source = dump ? command.Source : VideoSourceKind.Test;
        if (dump) Directory.CreateDirectory(command.DumpDirectory!);
        var request = new SelfTestRequest(config, log, ffmpeg, source,
            CaptureAudio: dump && source == VideoSourceKind.Desktop, command.NoPad, command.DumpDirectory);
        IReadOnlyList<SelfTestRow> rows = SelfTest.RunAsync(request, CancellationToken.None).GetAwaiter().GetResult();
        console?.WriteLine(SelfTest.FormatTable(rows));
        return rows.All(r => r.Pass) ? ExitOk : ExitSelfTestFailed;
    }

    private static int RunHost(CommandLine command, HostConfig config, HostLog log, string ffmpeg, bool tray, EventWaitHandle showRequest)
    {
        var options = new RuntimeOptions(command.Source, command.NoPad, command.NoSteam, command.Port, Interactive: tray);
        var runtime = new HostRuntime(config, log, ffmpeg, options);
        try
        {
            try
            {
                runtime.Start();
            }
            catch (SocketException e)
            {
                // The PSP always connects to 9293, so another port would be useless.
                log.Info($"host: cannot bind TCP/UDP port {command.Port} ({e.SocketErrorCode}); another program is using it");
                if (tray)
                {
                    ShowError(L.T($"端口 {command.Port}（TCP/UDP）已被其他程序占用，无法启动。\n\n" +
                        "PSP 的远程遥控只会连接这个端口，所以不能换用别的端口。请关闭占用它的程序（例如另一个 PSPRemoteSteamPlay 或其他 Remote Play 工具）后重试。",
                        $"Port {command.Port} (TCP/UDP) is already used by another program; cannot start.\n\n" +
                        "PSP Remote Play only connects to this port, so another port can't be used. Close the program using it (e.g. another PSPRemoteSteamPlay or other Remote Play tool) and try again."));
                }
                return ExitPortBusy;
            }

            if (tray)
            {
                using var app = new TrayApp(config, log, runtime, ffmpeg, command.NoPad, command.Tray, showRequest);
                Application.Run(app);
            }
            else
            {
                WaitForCtrlC(log);
            }
            return ExitOk;
        }
        finally
        {
            runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>--wan-pair: sets up access over the internet (docs/09-wan.md) and exits.</summary>
    private static int RunWanPair(string[] args)
    {
        TextWriter output = ConsoleAttach.OpenOutput() ?? TextWriter.Null;
        if (args.Length is < 3 or > 4)
        {
            output.WriteLine(L.T($"用法：PspRemoteHost.exe {WanSetup.PairArgument} <电脑的 Tailscale 名称，如 mypc.tail1234.ts.net> <PSP 存储的根目录，如 F:\\> [ef0|ms0]\n" +
                                 "  ef0 = PSP Go 主机内存，ms0 = 记忆棒；不写时按这个存储里 PLUGINS.TXT 的路径猜，猜不出就用 ms0",
                $"usage: PspRemoteHost.exe {WanSetup.PairArgument} <this PC's Tailscale name, e.g. mypc.tail1234.ts.net> <root of the PSP storage, e.g. F:\\> [ef0|ms0]\n" +
                "  ef0 = PSP Go system storage, ms0 = Memory Stick; when omitted, guessed from the paths in that storage's PLUGINS.TXT, else ms0"));
            return ExitUsage;
        }
        PspDevice? device = null;
        if (args.Length == 4)
        {
            if (!PspStorage.TryParseDevice(args[3], out PspDevice parsed))
            {
                output.WriteLine(L.T($"「{args[3]}」不是 ef0 或 ms0", $"\"{args[3]}\" is not ef0 or ms0"));
                return ExitUsage;
            }
            device = parsed;
        }
        try
        {
            HostConfig config = HostConfig.Load();
            L.Apply(config.Language);
            if (config.IsNew)
                output.WriteLine(L.T("注意：这台电脑还没有和 PSP 配对过。先按使用说明在局域网里配对一次，否则 PSP 不认这台主机。",
                    "Note: this PC has never been paired with a PSP. Pair once on the local network first (see the user guide), or the PSP will not accept this host."));
            string root = args[2];
            device ??= PspStorage.GuessDeviceAt(root);
            output.WriteLine(L.T($"PSP 存储：{root}（{PspStorage.Name(device.Value)}）", $"PSP storage: {root} ({PspStorage.Name(device.Value)})"));
            WanExportResult r = WanSetup.Export(config, WanTarget.Funnel(args[1]), root, device.Value);
            string file = Path.Combine(r.Directory, WanSetup.PspConfigFileName);
            output.WriteLine(r.NewKey ? L.T($"已写入 {file}（新生成的密钥）", $"Wrote {file} (new key)") : L.T($"已写入 {file}（沿用这台电脑已有的密钥）", $"Wrote {file} (this PC's existing key)"));
            string separator = L.T("、", ", ");
            if (r.Copied.Count > 0) output.WriteLine(L.T("已复制到 PSP：", "Copied to the PSP: ") + string.Join(separator, r.Copied));
            if (r.Missing.Count > 0)
                output.WriteLine(L.T($"发布包里缺少：{string.Join(separator, r.Missing)}，需要手动复制到 {r.Directory}",
                    $"Missing from the package: {string.Join(separator, r.Missing)}; copy them to {r.Directory} yourself"));
            output.WriteLine(WanSetup.Describe(r.Plugins));
            output.WriteLine(L.T("接下来：", "Next:"));
            output.WriteLine(L.T($"  1. 在这台电脑上运行一次：{WanSetup.FunnelCommand}", $"  1. Run once on this PC: {WanSetup.FunnelCommand}"));
            output.WriteLine(L.T("  2. 重新启动 PspRemoteHost（启动时发现密钥文件才会打开网关）", "  2. Restart PspRemoteHost (it opens the gateway only when it finds the key file at startup)"));
            output.WriteLine(L.T("  （设置窗口「经由互联网」页的「一键设置并导入到 PSP」会把这两步也做掉）",
                "  (\"One-click setup and import to PSP\" on the settings window's \"Internet\" page does both steps too)"));
            return ExitOk;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            output.WriteLine(L.T("失败：", "Failed: ") + e.Message);
            return ExitStartupFailed;
        }
    }

    private static void WaitForCtrlC(IPremoLog log)
    {
        using var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Set();
        };
        log.Info("host: running; press Ctrl+C to stop");
        stop.Wait();
        log.Info("host: Ctrl+C received, stopping");
    }

    private const string ShowRequestName = @"Local\PSPRemoteSteamPlay.Show";

    /// <summary>Null when another tray instance of this user session already runs.</summary>
    private static Mutex? AcquireSingleInstance()
    {
        var mutex = new Mutex(initiallyOwned: true, @"Local\PSPRemoteSteamPlay.Tray", out bool createdNew);
        if (createdNew) return mutex;
        mutex.Dispose();
        return null;
    }

    private static void ShowError(string text) =>
        MessageBox.Show(text, HostConfig.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
}
