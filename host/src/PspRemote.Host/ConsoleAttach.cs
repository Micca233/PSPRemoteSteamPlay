using System.Runtime.InteropServices;
using System.Text;

namespace PspRemote.Host;

/// <summary>
/// Console output for a GUI-subsystem exe: redirected stdout/stderr (pipe or file) work as they are;
/// otherwise the console of the parent process (cmd, PowerShell) is attached.
/// </summary>
internal static class ConsoleAttach
{
    private const int StdOutputHandle = -11, StdErrorHandle = -12;
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const uint FileTypeUnknown = 0;

    /// <summary>A UTF-8 writer for log output, or null when there is neither a redirection nor a parent console.</summary>
    public static TextWriter? OpenOutput()
    {
        if (!HasUsableHandle(StdOutputHandle))
        {
            if (!AttachConsole(AttachParentProcess)) return null;
            // A GUI process starts without standard handles; point them at the attached console.
            using (var conout = new FileStream("CONOUT$", FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                if (!HasUsableHandle(StdOutputHandle)) SetStdHandle(StdOutputHandle, Duplicate(conout));
                if (!HasUsableHandle(StdErrorHandle)) SetStdHandle(StdErrorHandle, Duplicate(conout));
            }
        }
        var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        TextWriter synchronized = TextWriter.Synchronized(writer);
        Console.SetOut(synchronized);
        Console.SetError(synchronized);
        if (!Console.IsOutputRedirected)
        {
            try { Console.OutputEncoding = Encoding.UTF8; }
            catch (IOException) { } // keeps the console code page
        }
        return synchronized;
    }

    private static bool HasUsableHandle(int which)
    {
        IntPtr handle = GetStdHandle(which);
        return handle != IntPtr.Zero && handle != new IntPtr(-1) && GetFileType(handle) != FileTypeUnknown;
    }

    private static IntPtr Duplicate(FileStream stream)
    {
        IntPtr self = GetCurrentProcess();
        const uint DuplicateSameAccess = 2;
        return DuplicateHandle(self, stream.SafeFileHandle.DangerousGetHandle(), self, out IntPtr copy, 0, false, DuplicateSameAccess)
            ? copy
            : IntPtr.Zero;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int which, IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess, out IntPtr target,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
}
