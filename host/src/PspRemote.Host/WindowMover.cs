using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// While a PSP is connected, moves Steam Big Picture and the windows of games Steam starts onto the
/// virtual monitor. Every window is moved at most once, so one the user drags back stays where it is.
/// Windows that already existed when the session started are left alone, except Big Picture and the
/// running game handed to <see cref="Bring"/>.
/// </summary>
internal sealed class WindowMover : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    /// <summary>Wait after an (asynchronous) move before focusing the moved game window again.</summary>
    private static readonly TimeSpan FocusAfterMove = TimeSpan.FromMilliseconds(300);

    private readonly Func<Rectangle> _target;
    private readonly bool _moveGames;
    private readonly IPremoLog _log;
    private readonly HashSet<IntPtr> _seen = [];
    private readonly HashSet<IntPtr> _bigPictureSeen = [];
    private IntPtr _bring;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();
    private bool _disposed;

    /// <param name="target">Desktop rectangle of the virtual monitor (physical pixels).</param>
    public WindowMover(Func<Rectangle> target, bool moveGames, IPremoLog log)
    {
        _target = target;
        _moveGames = moveGames;
        _log = log;
        foreach (IntPtr hwnd in TopLevelWindows()) _seen.Add(hwnd); // pre-existing windows: only Big Picture may move
        _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.Zero, Interval);
    }

    /// <summary>
    /// Moves the game window <paramref name="hwnd"/> onto the virtual monitor even though it existed before the
    /// session (once it is no longer minimised), then focuses it again. Nothing happens when game windows are
    /// not to be moved.
    /// </summary>
    public void Bring(IntPtr hwnd)
    {
        lock (_gate)
        {
            if (_disposed || !_moveGames) return;
            _bring = hwnd;
            _seen.Remove(hwnd);
        }
    }

    /// <summary>
    /// Minimises the game windows (programs started by Steam) on <paramref name="area"/>, so removing the
    /// monitor does not drop a running game onto the user's screen. Other windows are left to Windows,
    /// which moves them to a remaining monitor.
    /// </summary>
    public static void MinimizeGamesOn(Rectangle area, IPremoLog log)
    {
        IntPtr previous = SetThreadDpiAwarenessContext(DpiAwarenessPerMonitorV2);
        try
        {
            Dictionary<int, (int Parent, string Name)>? processes = null;
            foreach (IntPtr hwnd in TopLevelWindows())
            {
                if (!IsCandidate(hwnd) || !GetWindowRect(hwnd, out RECT r)) continue;
                if (!area.Contains(new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2))) continue;
                GetWindowThreadProcessId(hwnd, out int pid);
                processes ??= ProcessTable();
                if (!processes.TryGetValue(pid, out var process) || !GameWindows.IsGameProcess(pid, processes)) continue;
                ShowWindowAsync(hwnd, SwMinimize);
                log.Info($"windows: minimised {process.Name} \"{Title(hwnd)}\" before removing the virtual monitor");
            }
        }
        finally
        {
            SetThreadDpiAwarenessContext(previous);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer.Dispose();
        }
    }

    private void Tick()
    {
        lock (_gate)
        {
            if (_disposed) return;
            IntPtr previous = SetThreadDpiAwarenessContext(DpiAwarenessPerMonitorV2);
            try
            {
                Scan();
            }
            catch (Exception e)
            {
                // A timer callback must not throw: that would end the process.
                _log.Info($"windows: scan failed: {e.Message}");
            }
            finally
            {
                SetThreadDpiAwarenessContext(previous);
            }
        }
    }

    private void Scan()
    {
        Rectangle target = _target();
        if (target.IsEmpty) return;
        Dictionary<int, (int Parent, string Name)>? processes = null;
        foreach (IntPtr hwnd in TopLevelWindows())
        {
            if (!IsCandidate(hwnd)) continue;
            GetWindowThreadProcessId(hwnd, out int pid);
            processes ??= ProcessTable();
            if (!processes.TryGetValue(pid, out var process)) continue;

            bool bigPicture = (process.Name.Equals("steamwebhelper.exe", StringComparison.OrdinalIgnoreCase)
                || process.Name.Equals("steam.exe", StringComparison.OrdinalIgnoreCase)) && IsBigPicture(hwnd);
            bool brought = !bigPicture && hwnd == _bring;
            if (bigPicture)
            {
                if (!_bigPictureSeen.Add(hwnd)) continue;
            }
            else if (brought)
            {
                _bring = IntPtr.Zero;
                _seen.Add(hwnd);
            }
            else if (!_seen.Add(hwnd) || !_moveGames || !GameWindows.IsGameProcess(pid, processes))
            {
                continue;
            }

            if (!GetWindowRect(hwnd, out RECT r)) continue;
            var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            bool there = target.Contains(new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2));
            if (!there) Move(hwnd, rect, target, bigPicture ? "Big Picture" : process.Name);
            if (brought)
            {
                string why = there ? "on the virtual monitor" : "after moving it";
                _ = Task.Run(() =>
                {
                    Thread.Sleep(FocusAfterMove);
                    GameWindows.Focus(hwnd, why, _log);
                });
            }
        }
    }

    private void Move(IntPtr hwnd, Rectangle rect, Rectangle target, string what)
    {
        Rectangle monitor = MonitorBounds(hwnd);
        bool fillsMonitor = rect.Width >= monitor.Width - 2 && rect.Height >= monitor.Height - 2;
        Rectangle place;
        if (fillsMonitor || IsZoomed(hwnd))
        {
            place = target;
        }
        else
        {
            int w = Math.Min(rect.Width, target.Width), h = Math.Min(rect.Height, target.Height);
            place = new Rectangle(target.X + (target.Width - w) / 2, target.Y + (target.Height - h) / 2, w, h);
        }

        bool ok;
        if (IsZoomed(hwnd))
        {
            // A maximised window maximises again on the monitor that holds its restored rectangle.
            var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            ok = GetWindowPlacement(hwnd, ref placement);
            if (ok)
            {
                int w = Math.Min(target.Width, placement.NormalRight - placement.NormalLeft), h = Math.Min(target.Height, placement.NormalBottom - placement.NormalTop);
                placement.NormalLeft = target.X + (target.Width - w) / 2;
                placement.NormalTop = target.Y + (target.Height - h) / 2;
                placement.NormalRight = placement.NormalLeft + w;
                placement.NormalBottom = placement.NormalTop + h;
                placement.showCmd = SwShowMaximized;
                ok = SetWindowPlacement(hwnd, ref placement);
            }
        }
        else
        {
            ok = SetWindowPos(hwnd, IntPtr.Zero, place.X, place.Y, place.Width, place.Height, SwpNoZOrder | SwpNoActivate | SwpAsyncWindowPos);
        }
        _log.Info(ok
            ? $"windows: moved {what} \"{Title(hwnd)}\" from {rect} to the virtual monitor {place}"
            : $"windows: could not move {what} \"{Title(hwnd)}\" (error {Marshal.GetLastWin32Error()}; an elevated program cannot be moved)");
    }

    /// <summary>
    /// The Big Picture window belongs to steamwebhelper.exe and is titled "Steam Big Picture Mode" (in Chinese
    /// "Steam 大屏幕模式"); for other languages it is recognised as the only Steam window that covers a monitor
    /// exactly without being maximised (a maximised Steam library window reaches past the monitor edges).
    /// </summary>
    private static bool IsBigPicture(IntPtr hwnd)
    {
        string title = Title(hwnd);
        if (title.Contains("Big Picture", StringComparison.OrdinalIgnoreCase) || title.Contains("大屏幕", StringComparison.Ordinal)) return true;
        if (title == "Steam" || IsZoomed(hwnd) || !GetWindowRect(hwnd, out RECT r)) return false;
        Rectangle monitor = MonitorBounds(hwnd);
        return !monitor.IsEmpty && r.Left == monitor.Left && r.Top == monitor.Top && r.Right == monitor.Right && r.Bottom == monitor.Bottom;
    }

    /// <summary>Bounds of the monitor showing most of the window, read live (WinForms' Screen list goes stale without a message loop).</summary>
    private static Rectangle MonitorBounds(IntPtr hwnd)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (!GetMonitorInfo(monitor, ref info)) return Rectangle.Empty;
        return Rectangle.FromLTRB(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom);
    }

    /// <summary>Visible, not minimised, unowned, not a tool window, not cloaked, larger than a tooltip.</summary>
    private static bool IsCandidate(IntPtr hwnd)
    {
        WindowFacts facts = Facts(hwnd);
        return !facts.Minimized && GameWindows.IsAppWindow(facts);
    }

    /// <summary>Reads what <see cref="GameWindows"/> judges a window by; an invisible window is not read further.</summary>
    internal static WindowFacts Facts(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd)) return new WindowFacts { Handle = hwnd };
        GetWindowThreadProcessId(hwnd, out int pid);
        bool minimized = IsIconic(hwnd);
        bool owned = GetWindow(hwnd, GwOwner) != IntPtr.Zero;
        bool tool = (GetWindowLongPtr(hwnd, GwlExStyle).ToInt64() & WsExToolWindow) != 0;
        bool cloaked = DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int value, sizeof(int)) == 0 && value != 0;
        int width = 0, height = 0;
        if (minimized)
        {
            // A minimised window is a caption-sized stub off screen; judge it by the size it is restored to.
            var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(hwnd, ref placement))
                (width, height) = (placement.NormalRight - placement.NormalLeft, placement.NormalBottom - placement.NormalTop);
        }
        else if (GetWindowRect(hwnd, out RECT r))
        {
            (width, height) = (r.Right - r.Left, r.Bottom - r.Top);
        }
        return new WindowFacts(hwnd, pid, Visible: true, minimized, owned, tool, cloaked, width, height);
    }

    internal static List<IntPtr> TopLevelWindows()
    {
        var list = new List<IntPtr>();
        EnumWindows((hwnd, _) => { list.Add(hwnd); return true; }, IntPtr.Zero);
        return list;
    }

    internal static string Title(IntPtr hwnd)
    {
        var text = new StringBuilder(256);
        GetWindowText(hwnd, text, text.Capacity);
        return text.ToString();
    }

    internal static Dictionary<int, (int Parent, string Name)> ProcessTable()
    {
        var table = new Dictionary<int, (int, string)>();
        IntPtr snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == new IntPtr(-1)) return table;
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = Marshal.SizeOf<PROCESSENTRY32>() };
            for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                table[entry.th32ProcessID] = (entry.th32ParentProcessID, entry.szExeFile);
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return table;
    }

    private const int GwOwner = 4, GwlExStyle = -20, WsExToolWindow = 0x80, DwmwaCloaked = 14;
    private const uint MonitorDefaultToNearest = 2;
    private const int SwMinimize = 6, SwShowMaximized = 3;
    private const uint SwpNoZOrder = 0x4, SwpNoActivate = 0x10, SwpAsyncWindowPos = 0x4000;
    private const uint Th32csSnapProcess = 0x2;
    private static readonly IntPtr DpiAwarenessPerMonitorV2 = new(-4);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT Monitor, Work;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length, flags, showCmd;
        public int MinX, MinY, MaxX, MaxY;
        public int NormalLeft, NormalTop, NormalRight, NormalBottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public int dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public int th32ModuleID, cntThreads, th32ParentProcessID, pcPriClassBase, dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
