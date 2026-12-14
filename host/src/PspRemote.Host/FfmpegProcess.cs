using System.ComponentModel;
using System.Diagnostics;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>One ffmpeg child: stdout is the encoded stream, stderr lines go to the log, lifetime is tied to the host.</summary>
internal sealed class FfmpegProcess : IDisposable
{
    private readonly Process _process;
    private int _disposed;

    private FfmpegProcess(Process process) => _process = process;

    public Stream Output => _process.StandardOutput.BaseStream;

    /// <summary>Only valid when started with <c>redirectInput</c>.</summary>
    public Stream Input => _process.StandardInput.BaseStream;

    /// <exception cref="InvalidOperationException">ffmpeg could not be started.</exception>
    public static FfmpegProcess Start(string ffmpegPath, IEnumerable<string> arguments, bool redirectInput, string tag, IPremoLog log)
    {
        var info = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectInput,
        };
        foreach (string a in arguments) info.ArgumentList.Add(a);

        var process = new Process { StartInfo = info };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) log.Info($"{tag}: ffmpeg: {e.Data}");
        };
        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            process.Dispose();
            throw new InvalidOperationException($"cannot start {ffmpegPath}: {e.Message}", e);
        }
        try
        {
            ChildProcessJob.Assign(process);
        }
        catch (Win32Exception e)
        {
            log.Info($"{tag}: ffmpeg is not in the kill-on-close job: {e.Message}");
        }
        process.BeginErrorReadLine();
        return new FfmpegProcess(process);
    }

    public void Kill()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { } // already exited or disposed
        catch (Win32Exception) { } // exiting right now
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Kill();
        _process.Dispose();
    }
}
