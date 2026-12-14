using System.ComponentModel;
using System.Diagnostics;
using PspRemote.Premo;

namespace PspRemote.Host;

internal static class SteamLauncher
{
    /// <summary>
    /// Called once the PSP receives video. A game that is already running (started before this session, or
    /// minimised when the PSP last left) is brought forward, onto the virtual monitor when there is one;
    /// otherwise Big Picture is opened when <paramref name="openBigPicture"/>. True when Big Picture was requested.
    /// </summary>
    public static bool ShowGameOrBigPicture(bool openBigPicture, SessionScreen? screen, IPremoLog log)
    {
        if (GameWindows.FindRunning() is { } game)
        {
            log.Info(openBigPicture
                ? $"steam: {game.Exe} is running; focusing its window instead of opening Big Picture"
                : $"steam: {game.Exe} is running; focusing its window");
            screen?.BringGame(game.Handle);
            _ = Task.Run(() => GameWindows.Focus(game.Handle, "at session start", log));
            return false;
        }
        if (!openBigPicture) return false;
        log.Info("steam: no game is running; opening Big Picture");
        // Starting Steam can take seconds; it must not hold up the video stream.
        _ = Task.Run(() => OpenBigPicture(log));
        return true;
    }

    /// <summary>Asks Steam to enter Big Picture mode (starting Steam when needed). Failures are only logged.</summary>
    public static void OpenBigPicture(IPremoLog log)
    {
        try
        {
            using Process? started = Process.Start(new ProcessStartInfo("steam://open/bigpicture") { UseShellExecute = true });
            log.Info("steam: requested Big Picture mode");
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            log.Info($"steam: could not open Big Picture mode (is Steam installed?): {e.Message}");
        }
    }
}
