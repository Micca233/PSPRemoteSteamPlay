using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>The "display" section of config.json.</summary>
public sealed class DisplayConfig
{
    public static readonly (int Width, int Height)[] Presets = [(960, 544), (1280, 720), (1920, 1080)];

    /// <summary>Add a virtual monitor for each PSP session and capture it instead of a real monitor.</summary>
    public bool Virtual { get; set; } = true;

    /// <summary>Virtual monitor size; 960×544 is twice the PSP screen, so text stays readable after scaling.</summary>
    public int Width { get; set; } = 960;
    public int Height { get; set; } = 544;
    public int RefreshRate { get; set; } = 60;

    /// <summary>Move windows of games started by Steam onto the virtual monitor.</summary>
    public bool MoveGameWindows { get; set; } = true;

    /// <summary>Make the virtual monitor the primary one while connected, so full-screen games start there too.</summary>
    public bool MakePrimary { get; set; }

    public void Normalize()
    {
        if (Width is < 640 or > 7680 || Height is < 360 or > 4320) (Width, Height) = Presets[0];
        if (RefreshRate is < 24 or > 240) RefreshRate = 60;
    }
}

/// <summary>
/// The virtual monitor of one PSP session: added when the PSP connects, removed when it leaves.
/// Big Picture, the games Steam starts and a game already running when the PSP connects are moved onto it;
/// the user's own monitors keep their resolution and their windows (unless <see cref="DisplayConfig.MakePrimary"/> is on).
/// <para>
/// Windows decides what to do with a new monitor: on the development machine it extends the desktop onto it,
/// on a laptop that has not seen it before it duplicates the laptop screen onto it, and it can also leave it
/// off. The monitor is used once it is an extension of the desktop and the user's own monitors are exactly as
/// they were; anything else is corrected by asking Windows for precisely that arrangement. If that does not
/// work either, the virtual monitor is taken away again and the user's layout is put back.
/// </para>
/// </summary>
internal sealed class SessionScreen : IDisposable
{
    /// <summary>How long the session response waits for the monitor; activation continues in the background after that.</summary>
    private static readonly TimeSpan FastWait = TimeSpan.FromSeconds(2.5);

    /// <summary>
    /// A monitor that Windows leaves off gets this long before Windows is asked to extend onto it (on the
    /// development machine Windows does it by itself within 0.3 s). A monitor that is on but used wrongly is
    /// corrected at once. Further attempts follow every <see cref="FixEvery"/>, <see cref="MaxFixes"/> in all.
    /// </summary>
    private static readonly TimeSpan AskAfter = TimeSpan.FromSeconds(1), FixEvery = TimeSpan.FromSeconds(2.5);
    private const int MaxFixes = 3;

    /// <summary>Looks 100 ms apart that must all find the arrangement right before it is trusted after a correction.</summary>
    private const int SteadyLooksAfterFix = 6;

    /// <summary>When the monitor is still not part of the desktop after this long, the user is told.</summary>
    private static readonly TimeSpan TellUserAfter = TimeSpan.FromSeconds(15);

    /// <summary>How long after removing the monitor the user's layout is watched.</summary>
    private static readonly TimeSpan GuardDuration = TimeSpan.FromSeconds(20);
    private const int MaxRestores = 3;
    private static Task s_guarding = Task.CompletedTask;

    private readonly VirtualDisplay _display;
    private readonly DisplayConfig _config;
    private readonly (byte[] Paths, uint PathCount, byte[] Modes, uint ModeCount)? _layout;
    private readonly string _layoutSummary;
    private readonly Action _onLateReady;
    private readonly Action<string> _onFailed;
    private readonly IPremoLog _log;
    private readonly object _gate = new();
    private Task _activation = Task.CompletedTask;
    private WindowMover? _mover;
    private IntPtr _pendingGame;
    private string? _previousPrimary;
    private volatile bool _closing;
    private bool _ready, _late, _gaveUp, _guardStarted;

    private SessionScreen(VirtualDisplay display, (byte[], uint, byte[], uint)? layout, string layoutSummary, DisplayConfig config,
        Action onLateReady, Action<string> onFailed, IPremoLog log)
    {
        _display = display;
        _layout = layout;
        _layoutSummary = layoutSummary;
        _config = config;
        _onLateReady = onLateReady;
        _onFailed = onFailed;
        _log = log;
    }

    /// <summary>Device to capture, once the monitor is in use; null before that (and when it could not be used).</summary>
    public string? DeviceName
    {
        get { lock (_gate) return _ready ? _display.DeviceName : null; }
    }

    /// <summary>
    /// Plugs the monitor in and waits a moment for Windows to bring it up. Null (logged) when the driver is
    /// missing or refuses. When Windows takes longer, <paramref name="onLateReady"/> is called once the monitor
    /// can be captured; <paramref name="onFailed"/> gets a message for the user when it never can.
    /// </summary>
    public static SessionScreen? TryStart(DisplayConfig config, IPremoLog log, Action onLateReady, Action<string> onFailed)
    {
        // A quick reconnect must not snapshot a layout Windows is still rearranging after the last session.
        if (!s_guarding.Wait(GuardDuration + TimeSpan.FromSeconds(2))) log.Info("display: the previous layout check is still running");
        var layout = DisplayModes.QueryActive();
        string summary = DisplayModes.Summary();
        log.Info($"display: layout before the session: {summary}");
        VirtualDisplay? display = VirtualDisplay.TryAdd(config.Width, config.Height, config.RefreshRate, log);
        if (display is null) return null;

        var screen = new SessionScreen(display, layout, summary, config, onLateReady, onFailed, log);
        screen._activation = Task.Run(screen.Activate);
        screen._activation.Wait(FastWait);
        lock (screen._gate)
        {
            if (!screen._ready && !screen._gaveUp && !screen._closing)
            {
                screen._late = true;
                log.Info("vdisplay: Windows has not brought the virtual monitor up yet; the stream starts on the capture monitor and switches over");
            }
        }
        return screen;
    }

    /// <param name="closeBigPicture">Big Picture was opened for this session and should not land on the user's screen.</param>
    public void Close(bool closeBigPicture)
    {
        lock (_gate)
        {
            if (_closing) return;
            _closing = true;
        }
        try { _activation.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { } // already logged by Activate

        _mover?.Dispose();
        if (_ready)
        {
            if (closeBigPicture)
            {
                try
                {
                    using Process? started = Process.Start(new ProcessStartInfo("steam://close/bigpicture") { UseShellExecute = true });
                    _log.Info("steam: asked Big Picture mode to close");
                    Thread.Sleep(1500); // let Steam close it before the monitor goes away
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException)
                {
                    _log.Info($"steam: could not close Big Picture mode: {e.Message}");
                }
            }
            Rectangle bounds = _display.Bounds;
            if (!bounds.IsEmpty) WindowMover.MinimizeGamesOn(bounds, _log);
            if (_previousPrimary is not null) DisplayModes.SetPrimary(_previousPrimary, _log);
        }
        _display.Dispose();
        StartGuard();
    }

    public void Dispose() => Close(closeBigPicture: false);

    /// <summary>
    /// Moves the running game's window onto the virtual monitor (when <see cref="DisplayConfig.MoveGameWindows"/>
    /// is on), now or once the monitor is in use, and focuses it again after the move.
    /// </summary>
    public void BringGame(IntPtr hwnd)
    {
        WindowMover? mover;
        lock (_gate)
        {
            if (_closing) return;
            mover = _mover;
            if (mover is null) _pendingGame = hwnd;
        }
        mover?.Bring(hwnd);
    }

    /// <summary>
    /// Gets the monitor into the desktop as an extension, with the user's monitors untouched, and starts using it.
    /// </summary>
    private void Activate()
    {
        try
        {
            var waited = Stopwatch.StartNew();
            TimeSpan lastFix = TimeSpan.Zero;
            int fixes = 0;
            bool told = false, modeChecked = false;
            string? name, previous = "";
            int same = 0;
            while (true)
            {
                if (_closing) return;
                string? problem = Problem(out name, out bool on);
                if (problem is null && !modeChecked)
                {
                    // Windows may have picked another mode of the monitor; changing it can move things once more.
                    modeChecked = true;
                    DisplayModes.EnsureMode(name!, _config.Width, _config.Height, _config.RefreshRate, _log);
                    problem = Problem(out name, out on);
                }
                // Windows arranges monitors in several steps: only a judgement that holds on consecutive looks
                // counts. After a correction other software can react too (a remote-desktop agent did on the
                // development machine), so "all is well" then has to hold for longer.
                same = problem == previous ? same + 1 : 0;
                previous = problem;
                bool settled = same >= 1;
                if (problem is null && same >= (fixes > 0 ? SteadyLooksAfterFix : 1)) break;

                bool due = fixes == 0 ? on || waited.Elapsed >= AskAfter : waited.Elapsed >= lastFix + FixEvery;
                if (problem is not null && settled && due)
                {
                    if (fixes == MaxFixes || _layout is not { } saved)
                    {
                        if (!on) goto wait; // off and staying off: the user is told below; a later Win+P still works
                        GiveUp($"{problem} and that could not be corrected: {DisplayModes.Describe()}",
                            L.T("Windows 没有把虚拟显示器设成「扩展」，已撤掉虚拟显示器并恢复原来的布局；这次直接采集你的显示器。请导出诊断包反馈。", "Windows did not set the virtual display to \"Extend\"; the virtual display was removed and your original layout restored. Capturing your monitor directly this time. Please export a diagnostics package and report it."));
                        return;
                    }
                    fixes++;
                    _log.Info($"vdisplay: after {waited.ElapsedMilliseconds} ms {problem} [{DisplayModes.Describe()}]; arranging it as an extension (attempt {fixes})");
                    _log.Info($"vdisplay: {DisplayModes.MakeExtension(saved, _display.Adapter, _display.TargetId, () => _closing)}");
                    lastFix = waited.Elapsed;
                    previous = "";
                    same = 0;
                }
            wait:
                if (!told && waited.Elapsed > TellUserAfter)
                {
                    told = true;
                    _log.Info($"vdisplay: still not usable after {waited.ElapsedMilliseconds} ms: {problem} [{DisplayModes.Describe()}]");
                    _onFailed(L.T("Windows 没有把虚拟显示器设成「扩展」，现在采集的是你的显示器。可以在 Windows「设置 → 系统 → 屏幕」里把多显示器设置改成「扩展这些显示器」；请导出诊断包反馈。", "Windows did not set the virtual display to \"Extend\", so your monitor is being captured. In Windows \"Settings > System > Display\" you can set multiple displays to \"Extend these displays\"; please export a diagnostics package and report it."));
                }
                Thread.Sleep(told ? 500 : 100);
            }
            _log.Info($"vdisplay: {name} {_config.Width}×{_config.Height}@{_config.RefreshRate} is part of the desktop at {_display.Bounds} " +
                $"after {waited.ElapsedMilliseconds} ms" + (fixes > 0 ? "; Windows remembers this arrangement for the next connection" : ""));

            bool late;
            lock (_gate)
            {
                if (_closing) return;
                if (_config.MakePrimary)
                {
                    string? primary = DisplayModes.PrimaryDevice();
                    if (primary != name && DisplayModes.SetPrimary(name!, _log)) _previousPrimary = primary;
                }
                _mover = new WindowMover(() => _display.Bounds, _config.MoveGameWindows, _log);
                if (_pendingGame != IntPtr.Zero) _mover.Bring(_pendingGame);
                _ready = true;
                late = _late;
            }
            if (late) _onLateReady();
        }
        catch (Exception e)
        {
            // Runs on a pool thread: nothing may escape.
            _log.Info($"vdisplay: activation failed: {e}");
        }
    }

    /// <summary>
    /// Null when the virtual monitor extends the desktop and the user's monitors are exactly as before the session;
    /// otherwise what is wrong. <paramref name="on"/>: Windows shows something on the monitor.
    /// </summary>
    private string? Problem(out string? name, out bool on)
    {
        _display.ForgetName();
        MonitorUse use = DisplayModes.UseOf(_display.Adapter, _display.TargetId, out name);
        on = use != MonitorUse.Off;
        if (use == MonitorUse.Off)
        {
            (int paths, int connected, _) = DisplayModes.TargetState(_display.Adapter, _display.TargetId);
            return connected > 0
                ? "Windows leaves the virtual monitor switched off"
                : $"Windows does not list the virtual monitor as connected ({paths} display paths lead to it)";
        }
        if (use == MonitorUse.Duplicate) return "Windows duplicates the desktop onto the virtual monitor instead of extending it";
        if (name is null || DisplayModes.Bounds(name) is null)
        {
            on = false;
            return "Windows has not given the virtual monitor a place on the desktop yet";
        }
        string others = DisplayModes.Summary(except: name);
        return others == _layoutSummary ? null : $"Windows changed the other monitors when the virtual one was added (now: {others})";
    }

    private void GiveUp(string logText, string userText)
    {
        lock (_gate) _gaveUp = true;
        _log.Info($"vdisplay: {logText}; not using the virtual monitor");
        _display.Dispose();
        StartGuard();
        _onFailed(userText);
    }

    private void StartGuard()
    {
        lock (_gate)
        {
            if (_guardStarted) return;
            _guardStarted = true;
        }
        // Windows can recall another layout for the user's monitors once the virtual one is gone (another
        // primary, a monitor switched off), sometimes seconds later; the layout from before is put back.
        s_guarding = Task.Run(GuardLayout);
    }

    private void GuardLayout()
    {
        var watched = Stopwatch.StartNew();
        int restores = 0;
        while (watched.Elapsed < GuardDuration)
        {
            Thread.Sleep(250);
            string now = DisplayModes.Summary();
            if (now == _layoutSummary) continue;
            // Give Windows a moment to finish switching before judging the result.
            Thread.Sleep(500);
            now = DisplayModes.Summary();
            if (now == _layoutSummary) continue;
            _log.Info($"display: Windows changed the layout after the virtual monitor went away: {now}");
            if (_layout is not { } saved || restores == MaxRestores)
            {
                _log.Info(_layout is null ? "display: no saved layout to restore" : "display: giving up; please check Settings > Display");
                return;
            }
            restores++;
            int result = DisplayModes.ApplyConfig(saved.Paths, saved.PathCount, saved.Modes, saved.ModeCount);
            _log.Info(result == 0
                ? $"display: restored the layout from before the session: {DisplayModes.Summary()}"
                : $"display: restoring the layout failed (code {result})");
        }
    }
}
