using System.Text;

namespace PspRemote.Host;

/// <param name="Root">Drive root, e.g. "F:\".</param>
/// <param name="HasPlugin">seplugins\premo_direct exists: this is where the plugin went before.</param>
/// <param name="HasArk">PSP\SAVEDATA\ARK_01234 exists: ARK keeps its files on this storage.</param>
internal sealed record PspDrive(string Root, string Label, long TotalBytes, bool HasPlugin, bool HasArk)
{
    public string Describe()
    {
        string label = string.IsNullOrWhiteSpace(Label) ? "" : L.T($"「{Label}」", $"\"{Label}\"");
        string hint = HasPlugin ? L.T("，已经放过本插件", ", plugin already installed") : HasArk ? L.T("，有 ARK 的文件", ", has ARK files") : "";
        return $"{Root} {label} {TotalBytes / 1e9:0.0} GB{hint}";
    }
}

internal enum PluginLineChange { AlreadyEnabled, Enabled, Added }

internal sealed record PluginLineResult(PluginLineChange Change, string File);

/// <summary>A PSP's storage in USB mode: finding it, and ARK's PLUGINS.TXT on it.</summary>
internal static class PspStorage
{
    public const string PluginPath = "ef0:/seplugins/premo_direct/premo_direct.prx";
    public const string PluginLine = "vsh, " + PluginPath + ", on";
    private static readonly string[] OnValues = ["1", "on", "true", "enabled"];

    /// <summary>Removable drives with a PSP folder, the likeliest PSP Go internal storage first.</summary>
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

    public static PspDrive Probe(string root, string label, long totalBytes) => new(root, label, totalBytes,
        Directory.Exists(Path.Combine(root, "seplugins", "premo_direct")),
        Directory.Exists(Path.Combine(root, "PSP", "SAVEDATA", "ARK_01234")));

    public static IReadOnlyList<PspDrive> Rank(IEnumerable<PspDrive> drives) =>
        drives.OrderByDescending(d => d.HasPlugin).ThenByDescending(d => d.HasArk).ThenBy(d => d.Root, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Makes ARK load premo_direct.prx in the XMB. ARK reads both SEPLUGINS\PLUGINS.TXT and its save-data copy, so a line in
    /// either counts; a disabled or non-vsh line is switched to "vsh, …, on" in place; otherwise the line is appended to
    /// SEPLUGINS\PLUGINS.TXT. A changed file is backed up once as PLUGINS.TXT.bak. Bytes outside the edited line stay as they were.
    /// </summary>
    /// <exception cref="IOException">The file cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be written.</exception>
    public static PluginLineResult EnsurePluginLine(string root)
    {
        string main = Path.Combine(root, "SEPLUGINS", "PLUGINS.TXT");
        string[] files = [main, Path.Combine(root, "PSP", "SAVEDATA", "ARK_01234", "PLUGINS.TXT")];
        foreach (string file in files)
        {
            if (!File.Exists(file)) continue;
            string text = File.ReadAllText(file, Encoding.Latin1); // byte-preserving: only ASCII is edited
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                string[] parts = line.Split(',');
                if (parts.Length < 2 || !parts[1].Trim().Equals(PluginPath, StringComparison.OrdinalIgnoreCase)) continue;
                bool enabled = parts.Length >= 3 && parts[0].Trim().Equals("vsh", StringComparison.OrdinalIgnoreCase) &&
                               OnValues.Contains(parts[2].Trim().ToLowerInvariant());
                if (enabled) return new PluginLineResult(PluginLineChange.AlreadyEnabled, file);
                lines[i] = PluginLine + (lines[i].EndsWith('\r') ? "\r" : "");
                Write(file, string.Join('\n', lines));
                return new PluginLineResult(PluginLineChange.Enabled, file);
            }
        }

        string existing = File.Exists(main) ? File.ReadAllText(main, Encoding.Latin1) : "";
        string newline = existing.Length == 0 || existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (existing.Length > 0 && !existing.EndsWith('\n')) existing += newline;
        Directory.CreateDirectory(Path.GetDirectoryName(main)!);
        Write(main, existing + PluginLine + newline);
        return new PluginLineResult(PluginLineChange.Added, main);
    }

    private static void Write(string file, string text)
    {
        string backup = file + ".bak";
        if (File.Exists(file) && !File.Exists(backup)) File.Copy(file, backup);
        File.WriteAllText(file, text, Encoding.Latin1);
    }
}
