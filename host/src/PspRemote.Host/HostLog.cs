using System.Globalization;
using System.IO.Compression;
using System.Text;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// Daily host log plus one detailed log per session. The session log additionally holds
/// hex + ASCII dumps of everything the protocol library reports through <see cref="Wire"/>.
/// </summary>
internal sealed class HostLog : IPremoLog, IDisposable
{
    /// <summary>Entries kept from the session request until the session log is opened.</summary>
    private const int MaxPendingEntries = 256;

    private readonly string _directory;
    private readonly TextWriter? _console;
    private readonly object _gate = new();
    private readonly List<string> _pending = [];
    private StreamWriter? _host;
    private DateOnly _hostDate;
    private StreamWriter? _session;
    private bool _collecting;

    /// <param name="console">Mirror of the host log lines (console mode), or null.</param>
    public HostLog(string directory, TextWriter? console)
    {
        _directory = directory;
        _console = console;
        Directory.CreateDirectory(directory);
    }

    public string LogDirectory => _directory;

    public void Info(string m)
    {
        string line = Stamp() + " " + m;
        lock (_gate)
        {
            WriteHost(line);
            WriteSession(line);
        }
    }

    public void Wire(string direction, ReadOnlySpan<byte> raw)
    {
        string stamp = Stamp();
        string summary = $"{stamp} wire: {direction} ({raw.Length} bytes)";
        string dump = summary + Environment.NewLine + HexDump(raw);
        lock (_gate)
        {
            // A session log starts at the request that creates the session.
            if (raw.StartsWith("GET /sce/premo/session "u8))
            {
                _pending.Clear();
                _collecting = true;
            }
            WriteHost(summary);
            WriteSession(dump);
        }
    }

    /// <summary>An IPremoLog for a secondary server stack (tray self-test): host log only, lines prefixed.</summary>
    public IPremoLog Scoped(string prefix) => new ScopedLog(this, prefix);

    /// <summary>Opens session-&lt;time&gt;.log and moves the records collected since the session request into it.</summary>
    public void BeginSessionLog()
    {
        lock (_gate)
        {
            CloseSession();
            string name = $"session-{DateTime.Now:yyyyMMdd-HHmmss}";
            string path = Path.Combine(_directory, name + ".log");
            for (int n = 2; File.Exists(path); n++) path = Path.Combine(_directory, $"{name}-{n}.log");
            try
            {
                _session = Open(path);
                foreach (string entry in _pending) _session.WriteLine(entry);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                WriteHost($"{Stamp()} log: cannot create {path}: {e.Message}");
            }
            _pending.Clear();
            _collecting = false;
        }
    }

    public void EndSessionLog()
    {
        lock (_gate) CloseSession();
    }

    /// <summary>Zips the log directory and a redacted config.json; returns the zip path.</summary>
    public string ExportDiagnostics(HostConfig config, string targetDirectory)
    {
        string zipPath = Path.Combine(targetDirectory, $"{HostConfig.AppName}-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        lock (_gate)
        {
            _host?.Flush();
            _session?.Flush();
        }
        using var zip = new ZipArchive(new FileStream(zipPath, FileMode.CreateNew), ZipArchiveMode.Create);
        foreach (string file in Directory.EnumerateFiles(_directory, "*.log"))
        {
            ZipArchiveEntry entry = zip.CreateEntry("logs/" + Path.GetFileName(file), CompressionLevel.Optimal);
            using Stream target = entry.Open();
            // Log files are open for writing by this process; share them instead of failing.
            using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            source.CopyTo(target);
        }
        using (var writer = new StreamWriter(zip.CreateEntry(HostConfig.FileName, CompressionLevel.Optimal).Open(), new UTF8Encoding(false)))
            writer.Write(config.ToRedactedJson());
        return zipPath;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            CloseSession();
            _host?.Dispose();
            _host = null;
        }
    }

    private static string Stamp() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private void WriteHost(string line)
    {
        _console?.WriteLine(line);
        try
        {
            DateOnly today = DateOnly.FromDateTime(DateTime.Now);
            if (_host is null || today != _hostDate)
            {
                _host?.Dispose();
                _host = Open(Path.Combine(_directory, $"host-{today:yyyyMMdd}.log"));
                _hostDate = today;
            }
            _host.WriteLine(line);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A full or read-only disk must not take the streaming session down.
            _host = null;
        }
    }

    private void WriteSession(string entry)
    {
        // Also goes to a still open log: the request may be refused, or may replace that session.
        if (_collecting && _pending.Count < MaxPendingEntries) _pending.Add(entry);
        try
        {
            _session?.WriteLine(entry);
        }
        catch (IOException)
        {
            _session = null;
        }
    }

    private void CloseSession()
    {
        _session?.Dispose();
        _session = null;
    }

    private static StreamWriter Open(string path) =>
        new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };

    /// <summary>16 bytes per line: offset, hex, ASCII.</summary>
    private static string HexDump(ReadOnlySpan<byte> raw)
    {
        var sb = new StringBuilder(raw.Length * 4 + 16);
        for (int offset = 0; offset < raw.Length; offset += 16)
        {
            ReadOnlySpan<byte> row = raw.Slice(offset, Math.Min(16, raw.Length - offset));
            sb.Append("    ").Append(offset.ToString("x4", CultureInfo.InvariantCulture)).Append("  ");
            for (int i = 0; i < 16; i++)
            {
                if (i < row.Length) sb.Append(row[i].ToString("x2", CultureInfo.InvariantCulture)).Append(' ');
                else sb.Append("   ");
            }
            sb.Append(' ');
            foreach (byte b in row) sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            if (offset + 16 < raw.Length) sb.AppendLine();
        }
        return sb.ToString();
    }

    private sealed class ScopedLog(HostLog owner, string prefix) : IPremoLog
    {
        public void Info(string m)
        {
            string line = $"{Stamp()} [{prefix}] {m}";
            lock (owner._gate) owner.WriteHost(line);
        }

        public void Wire(string direction, ReadOnlySpan<byte> raw)
        {
            string line = $"{Stamp()} [{prefix}] wire: {direction} ({raw.Length} bytes)";
            lock (owner._gate) owner.WriteHost(line);
        }
    }
}
