using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>Switches for protocol details that could not be verified without a PSP (docs/03).</summary>
public sealed class CompatConfig
{
    /// <summary>Send AAC frames with their ADTS header instead of raw frames.</summary>
    public bool AudioAdts { get; set; }

    /// <summary>Put an access unit delimiter in front of every video frame.</summary>
    public bool VideoAud { get; set; }

    /// <summary>
    /// Encode audio with ffmpeg (128 kbps, frames leave four at a time) as up to v0.1.2, instead of with the
    /// in-process Windows encoder (one frame every 21 ms). For comparing the two on a real PSP.
    /// </summary>
    public bool AudioViaFfmpeg { get; set; }
}

/// <summary>How the PSP reaches this PC from outside (docs/09-wan.md, docs/10-self-hosted.md).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WanMode>))]
public enum WanMode
{
    /// <summary>Tailscale Funnel: zero configuration, traffic through Tailscale's public relay.</summary>
    Funnel,

    /// <summary>
    /// A TCP tunnel to this PC's gateway port: frp, an SSH reverse tunnel or a tunnel service (docs/10-self-hosted.md).
    /// The JSON name predates the public address mode and stays so old configs load.
    /// </summary>
    SelfHosted,

    /// <summary>This PC or the home router has a public IPv4 address; the router forwards a port (UPnP or by hand).</summary>
    PublicAddress,
}

public sealed class WanConfig
{
    public const int DefaultListenPort = 19295;

    public WanMode Mode { get; set; } = WanMode.Funnel;

    /// <summary>Tunnel / public address: what the PSP connects to, a domain name or an IPv4 address.</summary>
    public string PublicHost { get; set; } = "";

    /// <summary>Self-hosted: the TCP port on <see cref="PublicHost"/>; 0 = not set yet.</summary>
    public int PublicPort { get; set; }

    /// <summary>Tunnel / public address: the port this PC's gateway listens on (all addresses), where the forwarder delivers.</summary>
    public int ListenPort { get; set; } = DefaultListenPort;

    /// <summary>Public address: map <see cref="PublicPort"/> on the router to <see cref="ListenPort"/> over UPnP (again at every start).</summary>
    public bool Upnp { get; set; } = true;
}

/// <summary>User settings and host identity, stored in config.json.</summary>
public sealed class HostConfig
{
    public const string AppName = "PSPRemoteSteamPlay";
    public const string FileName = "config.json";
    public const string DirectoryEnvironmentVariable = "PSPREMOTE_CONFIG_DIR";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        // Keeps non-ASCII nicknames and the "<removed>" marker readable in the file.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] VirtualAdapterMarkers =
        ["Hyper-V", "Virtual", "VPN", "TAP", "Tunnel", "ZeroTier", "Tailscale", "Loopback", "Npcap"];

    public string Nickname { get; set; } = "";

    /// <summary>12 hex digits. Generated once; the PSP registry stores it, so it must never change.</summary>
    public string HostMac { get; set; } = "";

    /// <summary>32 hex digits; shared by every paired PSP.</summary>
    public string Pkey { get; set; } = "";

    public int KeyType { get; set; } = 1;
    public int Ps3FirmwareMajor { get; set; } = 4;
    public int Ps3FirmwareMinor { get; set; } = 92;
    public int MaxBitrateKbps { get; set; } = 1024;

    /// <summary>Lower the video bitrate while the link to the PSP cannot carry it (see BitrateGovernor).</summary>
    public bool AdaptiveBitrate { get; set; } = true;

    /// <summary>Audio bitrate of the in-process encoder (96, 128, 160 or 192). The PSP may ask for less, never gets more.</summary>
    public int AudioBitrateKbps { get; set; } = 96;

    /// <summary>
    /// Send the sound at full level whatever the PC's playback volume is (see PlaybackVolume). False: the
    /// PSP gets quieter with the PC's volume slider. Only matters when the virtual speaker is not used.
    /// </summary>
    public bool AudioIgnoresPcVolume { get; set; } = true;

    /// <summary>
    /// While a PSP is connected, play everything into the virtual speaker and capture that (see SessionSpeaker):
    /// the PC itself stays silent and its volume and mute settings do not matter.
    /// </summary>
    public bool VirtualSpeaker { get; set; } = true;
    public int MonitorIndex { get; set; }
    public bool LaunchBigPicture { get; set; } = true;
    public bool ShiftLayer { get; set; } = true;
    public bool AutoStart { get; set; }

    /// <summary>Interface language: <see cref="UiLanguage"/> "auto" (Windows display language), "zh" or "en".</summary>
    public string Language { get; set; } = UiLanguage.Auto;

    /// <summary>Let the PSP show video frames without waiting for the audio (see <see cref="LowLatencyAudioLeadMs"/>).</summary>
    public bool LowLatency { get; set; } = true;

    public DisplayConfig Display { get; set; } = new();
    public PadConfig Pad { get; set; } = new();
    public CompatConfig Compat { get; set; } = new();
    public WanConfig Wan { get; set; } = new();

    /// <summary>
    /// Audio timestamp lead in low-latency mode. The PSP holds every video frame until the audio it plays
    /// reaches the frame's timestamp; a lead longer than the PSP's audio buffering means frames are shown
    /// as soon as they are decoded. Audio itself is not delayed; it may trail the picture slightly.
    /// </summary>
    public const int LowLatencyAudioLeadMs = 1000;

    /// <summary>Directory holding config.json and logs\.</summary>
    [JsonIgnore]
    public string ConfigDirectory { get; private set; } = "";

    /// <summary>True when this run created config.json (first run).</summary>
    [JsonIgnore]
    public bool IsNew { get; private set; }

    [JsonIgnore]
    public string FilePath => Path.Combine(ConfigDirectory, FileName);

    [JsonIgnore]
    public string LogDirectory => Path.Combine(ConfigDirectory, "logs");

    /// <summary>The override, else PSPREMOTE_CONFIG_DIR, else %APPDATA%\PSPRemoteSteamPlay.</summary>
    public static string ResolveDirectory(string? configDirOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(configDirOverride)) return Path.GetFullPath(configDirOverride);
        string? fromEnv = Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv)) return Path.GetFullPath(fromEnv);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName);
    }

    /// <summary>Loads config.json, creating it (with a fresh identity) on first run.</summary>
    /// <exception cref="InvalidDataException">config.json exists but is not usable.</exception>
    public static HostConfig Load(string? configDirOverride = null)
    {
        string directory = ResolveDirectory(configDirOverride);
        string path = Path.Combine(directory, FileName);
        HostConfig config;
        bool isNew = !File.Exists(path);
        if (isNew)
        {
            config = new HostConfig();
        }
        else
        {
            try
            {
                config = JsonSerializer.Deserialize<HostConfig>(File.ReadAllText(path), Json)
                    ?? throw new InvalidDataException($"{path} is empty");
            }
            catch (JsonException e)
            {
                throw new InvalidDataException($"{path} is not valid JSON: {e.Message}", e);
            }
        }
        config.ConfigDirectory = directory;
        config.IsNew = isNew;

        // Identity fields are generated once and then kept: the PSP stores hostMac and pkey.
        bool completed = false;
        if (config.Nickname.Length == 0) { config.Nickname = DefaultNickname(); completed = true; }
        if (config.HostMac.Length == 0) { config.HostMac = Convert.ToHexString(PickHostMac()); completed = true; }
        if (config.Pkey.Length == 0) { config.Pkey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)); completed = true; }
        config.Compat ??= new CompatConfig();
        config.Display ??= new DisplayConfig();
        config.Display.Normalize();
        config.Pad ??= new PadConfig();
        config.Pad.Normalize();
        config.Validate();
        if (isNew || completed) config.Save();
        return config;
    }

    public void Save()
    {
        Directory.CreateDirectory(ConfigDirectory);
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, FilePath, overwrite: true);
    }

    /// <summary>config.json content with the pairing key removed, for the diagnostics package.</summary>
    public string ToRedactedJson()
    {
        var copy = (HostConfig)MemberwiseClone();
        copy.Pkey = "<removed>";
        return JsonSerializer.Serialize(copy, Json);
    }

    public byte[] GetHostMacBytes() => ParseHex(HostMac, 6, "hostMac");

    public byte[] GetPkeyBytes() => ParseHex(Pkey, 16, "pkey");

    public PremoOptions ToPremoOptions() => new()
    {
        Nickname = Nickname,
        HostMac = GetHostMacBytes(),
        Pkey = GetPkeyBytes(),
        FirmwareMajor = (byte)Ps3FirmwareMajor,
        FirmwareMinor = (byte)Ps3FirmwareMinor,
        MaxBitrateBps = MaxBitrateKbps * 1000,
        AdaptiveBitrate = AdaptiveBitrate,
        AudioAdts = Compat.AudioAdts,
        AudioLeadMs = LowLatency ? LowLatencyAudioLeadMs : 0,
    };

    private void Validate()
    {
        GetHostMacBytes();
        GetPkeyBytes();
        int nameBytes = Encoding.UTF8.GetByteCount(Nickname);
        if (nameBytes is 0 or > PremoOptions.MaxNicknameBytes)
            throw new InvalidDataException($"{FilePath}: nickname must be 1..{PremoOptions.MaxNicknameBytes} UTF-8 bytes");
        if (Ps3FirmwareMajor is < 0 or > 255 || Ps3FirmwareMinor is < 0 or > 255)
            throw new InvalidDataException($"{FilePath}: ps3FirmwareMajor/ps3FirmwareMinor must be 0..255");
        if (KeyType < 0) throw new InvalidDataException($"{FilePath}: keyType must not be negative");
        if (MaxBitrateKbps is < 256 or > 4096) throw new InvalidDataException($"{FilePath}: maxBitrateKbps must be 256..4096");
        if (MonitorIndex < 0) throw new InvalidDataException($"{FilePath}: monitorIndex must not be negative");
        if (AudioBitrateKbps is < 64 or > 192) throw new InvalidDataException($"{FilePath}: audioBitrateKbps must be 64..192");
    }

    private byte[] ParseHex(string text, int length, string field)
    {
        string digits = text.Replace(":", "").Replace("-", "").Trim();
        try
        {
            byte[] bytes = Convert.FromHexString(digits);
            if (bytes.Length == length) return bytes;
        }
        catch (FormatException) { }
        throw new InvalidDataException($"{FilePath}: {field} must be {length * 2} hex digits");
    }

    private static string DefaultNickname()
    {
        var name = new StringBuilder("Steam-");
        foreach (char c in Environment.MachineName)
        {
            if (name.Length == 31) break;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_') name.Append(c);
        }
        return name.ToString().TrimEnd('-') is { Length: > 0 } trimmed ? trimmed : "Steam";
    }

    /// <summary>MAC of the physical adapter that routes to the LAN, or a random locally administered one.</summary>
    private static byte[] PickHostMac()
    {
        byte[]? fallback = null;
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)) continue;
            byte[] mac = nic.GetPhysicalAddress().GetAddressBytes();
            if (mac.Length != 6) continue;
            bool hasGateway = nic.GetIPProperties().GatewayAddresses
                .Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any));
            if (!hasGateway) continue;
            bool isVirtual = VirtualAdapterMarkers.Any(m => nic.Description.Contains(m, StringComparison.OrdinalIgnoreCase));
            if (!isVirtual) return mac;
            fallback ??= mac;
        }
        if (fallback is not null) return fallback;

        byte[] random = RandomNumberGenerator.GetBytes(6);
        random[0] = (byte)((random[0] & 0xFC) | 0x02); // locally administered, unicast
        return random;
    }
}
