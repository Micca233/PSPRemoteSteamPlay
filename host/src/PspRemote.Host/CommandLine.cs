using System.Globalization;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>Parsed command line; see <see cref="Usage"/>.</summary>
internal sealed record CommandLine(bool Console, VideoSourceKind Source, bool NoPad, bool NoSteam,
    bool SelfTest, string? DumpDirectory, int Port, bool Tray = false)
{
    /// <summary>Start in the notification area without opening the main window (used by "start with Windows").</summary>
    public const string TrayArgument = "--tray";

    public const string Usage =
        "PspRemoteHost.exe [--tray] [--console] [--source test|desktop] [--no-pad] [--no-steam] [--port <n>] [--selftest [--dump <dir>]]\n" +
        "PspRemoteHost.exe --wan-pair <name>.ts.net <PSP root>";

    /// <exception cref="ArgumentException">Unknown option or bad value; the message says which.</exception>
    public static CommandLine Parse(string[] args)
    {
        var result = new CommandLine(false, VideoSourceKind.Desktop, false, false, false, null, PremoOptions.DefaultPort);
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--console": result = result with { Console = true }; break;
                case TrayArgument: result = result with { Tray = true }; break;
                case "--no-pad": result = result with { NoPad = true }; break;
                case "--no-steam": result = result with { NoSteam = true }; break;
                case "--selftest": result = result with { SelfTest = true }; break;
                case "--dump": result = result with { DumpDirectory = Path.GetFullPath(Value()) }; break;
                case "--source":
                    result = result with
                    {
                        Source = Value() switch
                        {
                            "test" => VideoSourceKind.Test,
                            "desktop" => VideoSourceKind.Desktop,
                            string other => throw new ArgumentException($"--source must be test or desktop, not \"{other}\""),
                        },
                    };
                    break;
                case "--port":
                    string text = Value();
                    if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
                        throw new ArgumentException($"--port must be 1..65535, not \"{text}\"");
                    result = result with { Port = port };
                    break;
                default:
                    throw new ArgumentException($"unknown option \"{args[i]}\"");
            }
        }
        if (result.DumpDirectory is not null && !result.SelfTest) throw new ArgumentException("--dump needs --selftest");
        return result;
    }
}
