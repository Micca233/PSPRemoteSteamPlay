using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <param name="Directory">The seplugins\premo_direct directory that was written.</param>
/// <param name="NewKey">True when this run created the key; false when the existing one was reused.</param>
/// <param name="Copied">Plugin files copied from the release package.</param>
/// <param name="Missing">Plugin files the release package lacks.</param>
/// <param name="Plugins">What was done to ARK's PLUGINS.TXT.</param>
internal sealed record WanExportResult(string Directory, bool NewKey, IReadOnlyList<string> Copied, IReadOnlyList<string> Missing,
    PluginLineResult Plugins);

/// <summary>Where the PSP connects to and which certificate it accepts there.</summary>
/// <param name="Host">The Funnel name, or the self-hosted server's DNS name or IPv4 address; lowercase.</param>
/// <param name="CertificatePem">Self-hosted: the PC's own certificate, written to the PSP as pc.pem and then the only one
/// it trusts. Null: publicly trusted certificates (Funnel's Let's Encrypt one, checked against roots.pem).</param>
internal sealed record WanTarget(string Host, int Port, string? CertificatePem)
{
    /// <exception cref="ArgumentException">Not a Funnel name.</exception>
    public static WanTarget Funnel(string funnelName)
    {
        string name = funnelName.Trim().TrimEnd('.').ToLowerInvariant();
        if (!WanSetup.IsFunnelName(name))
            throw new ArgumentException($"\"{funnelName}\" is not a Tailscale name like mypc.tail1234.ts.net (see `tailscale status`)");
        return new WanTarget(name, 443, null);
    }
}

/// <summary>
/// The WAN gateway's key and certificate files and the PSP files that go with them (docs/09-wan.md,
/// docs/10-self-hosted.md). They live next to config.json; the PSP gets the same key in wan.txt, together with
/// where to connect: the PC's Tailscale Funnel name, or the user's own server.
/// </summary>
internal static class WanSetup
{
    public const string PairArgument = "--wan-pair";
    public const string KeyFileName = "wan-gateway.key";
    public const string CertificateFileName = "wan-gateway.pfx";
    /// <summary>The name in the PC's own certificate; the PSP checks it (wan.txt line 4).</summary>
    public const string CertificateName = "premo-gateway";
    public const string PspRelativeDirectory = @"seplugins\premo_direct";
    public const string PspConfigFileName = "wan.txt";
    public const string PspCertificateFileName = "pc.pem";
    public const string FunnelCommand = "tailscale funnel --bg --tls-terminated-tcp=443 tcp://127.0.0.1:19294";
    public static readonly string[] PluginFiles = [PspStorage.PluginFileName, "premo_wan.prx", "roots.pem"];

    /// <summary>The plugin files in the release package.</summary>
    public static string BundledDirectory => Path.Combine(AppContext.BaseDirectory, "psp", PspRelativeDirectory);

    public static string KeyPath(HostConfig config) => Path.Combine(config.ConfigDirectory, KeyFileName);
    public static string CertificatePath(HostConfig config) => Path.Combine(config.ConfigDirectory, CertificateFileName);

    /// <summary>
    /// The PC's own TLS certificate for a self-hosted route: read, or created on first use. ECDSA P-256, self-signed,
    /// for <see cref="CertificateName"/>; the PSP pins it, so its dates do not matter (the PSP does not check them).
    /// </summary>
    /// <exception cref="CryptographicException">The file is damaged: delete it, then import to the PSP again.</exception>
    public static X509Certificate2 EnsureCertificate(HostConfig config)
    {
        string path = CertificatePath(config);
        if (!File.Exists(path))
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={CertificateName}", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(CertificateName);
            request.CertificateExtensions.Add(names.Build());
            DateTimeOffset now = DateTimeOffset.UtcNow;
            using X509Certificate2 created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(30));
            Directory.CreateDirectory(config.ConfigDirectory);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(created.Export(X509ContentType.Pfx));
        }
        // Windows' TLS (SChannel) needs the private key in a key store, not an ephemeral one.
        return new X509Certificate2(path, (string?)null, X509KeyStorageFlags.UserKeySet);
    }

    /// <summary>First 16 hex digits of the certificate's SHA-256, to compare by eye.</summary>
    public static string Fingerprint(X509Certificate2 certificate) => Convert.ToHexString(SHA256.HashData(certificate.RawData))[..16];

    /// <summary>What the PSP can connect to: a DNS name (letters, digits, inner hyphens) or a public IPv4 address.</summary>
    public static bool IsServerAddress(string host)
    {
        if (IPAddress.TryParse(host, out IPAddress? ip))
            return ip.AddressFamily == AddressFamily.InterNetwork && host.Count(c => c == '.') == 3 && !ip.Equals(IPAddress.Any);
        if (host.Length is 0 or > 253 || host.All(c => c is >= '0' and <= '9' or '.')) return false;
        foreach (string label in host.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            if (!label.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) return false;
        }
        return true;
    }

    /// <summary>The tunnel or public address route of the config: its public address and port, and the PC's own certificate.</summary>
    /// <exception cref="ArgumentException">The address or port in the config is not usable.</exception>
    public static WanTarget SelfHostedTarget(HostConfig config)
    {
        string host = config.Wan.PublicHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (!IsServerAddress(host)) throw new ArgumentException(L.T($"「{config.Wan.PublicHost}」不是域名或 IPv4 地址", $"\"{config.Wan.PublicHost}\" is not a domain name or IPv4 address"));
        if (config.Wan.PublicPort is < 1 or > 65535) throw new ArgumentException(L.T("公网端口要在 1–65535 之间", "The public port must be between 1 and 65535"));
        using X509Certificate2 certificate = EnsureCertificate(config);
        return new WanTarget(host, config.Wan.PublicPort, certificate.ExportCertificatePem());
    }

    /// <returns>Null when WAN access was never set up.</returns>
    /// <exception cref="InvalidDataException">The key file is damaged.</exception>
    public static byte[]? LoadToken(HostConfig config)
    {
        string path = KeyPath(config);
        if (!File.Exists(path)) return null;
        string text = File.ReadAllText(path, Encoding.ASCII).Trim();
        return WanGateway.TryParseToken(text, out byte[] token)
            ? token
            : throw new InvalidDataException($"{path} is damaged: delete it and run {PairArgument} again (the PSP then needs the new wan.txt)");
    }

    /// <summary>A Tailscale MagicDNS name: lowercase labels of letters, digits and inner hyphens, ending in .ts.net.</summary>
    public static bool IsFunnelName(string name)
    {
        if (name.Length > 253 || !name.EndsWith(".ts.net", StringComparison.Ordinal)) return false;
        string[] labels = name.Split('.');
        if (labels.Length < 3) return false;
        foreach (string label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            if (!label.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) return false;
        }
        return true;
    }

    /// <summary>The gateway key: read, or created on first use. The caller zeroes the returned bytes.</summary>
    /// <exception cref="InvalidDataException">The key file is damaged.</exception>
    /// <exception cref="IOException">The key file cannot be written.</exception>
    public static byte[] EnsureToken(HostConfig config, out bool created)
    {
        byte[]? token = LoadToken(config);
        created = token is null;
        if (token is not null) return token;
        token = RandomNumberGenerator.GetBytes(WanGateway.TokenLength);
        Directory.CreateDirectory(config.ConfigDirectory);
        using var key = new FileStream(KeyPath(config), FileMode.CreateNew, FileAccess.Write);
        key.Write(Encoding.ASCII.GetBytes(WanGateway.FormatToken(token) + "\n"));
        return token;
    }

    /// <summary>
    /// Creates the key on first use, writes wan.txt (and pc.pem for a self-hosted route, removing a stale one otherwise),
    /// copies the plugin files to the PSP and makes ARK load the plugin from <paramref name="device"/>.
    /// </summary>
    /// <param name="pspRoot">Root of the PSP storage in USB mode, e.g. "F:\".</param>
    /// <param name="device">What the PSP calls that storage: ef0 (PSP Go system storage) or ms0 (Memory Stick).</param>
    /// <param name="bundledDirectory">Where the plugin files are; defaults to the copy in the release package.</param>
    /// <exception cref="DirectoryNotFoundException">The PSP root does not exist.</exception>
    /// <exception cref="IOException">A file cannot be written.</exception>
    public static WanExportResult Export(HostConfig config, WanTarget target, string pspRoot, PspDevice device, string? bundledDirectory = null)
    {
        if (!Directory.Exists(pspRoot)) throw new DirectoryNotFoundException($"{pspRoot} does not exist (is the PSP in USB mode?)");

        byte[] token = EnsureToken(config, out bool newKey);
        string directory = Path.Combine(pspRoot, PspRelativeDirectory);
        Directory.CreateDirectory(directory);
        string name = target.CertificatePem is null ? "" : CertificateName + "\n";
        File.WriteAllText(Path.Combine(directory, PspConfigFileName),
            $"{target.Host}\n{WanGateway.FormatToken(token)}\n{target.Port}\n{name}", Encoding.ASCII);
        CryptographicOperations.ZeroMemory(token);
        string pinned = Path.Combine(directory, PspCertificateFileName);
        if (target.CertificatePem is not null) File.WriteAllText(pinned, target.CertificatePem + "\n", Encoding.ASCII);
        else File.Delete(pinned); // with pc.pem the PSP would refuse Funnel's public certificate

        string bundled = bundledDirectory ?? BundledDirectory;
        var copied = new List<string>();
        var missing = new List<string>();
        foreach (string file in PluginFiles)
        {
            string source = Path.Combine(bundled, file);
            if (!File.Exists(source))
            {
                missing.Add(file);
                continue;
            }
            File.Copy(source, Path.Combine(directory, file), overwrite: true);
            copied.Add(file);
        }
        PluginLineResult plugins = PspStorage.EnsurePluginLine(pspRoot, device);
        return new WanExportResult(directory, newKey, copied, missing, plugins);
    }

    /// <summary>One line per PLUGINS.TXT outcome, for messages.</summary>
    public static string Describe(PluginLineResult r) => r.Change switch
    {
        PluginLineChange.AlreadyEnabled => L.T($"{r.File} 里已经启用了插件：{r.Line}", $"The plugin is already enabled in {r.File}: {r.Line}"),
        PluginLineChange.Enabled => L.T($"已在 {r.File} 里启用插件：{r.Line}（原文件备份为 PLUGINS.TXT.bak）", $"Enabled the plugin in {r.File}: {r.Line} (original backed up as PLUGINS.TXT.bak)"),
        _ => L.T($"已在 {r.File} 里添加：{r.Line}", $"Added to {r.File}: {r.Line}"),
    };
}
