using System.Text;

namespace PspRemote.Host;

/// <summary>Where the plugin lives, as the PSP names it: the PSP Go's system storage, or a Memory Stick (Duo, or a PSP Go's M2).</summary>
internal enum PspDevice { Ef0, Ms0 }

/// <param name="Root">Drive root, e.g. "F:\".</param>
/// <param name="HasPlugin">seplugins\premo_direct exists: this is where the plugin went before.</param>
/// <param name="HasArk">PSP\SAVEDATA\ARK_01234 exists: ARK keeps its files on this storage.</param>
/// <param name="GuessedDevice">What the PSP likely calls this storage, from the paths in its PLUGINS.TXT files.</param>
internal sealed record PspDrive(string Root, string Label, long TotalBytes, bool HasPlugin, bool HasArk, PspDevice GuessedDevice)
{
    public string Describe()
    {
        string label = string.IsNullOrWhiteSpace(Label) ? "" : L.T($"「{Label}」", $"\"{Label}\"");
        string hint = HasPlugin ? L.T("，已经放过本插件", ", plugin already installed") : HasArk ? L.T("，有 ARK 的文件", ", has ARK files") : "";
        return $"{Root} {label} {TotalBytes / 1e9:0.0} GB{hint}";
    }
}

internal enum PluginLineChange { AlreadyEnabled, Enabled, Added }

/// <param name="Line">The PLUGINS.TXT line that is now in effect.</param>
internal sealed record PluginLineResult(PluginLineChange Change, string File, string Line);

/// <summary>A PSP's storage in USB mode: finding it, and ARK's PLUGINS.TXT on it.</summary>
internal static class PspStorage
{
    public const string PluginFileName = "premo_direct.prx";
    private static readonly string[] OnValues = ["1", "on", "true", "enabled"];
    private static readonly PspDevice[] Devices = [PspDevice.Ef0, PspDevice.Ms0];

    /// <summary>"ef0" or "ms0".</summary>
    public static string Name(PspDevice device) => device == PspDevice.Ef0 ? "ef0" : "ms0";

    public static bool TryParseDevice(string text, out PspDevice device)
    {
        foreach (PspDevice d in Devices)
        {
            if (!text.Trim().TrimEnd(':').Equals(Name(d), StringComparison.OrdinalIgnoreCase)) continue;
            device = d;
            return true;
        }
        device = PspDevice.Ms0;
        return false;
    }

    public static string PluginPath(PspDevice device) => $"{Name(device)}:/seplugins/premo_direct/{PluginFileName}";
    public static string PluginLine(PspDevice device) => $"vsh, {PluginPath(device)}, on";

    /// <summary>Removable drives with a PSP folder, the one that had the plugin or ARK's files first.</summary>
    public static IReadOnlyList<PspDrive> Find()
    {
        var found = new List<PspDrive>();
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Removable || !d.IsReady || !Directory.Exists(Path.Combine(d.RootDirectory.FullName, "PSP"))) continue;
                found.Add(Probe(d.RootDirectory.FullName, d.VolumeLabel, d.TotalSize));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return Rank(found);
    }

    /// <exception cref="IOException">A PLUGINS.TXT cannot be read.</exception>
    public static PspDrive Probe(string root, string label, long totalBytes) => new(root, label, totalBytes,
        Directory.Exists(Path.Combine(root, "seplugins", "premo_direct")),
        Directory.Exists(Path.Combine(root, "PSP", "SAVEDATA", "ARK_01234")),
        GuessDeviceAt(root));

    /// <summary><see cref="GuessDevice(IEnumerable{string})"/> for the PLUGINS.TXT files on the storage at <paramref name="root"/>.</summary>
    /// <exception cref="IOException">A PLUGINS.TXT cannot be read.</exception>
    public static PspDevice GuessDeviceAt(string root) =>
        GuessDevice(PluginsFiles(root).Where(File.Exists).Select(f => File.ReadAllText(f, Encoding.Latin1)));

    public static IReadOnlyList<PspDrive> Rank(IEnumerable<PspDrive> drives) =>
        drives.OrderByDescending(d => d.HasPlugin).ThenByDescending(d => d.HasArk).ThenBy(d => d.Root, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// What the PSP calls the storage these PLUGINS.TXT texts are on: a premo_direct line names it; otherwise the device most
    /// of the other plugins' paths use; ms0 when nothing tells (every model has a Memory Stick slot).
    /// </summary>
    public static PspDevice GuessDevice(IEnumerable<string> pluginsTexts)
    {
        int ef0 = 0, ms0 = 0;
        foreach (string text in pluginsTexts)
        {
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith(';')) continue;
                string[] parts = line.Split(',');
                if (parts.Length < 2) continue;
                string path = parts[1].Trim();
                if (PremoDevice(path) is PspDevice premo) return premo;
                if (path.StartsWith("ef0:", StringComparison.OrdinalIgnoreCase)) ef0++;
                else if (path.StartsWith("ms0:", StringComparison.OrdinalIgnoreCase)) ms0++;
            }
        }
        return ef0 > ms0 ? PspDevice.Ef0 : PspDevice.Ms0;
    }

    /// <summary>
    /// Makes ARK load premo_direct.prx from <paramref name="device"/> in the XMB. ARK reads both SEPLUGINS\PLUGINS.TXT and its
    /// save-data copy, so a line in either counts. A premo_direct line that is disabled, not for vsh, or names the other
    /// device is switched to "vsh, &lt;device&gt;:/…, on" in place; otherwise the line is appended to SEPLUGINS\PLUGINS.TXT.
    /// A changed file is backed up once as PLUGINS.TXT.bak. Bytes outside the edited line stay as they were.
    /// </summary>
    /// <exception cref="IOException">The file cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be written.</exception>
    public static PluginLineResult EnsurePluginLine(string root, PspDevice device)
    {
        string wanted = PluginLine(device);
        string[] files = PluginsFiles(root);
        var texts = new List<(string File, string[] Lines)>();
        foreach (string file in files)
            if (File.Exists(file)) texts.Add((file, File.ReadAllText(file, Encoding.Latin1).Split('\n'))); // byte-preserving: only ASCII is edited

        foreach ((string file, string[] lines) in texts)
            if (lines.Any(l => IsEnabledLine(l, device))) return new PluginLineResult(PluginLineChange.AlreadyEnabled, file, wanted);

        foreach ((string file, string[] lines) in texts)
        {
            for (int i = 0; i < lines.Length; i++)
            {
                string[] parts = lines[i].TrimEnd('\r').Split(',');
                if (parts.Length < 2 || PremoDevice(parts[1].Trim()) is null) continue;
                lines[i] = wanted + (lines[i].EndsWith('\r') ? "\r" : "");
                Write(file, string.Join('\n', lines));
                return new PluginLineResult(PluginLineChange.Enabled, file, wanted);
            }
        }

        string main = files[0];
        string existing = texts.Count > 0 && texts[0].File == main ? string.Join('\n', texts[0].Lines) : "";
        string newline = existing.Length == 0 || existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (existing.Length > 0 && !existing.EndsWith('\n')) existing += newline;
        Directory.CreateDirectory(Path.GetDirectoryName(main)!);
        Write(main, existing + wanted + newline);
        return new PluginLineResult(PluginLineChange.Added, main, wanted);
    }

    /// <summary>SEPLUGINS\PLUGINS.TXT first, then ARK's save-data copy.</summary>
    private static string[] PluginsFiles(string root) =>
        [Path.Combine(root, "SEPLUGINS", "PLUGINS.TXT"), Path.Combine(root, "PSP", "SAVEDATA", "ARK_01234", "PLUGINS.TXT")];

    private static PspDevice? PremoDevice(string path)
    {
        foreach (PspDevice d in Devices)
            if (path.Equals(PluginPath(d), StringComparison.OrdinalIgnoreCase)) return d;
        return null;
    }

    private static bool IsEnabledLine(string line, PspDevice device)
    {
        string[] parts = line.TrimEnd('\r').Split(',');
        return parts.Length >= 3 && parts[0].Trim().Equals("vsh", StringComparison.OrdinalIgnoreCase) &&
               parts[1].Trim().Equals(PluginPath(device), StringComparison.OrdinalIgnoreCase) &&
               OnValues.Contains(parts[2].Trim().ToLowerInvariant());
    }

    private static void Write(string file, string text)
    {
        string backup = file + ".bak";
        if (File.Exists(file) && !File.Exists(backup)) File.Copy(file, backup);
        File.WriteAllText(file, text, Encoding.Latin1);
    }
}
