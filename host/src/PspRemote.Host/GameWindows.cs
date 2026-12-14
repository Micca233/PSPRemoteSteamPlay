using System.Runtime.InteropServices;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>What <see cref="GameWindows"/> needs to know about one top-level window.</summary>
/// <param name="Width">Size of the window; for a minimised one the size it gets back when restored.</param>
internal readonly record struct WindowFacts(IntPtr Handle, int ProcessId, bool Visible, bool Minimized, bool Owned, bool ToolWindow, bool Cloaked, int Width, int Height);

/// <summary>A running game's main window, found when a PSP connects.</summary>
internal readonly record struct RunningGame(IntPtr Handle, string Exe, string Title);

/// <summary>
/// Which windows belong to games: programs Steam started (descendants of steam.exe other than Steam's own
/// helpers). <see cref="Pick"/> chooses the game to show when a PSP connects; <see cref="Focus"/> brings it forward.
/// </summary>
internal static class GameWindows
{
    /// <summary>Steam's own processes: their windows are never "game windows".</summary>
    private static readonly HashSet<string> SteamProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam.exe", "steamwebhelper.exe", "steamservice.exe", "gameoverlayui.exe", "gameoverlayui64.exe",
        "steamerrorreporter.exe", "steamerrorreporter64.exe", "fossilize_replay.exe", "x86launcher.exe", "x64launcher.exe",
        "streaming_client.exe", "vrmonitor.exe", "vrserver.exe", "vrcompositor.exe", "vrdashboard.exe", "vrstartup.exe", "vrwebhelper.exe",
    };

    private const int FocusAttempts = 8;
    private static readonly TimeSpan FocusRetry = TimeSpan.FromMilliseconds(250);
    private static readonly object s_focusGate = new();

    /// <summary>A program Steam started, not one of Steam's own processes.</summary>
    public static bool IsGameProcess(int pid, IReadOnlyDictionary<int, (int Parent, string Name)> processes)
        => processes.TryGetValue(pid, out var process) && !SteamProcesses.Contains(process.Name) && DescendsFromSteam(pid, processes);

    /// <summary>Visible (possibly minimised), unowned, not a tool window, not cloaked, larger than a tooltip.</summary>
    public static bool IsAppWindow(in WindowFacts w)
        => w.Visible && !w.Owned && !w.ToolWindow && !w.Cloaked && w.Width >= 160 && w.Height >= 120;

    /// <summary>
    /// The game window to show: the foreground window when it is a game's, else the topmost game window
    /// (<paramref name="zOrder"/> lists windows top to bottom, as EnumWindows does), minimised ones included.
    /// Null when no game is running.
    /// </summary>
    public static WindowFacts? Pick(IReadOnlyList<WindowFacts> zOrder, IntPtr foreground, IReadOnlyDictionary<int, (int Parent, string Name)> processes)
    {
        WindowFacts? topmost = null;
        foreach (WindowFacts w in zOrder)
        {
            if (!IsAppWindow(w) || !IsGameProcess(w.ProcessId, processes)) continue;
            if (w.Handle == foreground) return w;
            topmost ??= w;
        }
        return topmost;
    }

    /// <summary>The window of a game that is running now (started before or during the session), or null.</summary>
    public static RunningGame? FindRunning()
    {
        var processes = WindowMover.ProcessTable();
        var windows = WindowMover.TopLevelWindows().Select(WindowMover.Facts).ToList();
        if (Pick(windows, GetForegroundWindow(), processes) is not { } game) return null;
        return new RunningGame(game.Handle, processes[game.ProcessId].Name, WindowMover.Title(game.Handle));
    }

    /// <summary>
    /// Restores <paramref name="hwnd"/> when minimised and makes it the foreground window, retrying for about
    /// two seconds (a new monitor can take the focus away while Windows arranges it). Logs the outcome.
    /// </summary>
    public static void Focus(IntPtr hwnd, string why, IPremoLog log)
    {
        try
        {
            lock (s_focusGate)
            {
                bool restored = false;
                for (int attempt = 1; attempt <= FocusAttempts; attempt++)
                {
                    if (!IsWindow(hwnd))
                    {
                        log.Info("windows: the game window closed before it could be focused");
                        return;
                    }
                    if (IsIconic(hwnd))
                    {
                        // Restoring is asynchronous: the window counts as focused once it is no longer minimised.
                        ShowWindowAsync(hwnd, SwRestore);
                        if (!restored) log.Info($"windows: restoring the minimised game window \"{WindowMover.Title(hwnd)}\"");
                        restored = true;
                    }
                    if (TryForeground(hwnd) && !IsIconic(hwnd))
                    {
                        log.Info($"windows: focused the game window \"{WindowMover.Title(hwnd)}\" {why} (attempt {attempt})");
                        return;
                    }
                    Thread.Sleep(FocusRetry);
                }
                log.Info($"windows: could not focus the game window \"{WindowMover.Title(hwnd)}\" {why}; \"{WindowMover.Title(GetForegroundWindow())}\" keeps the focus");
            }
        }
        catch (Exception e)
        {
            // Runs on pool threads: nothing may escape.
            log.Info($"windows: focusing the game window failed: {e.Message}");
        }
    }

    private static bool DescendsFromSteam(int pid, IReadOnlyDictionary<int, (int Parent, string Name)> processes)
    {
        var visited = new HashSet<int>();
        while (processes.TryGetValue(pid, out var p) && visited.Add(pid))
        {
            if (p.Name.Equals("steam.exe", StringComparison.OrdinalIgnoreCase)) return true;
            pid = p.Parent;
        }
        return false;
    }

    /// <summary>
    /// Windows only lets the foreground process hand the foreground on. Sharing input state with the foreground
    /// thread lifts that; when it does not, a synthetic Alt tap counts as user input to this process.
    /// </summary>
    private static bool TryForeground(IntPtr hwnd)
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground == hwnd) return true;
        int self = GetCurrentThreadId();
        int other = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
        bool attached = other != 0 && other != self && AttachThreadInput(self, other, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(self, other, false);
        }
        if (GetForegroundWindow() == hwnd) return true;

        keybd_event(VkMenu, 0, KeyEventFExtendedKey, UIntPtr.Zero);
        SetForegroundWindow(hwnd);
        keybd_event(VkMenu, 0, KeyEventFExtendedKey | KeyEventFKeyUp, UIntPtr.Zero);
        return GetForegroundWindow() == hwnd;
    }

    private const int SwRestore = 9;
    private const byte VkMenu = 0x12;
    private const uint KeyEventFExtendedKey = 0x1, KeyEventFKeyUp = 0x2;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(int attach, int attachTo, bool on);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extraInfo);
    [DllImport("kernel32.dll")] private static extern int GetCurrentThreadId();
}
