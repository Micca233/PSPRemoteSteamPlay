using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PspRemote.Host;

/// <summary>
/// Installs and removes the bundled SudoVDA driver (drivers\sudovda). Both need administrator rights:
/// the tray starts this program elevated with <see cref="InstallArgument"/> or <see cref="UninstallArgument"/>.
/// SudoVDA is self-signed, so installing adds its certificate to the machine's Trusted Root and
/// Trusted Publisher stores; uninstalling removes them again.
/// </summary>
internal static class VirtualDisplayDriver
{
    public const string InstallArgument = "--install-vdd", UninstallArgument = "--uninstall-vdd";

    private const string HardwareId = @"root\sudomaker\sudovda";
    private const string DisplayClassGuid = "4D36E968-E325-11CE-BFC1-08002BE10318";

    public static string BundleDirectory => Path.Combine(AppContext.BaseDirectory, "drivers", "sudovda");

    public static bool Bundled => File.Exists(Path.Combine(BundleDirectory, "SudoVDA.inf")) && File.Exists(Path.Combine(BundleDirectory, "nefconc.exe"));

    /// <summary>Runs this program elevated for <paramref name="argument"/>; returns its exit code and output, or null when the user declined UAC.</summary>
    public static (int ExitCode, string Output)? RunElevated(string argument)
    {
        string log = Path.Combine(Path.GetTempPath(), $"pspremote-vdd-{Environment.ProcessId}.log");
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{argument} \"{log}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process is null) return null;
            process.WaitForExit();
            string output = File.Exists(log) ? File.ReadAllText(log) : "";
            return (process.ExitCode, output);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) // ERROR_CANCELLED: UAC declined
        {
            return null;
        }
        finally
        {
            try { File.Delete(log); }
            catch (IOException) { }
        }
    }

    /// <summary>Entry point of the elevated process. Writes its progress to <paramref name="logPath"/>.</summary>
    public static int RunElevatedCommand(string argument, string logPath)
    {
        var log = new StringBuilder();
        int code;
        try
        {
            code = argument == InstallArgument ? Install(log) : Uninstall(log);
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
        if (!Bundled)
        {
            log.AppendLine($"driver files missing in {BundleDirectory}");
            return 2;
        }
        using var certificate = new X509Certificate2(Path.Combine(BundleDirectory, "sudovda.cer"));
        foreach (StoreName store in new[] { StoreName.Root, StoreName.TrustedPublisher })
        {
            using var certificates = new X509Store(store, StoreLocation.LocalMachine);
            certificates.Open(OpenFlags.ReadWrite);
            certificates.Add(certificate);
            log.AppendLine($"certificate {certificate.Subject} ({certificate.Thumbprint}) added to LocalMachine\\{store}");
        }
        // A stale device node from an older install would keep the old driver bound.
        Nefcon(log, "--remove-device-node", "--hardware-id", HardwareId, "--class-guid", DisplayClassGuid);
        int created = Nefcon(log, "--create-device-node", "--class-name", "Display", "--class-guid", DisplayClassGuid, "--hardware-id", HardwareId);
        int installed = Nefcon(log, "--install-driver", "--inf-path", Path.Combine(BundleDirectory, "SudoVDA.inf"));
        if (created != 0 || installed != 0) return 3;

        for (int i = 0; i < 50 && !VirtualDisplay.DriverInstalled; i++) Thread.Sleep(200);
        bool ready = VirtualDisplay.DriverInstalled;
        log.AppendLine(ready ? "driver ready" : "driver installed but its device did not appear within 10 s");
        return ready ? 0 : 4;
    }

    private static int Uninstall(StringBuilder log)
    {
        Nefcon(log, "--remove-device-node", "--hardware-id", HardwareId, "--class-guid", DisplayClassGuid);
        if (Bundled) Nefcon(log, "--uninstall-driver", "--inf-path", Path.Combine(BundleDirectory, "SudoVDA.inf"));
        string cer = Path.Combine(BundleDirectory, "sudovda.cer");
        if (File.Exists(cer))
        {
            using var certificate = new X509Certificate2(cer);
            foreach (StoreName store in new[] { StoreName.Root, StoreName.TrustedPublisher })
            {
                using var certificates = new X509Store(store, StoreLocation.LocalMachine);
                certificates.Open(OpenFlags.ReadWrite);
                certificates.Remove(certificate);
                log.AppendLine($"certificate {certificate.Thumbprint} removed from LocalMachine\\{store}");
            }
        }
        return VirtualDisplay.DriverInstalled ? 5 : 0;
    }

    /// <summary>Runs the bundled nefconc (device-node and driver installation tool); also used for the virtual speaker.</summary>
    internal static int Nefcon(StringBuilder log, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(BundleDirectory, "nefconc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        log.AppendLine($"nefconc {string.Join(' ', arguments)} -> {process.ExitCode} {output.Trim()}");
        return process.ExitCode;
    }
}
