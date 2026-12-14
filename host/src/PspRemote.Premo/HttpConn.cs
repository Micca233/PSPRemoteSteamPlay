using System.Text;

namespace PspRemote.Premo;

internal sealed record HttpHead(string StartLine, Dictionary<string, string> Headers, byte[] Raw)
{
    public string? Get(string name) => Headers.GetValueOrDefault(name);
}

/// <summary>
/// Buffered reader for request/response heads on a raw stream. Heads may end with
/// CRLF CRLF or LF LF; header names are case-insensitive; values are trimmed.
/// </summary>
internal sealed class HttpConn(Stream stream)
{
    private const int MaxHead = 8192;

    private readonly byte[] _buffer = new byte[MaxHead];
    private int _start;
    private int _end;

    /// <summary>Returns null when the peer closed the connection before sending anything.</summary>
    public async ValueTask<HttpHead?> ReadHeadAsync(CancellationToken ct)
    {
        while (true)
        {
            int headLength = FindHeadEnd(_buffer.AsSpan(_start, _end - _start));
            if (headLength > 0)
            {
                byte[] raw = _buffer.AsSpan(_start, headLength).ToArray();
                _start += headLength;
                return Parse(raw);
            }
            if (_start > 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                _end -= _start;
                _start = 0;
            }
            if (_end == _buffer.Length) throw new InvalidDataException("HTTP head larger than 8192 bytes");
            int n = await stream.ReadAsync(_buffer.AsMemory(_end), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (_end == 0) return null;
                throw new EndOfStreamException("connection closed inside an HTTP head");
            }
            _end += n;
        }
    }

    public async ValueTask ReadExactAsync(Memory<byte> dest, CancellationToken ct)
    {
        int buffered = Math.Min(dest.Length, _end - _start);
        if (buffered > 0)
        {
            _buffer.AsSpan(_start, buffered).CopyTo(dest.Span);
            _start += buffered;
            dest = dest[buffered..];
        }
        if (dest.Length > 0) await stream.ReadExactlyAsync(dest, ct).ConfigureAwait(false);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => stream.WriteAsync(data, ct);

    public ValueTask WriteAsync(string text, CancellationToken ct) => stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct);

    /// <summary>Length of the head including its terminator, or 0 when incomplete.</summary>
    private static int FindHeadEnd(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != '\n') continue;
            if (i + 1 < data.Length && data[i + 1] == '\n') return i + 2;
            if (i + 2 < data.Length && data[i + 1] == '\r' && data[i + 2] == '\n') return i + 3;
        }
        return 0;
    }

    private static HttpHead Parse(byte[] raw)
    {
        string text = Encoding.Latin1.GetString(raw);
        string[] lines = text.Split('\n');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return new HttpHead(lines[0].Trim(), headers, raw);
    }
}
