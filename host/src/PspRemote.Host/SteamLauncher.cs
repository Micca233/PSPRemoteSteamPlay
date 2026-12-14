using System.ComponentModel;
using System.Diagnostics;
using PspRemote.Premo;

namespace PspRemote.Host;

internal static class SteamLauncher
{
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
