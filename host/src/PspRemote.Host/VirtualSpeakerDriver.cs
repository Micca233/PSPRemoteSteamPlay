using System.Text;

namespace PspRemote.Host;

/// <summary>
/// Installs the virtual speaker (<see cref="SessionSpeaker"/>) on a PC where Steam has not done so yet:
/// Steam only sets up its "Steam Streaming Speakers" the first time its own Remote Play hosts a game, but
/// the driver files come with every Steam installation. Needs administrator rights: the tray starts this
/// program elevated with <see cref="InstallArgument"/>.
/// </summary>
internal static class VirtualSpeakerDriver
{
    public const string InstallArgument = "--install-vspk";

    private const string HardwareId = @"ROOT\SteamStreamingSpeakers";
    private const string MediaClassGuid = "4D36E96C-E325-11CE-BFC1-08002BE10318";

    /// <summary>Valve's driver package, put there by the Steam client.</summary>
    public static string InfPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86), "Steam", "drivers", "Windows10", "x64", "SteamStreamingSpeakers.inf");

    /// <summary>True when the driver files and the bundled installer tool are both there.</summary>
    public static bool Installable => File.Exists(InfPath) && VirtualDisplayDriver.Bundled;

    /// <summary>Entry point of the elevated process. Writes its progress to <paramref name="logPath"/>.</summary>
    public static int RunElevatedCommand(string logPath)
    {
        var log = new StringBuilder();
        int code;
        try
        {
            code = Install(log);
        }
        catch (Exception e)
        {
            log.AppendLine($"failed: {e}");
            code = 1;
        }
        File.WriteAllText(logPath, log.ToString());
        return code;
    }

    private static int Install(StringBuilder log)
    {
        if (SessionSpeaker.FindDeviceId() is not null)
        {
            log.AppendLine("the virtual speaker is already installed");
            return 0;
        }
        if (!Installable)
        {
            log.AppendLine($"driver files missing: {InfPath}");
            return 2;
        }
        // Windows likes to make a newly installed playback device the default one; that must not stick.
        Dictionary<NAudio.CoreAudioApi.Role, string> before = SessionSpeaker.Defaults();
        int created = VirtualDisplayDriver.Nefcon(log, "--create-device-node", "--class-name", "MEDIA", "--class-guid", MediaClassGuid, "--hardware-id", HardwareId);
        int installed = VirtualDisplayDriver.Nefcon(log, "--install-driver", "--inf-path", InfPath);
        if (created != 0 || installed != 0) return 3;

        for (int i = 0; i < 75 && SessionSpeaker.FindDeviceId() is null; i++) Thread.Sleep(200);
        bool ready = SessionSpeaker.FindDeviceId() is not null;
        log.AppendLine(ready ? "virtual speaker ready" : "driver installed but its playback device did not appear within 15 s");
        if (ready)
        {
            Thread.Sleep(3000); // Windows switches the default a moment after the device appears
            Dictionary<NAudio.CoreAudioApi.Role, string> after = SessionSpeaker.Defaults();
            foreach ((NAudio.CoreAudioApi.Role role, string id) in before)
            {
                if (after.GetValueOrDefault(role) == id) continue;
                SessionSpeaker.SetDefault(id, role);
                log.AppendLine($"default playback device ({role}) set back to the one from before the installation");
            }
        }
        return ready ? 0 : 4;
    }
}
