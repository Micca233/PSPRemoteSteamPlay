using System.ComponentModel;
using System.Diagnostics;
using PspRemote.Premo;

namespace PspRemote.Host;

internal enum FirewallResult { AlreadyPresent, Added, Declined, Failed }

/// <summary>Inbound Windows Firewall rules: TCP and UDP 9293, and the TCP port of the gateway with its own TLS (tunnel / public address).</summary>
internal static class FirewallHelper
{
    public const string RuleName = "PSPRemoteSteamPlay";
    /// <summary>The tunnel / public address gateway's port (docs/10-self-hosted.md); replaced when the port changes.</summary>
    public const string WanRuleName = "PSPRemoteSteamPlay-WAN";

    private const int ErrorCancelled = 1223; // the user declined the UAC prompt

    public static bool RuleExists(string name = RuleName)
    {
        try
        {
            using Process netsh = Process.Start(new ProcessStartInfo("netsh.exe", $"advfirewall firewall show rule name={name}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            netsh.WaitForExit();
            return netsh.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Adds the rule with one UAC prompt when it is missing.</summary>
    public static FirewallResult EnsureRule(IPremoLog log)
    {
        if (RuleExists()) return FirewallResult.AlreadyPresent;
        string add = $"netsh advfirewall firewall add rule name={RuleName} dir=in action=allow localport={PremoOptions.DefaultPort} protocol=";
        FirewallResult result = RunElevated($"{add}TCP & {add}UDP", log);
        if (result != FirewallResult.Added) return result;
        bool added = RuleExists();
        log.Info(added ? $"firewall: inbound rule {RuleName} added for TCP/UDP {PremoOptions.DefaultPort}" : "firewall: netsh ran but the rule is still missing");
        return added ? FirewallResult.Added : FirewallResult.Failed;
    }

    /// <summary>Allows inbound TCP <paramref name="port"/> (replacing an earlier port) with one UAC prompt.</summary>
    public static FirewallResult SetWanRule(int port, IPremoLog log)
    {
        const string netsh = "netsh advfirewall firewall";
        FirewallResult result = RunElevated(
            $"{netsh} delete rule name={WanRuleName} & {netsh} add rule name={WanRuleName} dir=in action=allow protocol=TCP localport={port}", log);
        if (result != FirewallResult.Added) return result;
        bool added = RuleExists(WanRuleName);
        log.Info(added ? $"firewall: inbound rule {WanRuleName} set to TCP {port}" : $"firewall: netsh ran but {WanRuleName} is still missing");
        return added ? FirewallResult.Added : FirewallResult.Failed;
    }

    /// <returns>Added when the commands ran (the caller checks the outcome), else Declined or Failed.</returns>
    private static FirewallResult RunElevated(string commands, IPremoLog log)
    {
        try
        {
            using Process? elevated = Process.Start(new ProcessStartInfo("cmd.exe", $"/c {commands}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            elevated?.WaitForExit();
            return FirewallResult.Added;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
        {
            log.Info("firewall: the user declined the elevation prompt; no rule was added");
            return FirewallResult.Declined;
        }
        catch (Win32Exception e)
        {
            log.Info($"firewall: could not run netsh elevated: {e.Message}");
            return FirewallResult.Failed;
        }
    }
}
