using Microsoft.Win32;

namespace PspRemote.Host;

/// <summary>"Start with Windows" through the per-user Run key; such a start stays in the tray (<c>--tray</c>).</summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void Set(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(HostConfig.AppName, $"\"{Environment.ProcessPath}\" {CommandLine.TrayArgument}");
        else key.DeleteValue(HostConfig.AppName, throwOnMissingValue: false);
    }
}
