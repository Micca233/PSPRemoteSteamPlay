namespace PspRemote.Host;

/// <summary>Finds the ffmpeg executable used for capture and encoding.</summary>
public static class FfmpegLocator
{
    public const string EnvironmentVariable = "PSPREMOTE_FFMPEG";

    /// <summary>Bundled copy next to the exe, then PSPREMOTE_FFMPEG, then PATH; null when none exists.</summary>
    public static string? Find()
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        if (File.Exists(bundled)) return bundled;

        string? fromEnv = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv)) return Path.GetFullPath(fromEnv);

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate;
            try { candidate = Path.Combine(dir.Trim().Trim('"'), "ffmpeg.exe"); }
            catch (ArgumentException) { continue; }
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
