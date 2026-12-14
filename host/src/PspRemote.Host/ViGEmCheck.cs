using System.ComponentModel;
using System.Diagnostics;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Exceptions;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>Opens the ViGEmBus driver, offering to install it when it is missing.</summary>
internal static class ViGEmCheck
{
    public const string InstallerFileName = "ViGEmBus_1.22.0_x64_x86_arm64.exe";
    public const string ReleasesUrl = "https://github.com/nefarius/ViGEmBus/releases";

    public static string InstallerPath => Path.Combine(AppContext.BaseDirectory, "drivers", InstallerFileName);

    /// <summary>Null when the driver is unavailable; the host then runs without pad injection.</summary>
    /// <param name="interactive">May show dialogs (tray mode). Console mode only logs.</param>
    public static ViGEmClient? TryCreateClient(bool interactive, IPremoLog log)
    {
        ViGEmClient? client = TryOpen(log, out bool busMissing);
        if (client is not null || !busMissing) return client;

        if (!interactive)
        {
            log.Info($"pad: ViGEmBus driver is not installed; no virtual controller. Install it from {ReleasesUrl}");
            return null;
        }
        if (!File.Exists(InstallerPath))
        {
            log.Info($"pad: ViGEmBus driver is not installed and {InstallerPath} is missing");
            MessageBox.Show(
                L.T($"没有检测到 ViGEmBus 手柄驱动，随包的安装程序也不存在。\n\n请到 {ReleasesUrl} 下载并安装 ViGEmBus，然后重新启动本程序。\n\n本次运行画面和声音不受影响，但 PSP 的按键不会起作用。", $"The ViGEmBus controller driver was not detected, and the bundled installer is missing.\n\nDownload and install ViGEmBus from {ReleasesUrl}, then restart this program.\n\nVideo and sound work this time, but the PSP buttons won't."),
                "PSPRemoteSteamPlay", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
        DialogResult answer = MessageBox.Show(
            L.T("没有检测到 ViGEmBus 手柄驱动。PSP 的按键需要它才能变成虚拟 Xbox 360 手柄。\n\n现在安装吗？（选「否」则本次运行只有画面和声音）", "The ViGEmBus controller driver was not detected. The PSP buttons need it to act as a virtual Xbox 360 controller.\n\nInstall it now? (Choose \"No\" for video and sound only this time.)"),
            "PSPRemoteSteamPlay", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
        {
            log.Info("pad: the user declined the ViGEmBus installation; no virtual controller for this run");
            return null;
        }
        if (!RunInstaller(log)) return null;

        client = TryOpen(log, out _);
        if (client is null)
        {
            MessageBox.Show(L.T("驱动安装后仍然无法连接 ViGEmBus。请重新启动电脑后再运行本程序。", "Still can't connect to ViGEmBus after installing the driver. Restart the computer, then run this program again."),
                "PSPRemoteSteamPlay", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return client;
    }

    private static ViGEmClient? TryOpen(IPremoLog log, out bool busMissing)
    {
        busMissing = false;
        try
        {
            return new ViGEmClient();
        }
        catch (VigemBusNotFoundException)
        {
            busMissing = true;
            return null;
        }
        catch (Exception e) when (e is VigemBusAccessFailedException or VigemBusVersionMismatchException or VigemAllocFailedException or DllNotFoundException)
        {
            log.Info($"pad: cannot open ViGEmBus ({e.GetType().Name}: {e.Message}); no virtual controller");
            return null;
        }
    }

    private static bool RunInstaller(IPremoLog log)
    {
        try
        {
            using Process? installer = Process.Start(new ProcessStartInfo(InstallerPath) { UseShellExecute = true });
            if (installer is null) return false;
            installer.WaitForExit();
            log.Info($"pad: ViGEmBus installer exited with code {installer.ExitCode}");
            return true;
        }
        catch (Win32Exception e)
        {
            log.Info($"pad: ViGEmBus installer did not run: {e.Message}");
            return false;
        }
    }
}
