using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.CoreAudioApi;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// The sound of one PSP session. While the PSP is connected, Windows plays everything into a virtual
/// speaker instead of the PC's own speakers, and the host captures that device: the PC stays silent, and
/// its own volume and mute settings neither matter nor change. When the PSP leaves, the playback device
/// from before is the default again.
/// <para>
/// The virtual speaker is Valve's "Steam Streaming Speakers", a signed driver every Steam installation
/// carries (Steam's own Remote Play uses it the same way). Windows has no public call to change the default
/// playback device; like every tool that does it, this uses the undocumented IPolicyConfig interface.
/// </para>
/// </summary>
internal sealed class SessionSpeaker : IDisposable
{
    /// <summary>Device name of the virtual speaker (the endpoint shows as "扬声器 (Steam Streaming Speakers)").</summary>
    public const string DeviceName = "Steam Streaming Speakers";

    private const string StateFileName = "playback-device.json";
    private static readonly Role[] Roles = [Role.Console, Role.Multimedia];

    private readonly string _statePath;
    private readonly Dictionary<Role, string> _previous;
    private readonly IPremoLog _log;
    private bool _disposed;

    private SessionSpeaker(string deviceId, string statePath, Dictionary<Role, string> previous, IPremoLog log)
    {
        DeviceId = deviceId;
        _statePath = statePath;
        _previous = previous;
        _log = log;
    }

    /// <summary>Endpoint id of the virtual speaker: what the audio source captures during the session.</summary>
    public string DeviceId { get; }

    /// <summary>Endpoint id of the virtual speaker when it is installed and enabled, else null.</summary>
    public static string? FindDeviceId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    if (string.Equals(device.DeviceFriendlyName, DeviceName, StringComparison.OrdinalIgnoreCase)) return device.ID;
                }
            }
        }
        catch (COMException)
        {
            // no audio service
        }
        return null;
    }

    /// <summary>
    /// Makes the virtual speaker the default playback device and turns it up fully. Null (logged) when it is
    /// not installed or Windows refuses; the session then captures the PC's own playback device as before.
    /// </summary>
    /// <param name="stateDirectory">Where the device to go back to is noted, in case the host dies during the session.</param>
    public static SessionSpeaker? TryStart(string stateDirectory, IPremoLog log)
    {
        string? speaker = FindDeviceId();
        if (speaker is null)
        {
            log.Info($"speaker: no \"{DeviceName}\" device; capturing the PC's own playback device");
            return null;
        }
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var previous = new Dictionary<Role, string>();
            foreach (Role role in Roles)
            {
                if (DefaultId(enumerator, role) is { } id && id != speaker) previous[role] = id;
            }
            string statePath = Path.Combine(stateDirectory, StateFileName);
            if (previous.Count > 0)
            {
                // Written before the switch: a host that dies in between leaves a note that is still correct.
                File.WriteAllText(statePath, JsonSerializer.Serialize(previous.ToDictionary(p => p.Key.ToString(), p => p.Value)));
            }
            foreach (Role role in Roles) SetDefault(speaker, role);

            using MMDevice device = enumerator.GetDevice(speaker);
            device.AudioEndpointVolume.Mute = false;
            device.AudioEndpointVolume.MasterVolumeLevelScalar = 1f;
            log.Info(previous.Count > 0
                ? $"speaker: playback goes to \"{device.FriendlyName}\" for this session; \"{Name(enumerator, previous.Values.First())}\" is the default again afterwards"
                : $"speaker: \"{device.FriendlyName}\" already was the default playback device");
            return new SessionSpeaker(speaker, statePath, previous, log);
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            log.Info($"speaker: cannot switch playback to \"{DeviceName}\" ({e.Message}); capturing the PC's own playback device");
            Restore(Path.Combine(stateDirectory, StateFileName), speaker, log);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_previous.Count > 0) Restore(_statePath, DeviceId, _log);
    }

    /// <summary>Puts back the playback device of a session whose host did not get to do it (crash, power loss).</summary>
    public static void RecoverAfterCrash(string stateDirectory, IPremoLog log)
    {
        string statePath = Path.Combine(stateDirectory, StateFileName);
        if (!File.Exists(statePath)) return;
        log.Info("speaker: the last session did not end properly; restoring the playback device from before it");
        Restore(statePath, FindDeviceId(), log);
    }

    /// <summary>
    /// Makes the noted devices the default again, for the roles where the virtual speaker still is the default
    /// (a device the user picked meanwhile stays), then removes the note.
    /// </summary>
    private static void Restore(string statePath, string? speaker, IPremoLog log)
    {
        try
        {
            if (!File.Exists(statePath)) return;
            var noted = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(statePath)) ?? [];
            using var enumerator = new MMDeviceEnumerator();
            foreach ((string roleName, string id) in noted)
            {
                if (!Enum.TryParse(roleName, out Role role)) continue;
                string? current = DefaultId(enumerator, role);
                if (current == id) continue;
                if (speaker is not null && current is not null && current != speaker)
                {
                    log.Info($"speaker: the default playback device ({role}) was changed to \"{Name(enumerator, current)}\" during the session; leaving it");
                    continue;
                }
                SetDefault(id, role);
                log.Info($"speaker: default playback device ({role}) is \"{Name(enumerator, id)}\" again");
            }
            File.Delete(statePath);
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or JsonException or InvalidCastException)
        {
            log.Info($"speaker: could not restore the default playback device ({e.Message}); choose it in Windows' sound settings");
        }
    }

    /// <summary>The default playback devices by role (those that have one).</summary>
    internal static Dictionary<Role, string> Defaults()
    {
        var ids = new Dictionary<Role, string>();
        using var enumerator = new MMDeviceEnumerator();
        foreach (Role role in Roles)
        {
            if (DefaultId(enumerator, role) is { } id) ids[role] = id;
        }
        return ids;
    }

    private static string? DefaultId(MMDeviceEnumerator enumerator, Role role)
    {
        if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, role)) return null;
        using MMDevice device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
        return device.ID;
    }

    private static string Name(MMDeviceEnumerator enumerator, string id)
    {
        try
        {
            using MMDevice device = enumerator.GetDevice(id);
            return device.FriendlyName;
        }
        catch (COMException)
        {
            return id;
        }
    }

    internal static void SetDefault(string deviceId, Role role)
    {
        var policy = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, role));
        }
        finally
        {
            Marshal.ReleaseComObject(policy);
        }
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient;

    /// <summary>Only SetDefaultEndpoint is used; the ten methods before it keep the vtable in order.</summary>
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, Role role);
    }
}
