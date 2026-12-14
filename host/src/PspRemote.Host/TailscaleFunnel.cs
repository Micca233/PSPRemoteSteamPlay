using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PspRemote.Host;

/// <param name="Running">Tailscale is logged in and connected.</param>
/// <param name="DnsName">This PC's MagicDNS name without the trailing dot, e.g. mypc.tail1234.ts.net.</param>
/// <param name="FunnelAllowed">The tailnet policy already lets this PC use Funnel (otherwise Tailscale asks in the browser).</param>
internal sealed record TailscaleStatus(bool Running, string? DnsName, bool FunnelAllowed, string BackendState);

internal enum FunnelState
{
    /// <summary>Nothing public on 443, or our forward exists but only inside the tailnet.</summary>
    Off,
    /// <summary>Public 443 terminates TLS and forwards to the WAN gateway.</summary>
    Ours,
    /// <summary>Port 443 of this PC already serves something else.</summary>
    OtherUse,
}

/// <summary>Drives the Tailscale CLI to put the WAN gateway behind Funnel (docs/09-wan.md).</summary>
internal static partial class TailscaleFunnel
{
    public const string Forward = "127.0.0.1:19294";
    public static readonly string[] StatusArguments = ["status", "--json"];
    public static readonly string[] FunnelStatusArguments = ["funnel", "status", "--json"];
    public static readonly string[] EnableArguments = ["funnel", "--bg", "--yes", "--tls-terminated-tcp=443", "tcp://" + Forward];
    public static readonly string[] DisableArguments = ["funnel", "--tls-terminated-tcp=443", "off"];

    public static string? FindCli()
    {
        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        if (File.Exists(installed)) return installed;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim('"'), "tailscale.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { } // a malformed PATH entry
        }
        return null;
    }

    /// <exception cref="JsonException">Not the JSON of `tailscale status --json`.</exception>
    public static TailscaleStatus ParseStatus(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        string state = String(root, "BackendState") ?? "";
        string? name = null;
        bool funnel = false;
        if (root.TryGetProperty("Self", out JsonElement self) && self.ValueKind == JsonValueKind.Object)
        {
            name = String(self, "DNSName")?.TrimEnd('.').ToLowerInvariant();
            if (name is not null && !WanSetup.IsFunnelName(name)) name = null;
            funnel = (self.TryGetProperty("CapMap", out JsonElement map) && map.ValueKind == JsonValueKind.Object && map.TryGetProperty("funnel", out _)) ||
                     (self.TryGetProperty("Capabilities", out JsonElement caps) && caps.ValueKind == JsonValueKind.Array &&
                      caps.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String && c.GetString() == "funnel"));
        }
        return new TailscaleStatus(state == "Running", name, funnel, state);
    }

    /// <summary>Reads `tailscale funnel status --json` (ipn.ServeConfig) for port 443 of <paramref name="dnsName"/>.</summary>
    /// <param name="otherUse">What else holds 443, for the confirmation question.</param>
    /// <exception cref="JsonException">Not a serve configuration.</exception>
    public static FunnelState ParseFunnel(string json, string dnsName, out string? otherUse)
    {
        otherUse = null;
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        string hostPort = dnsName + ":443";
        bool isPublic = root.TryGetProperty("AllowFunnel", out JsonElement allow) && allow.ValueKind == JsonValueKind.Object &&
                        allow.TryGetProperty(hostPort, out JsonElement flag) && flag.ValueKind == JsonValueKind.True;

        if (root.TryGetProperty("TCP", out JsonElement tcp) && tcp.ValueKind == JsonValueKind.Object &&
            tcp.TryGetProperty("443", out JsonElement handler) && handler.ValueKind == JsonValueKind.Object)
        {
            string? forward = String(handler, "TCPForward");
            if (forward == Forward && !string.IsNullOrEmpty(String(handler, "TerminateTLS"))) return isPublic ? FunnelState.Ours : FunnelState.Off;
            otherUse = forward is not null ? L.T($"TCP 转发到 {forward}", $"TCP forwarding to {forward}") : L.T("HTTPS 网站", "an HTTPS website");
            return FunnelState.OtherUse;
        }
        if (root.TryGetProperty("Web", out JsonElement web) && web.ValueKind == JsonValueKind.Object && web.TryGetProperty(hostPort, out _))
        {
            otherUse = L.T("HTTPS 网站", "an HTTPS website");
            return FunnelState.OtherUse;
        }
        return FunnelState.Off;
    }

    /// <summary>
    /// A login.tailscale.com link in a line of CLI output: where Tailscale asks to allow Funnel or HTTPS certificates.
    /// Other links (documentation, the service's own address) are not approvals and are ignored.
    /// </summary>
    public static Uri? FindApprovalUrl(string line)
    {
        foreach (Match m in UrlPattern().Matches(line))
        {
            if (Uri.TryCreate(m.Value.TrimEnd('.', ',', ')', '"', '\''), UriKind.Absolute, out Uri? uri) &&
                uri.Host.Equals("login.tailscale.com", StringComparison.OrdinalIgnoreCase))
                return uri;
        }
        return null;
    }

    [GeneratedRegex(@"https://[^\s""'<>]+")]
    private static partial Regex UrlPattern();

    private static string? String(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Runs the CLI with its window hidden; every output line (stdout and stderr) also goes to <paramref name="onLine"/>.</summary>
    /// <returns>Standard output (the JSON of the status commands) and standard error separately.</returns>
    /// <exception cref="TimeoutException">It did not finish in time and was ended.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">It could not be started.</exception>
    public static async Task<(int ExitCode, string Output, string Errors)> RunAsync(string cli, IEnumerable<string> arguments,
        Action<string>? onLine, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in arguments) start.ArgumentList.Add(a);
        using var process = new Process { StartInfo = start };
        var output = new StringBuilder();
        var errors = new StringBuilder();
        DataReceivedEventHandler Collect(StringBuilder into) => (_, e) =>
        {
            if (e.Data is null) return;
            lock (into) into.AppendLine(e.Data);
            onLine?.Invoke(e.Data);
        };
        process.OutputDataReceived += Collect(output);
        process.ErrorDataReceived += Collect(errors);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var limit = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException($"tailscale {string.Join(' ', arguments)} did not finish within {timeout.TotalSeconds:0} s");
        }
        process.WaitForExit(); // drains the asynchronous output readers
        lock (output) lock (errors) return (process.ExitCode, output.ToString(), errors.ToString());
    }
}
