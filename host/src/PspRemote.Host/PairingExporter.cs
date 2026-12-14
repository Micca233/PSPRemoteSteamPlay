using PspRemote.Premo;

namespace PspRemote.Host;

/// <param name="Directory">The PSPREMOTE_PAIR directory that was written.</param>
/// <param name="EbootCopied">False when the bundled EBOOT.PBP was missing; only pair.dat was written.</param>
public sealed record PairingExportResult(string Directory, bool EbootCopied, string BundledEbootPath);

/// <summary>Writes the PSP pairing program and this host's pair.dat to a Memory Stick (or PSP Go storage) root.</summary>
public sealed class PairingExporter
{
    public const string RelativeDirectory = @"PSP\GAME\PSPREMOTE_PAIR";
    public const string EbootFileName = "EBOOT.PBP";
    public const string PairFileName = "pair.dat";

    private readonly HostConfig _config;
    private readonly string _bundledEboot;

    /// <param name="bundledEbootPath">Defaults to the copy shipped next to the exe.</param>
    public PairingExporter(HostConfig config, string? bundledEbootPath = null)
    {
        _config = config;
        _bundledEboot = bundledEbootPath ?? Path.Combine(AppContext.BaseDirectory, "psp", RelativeDirectory, EbootFileName);
    }

    /// <param name="targetRoot">Drive root of the PSP in USB mode, e.g. "F:\".</param>
    /// <exception cref="IOException">The target cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The target cannot be written.</exception>
    public PairingExportResult Export(string targetRoot)
    {
        string directory = Path.Combine(targetRoot, RelativeDirectory);
        Directory.CreateDirectory(directory);
        byte[] pair = PairFile.Build(_config.Nickname, _config.GetHostMacBytes(), _config.GetPkeyBytes(), (uint)_config.KeyType);
        File.WriteAllBytes(Path.Combine(directory, PairFileName), pair);

        bool ebootCopied = File.Exists(_bundledEboot);
        if (ebootCopied) File.Copy(_bundledEboot, Path.Combine(directory, EbootFileName), overwrite: true);
        return new PairingExportResult(directory, ebootCopied, _bundledEboot);
    }
}
