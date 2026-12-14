using System.Drawing;
using System.Runtime.InteropServices;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>A Windows adapter LUID.</summary>
internal readonly record struct Luid(uint LowPart, int HighPart);

/// <summary>How a monitor takes part in the desktop.</summary>
internal enum MonitorUse
{
    /// <summary>Connected or not, it shows nothing.</summary>
    Off,

    /// <summary>It has a desktop area of its own.</summary>
    Extension,

    /// <summary>It shows the area of another monitor.</summary>
    Duplicate,
}

/// <summary>Monitor queries and the few display settings the host changes (only ever on its own virtual monitor).</summary>
internal static class DisplayModes
{
    /// <summary>Device name such as \\.\DISPLAY1 for a Screen.AllScreens index, or null when there is no such monitor.</summary>
    public static string? MonitorDevice(int monitorIndex)
    {
        Screen[] screens = Screen.AllScreens;
        return monitorIndex >= 0 && monitorIndex < screens.Length ? screens[monitorIndex].DeviceName : null;
    }

    /// <summary>Desktop rectangle of an attached monitor, or null when it is not attached.</summary>
    public static Rectangle? Bounds(string device)
    {
        DEVMODE dm = NewDevMode();
        if (!EnumDisplaySettings(device, EnumCurrentSettings, ref dm) || dm.dmPelsWidth == 0) return null;
        return new Rectangle(dm.dmPositionX, dm.dmPositionY, dm.dmPelsWidth, dm.dmPelsHeight);
    }

    /// <summary>GDI device name (\\.\DISPLAYn) of the active path that drives the given target, or null.</summary>
    public static string? SourceNameForTarget(Luid adapter, uint targetId)
    {
        UseOf(adapter, targetId, out string? device);
        return device;
    }

    /// <summary>
    /// What Windows does with a monitor right now, and the GDI device name of its source when it is on.
    /// Asked with QDC_VIRTUAL_MODE_AWARE on purpose: when monitors of different display adapters duplicate
    /// each other (what a laptop does with a monitor it has not seen before), the plain query pretends
    /// that all of them hang off the primary adapter under made-up target ids and reports the real target
    /// as not connected. Only the virtual-mode view shows the monitor: active, on the same desktop area as
    /// the others.
    /// </summary>
    public static MonitorUse UseOf(Luid adapter, uint targetId, out string? device)
    {
        device = null;
        if ((Query(QdcOnlyActivePaths | QdcVirtualModeAware) ?? QueryActive()) is not { } active) return MonitorUse.Off;
        int own = -1;
        for (int i = 0; i < active.PathCount && own < 0; i++)
            if (IsTarget(active.Paths.AsSpan(i * PathInfoSize, PathInfoSize), adapter, targetId)) own = i;
        if (own < 0) return MonitorUse.Off;

        ReadOnlySpan<byte> ownPath = active.Paths.AsSpan(own * PathInfoSize, PathInfoSize);
        device = SourceName(ownPath);
        Rectangle? ownArea = SourceArea(active.Paths, active.Modes, active.ModeCount, own);
        for (int i = 0; i < active.PathCount; i++)
        {
            if (i == own) continue;
            if (active.Paths.AsSpan(i * PathInfoSize, 12).SequenceEqual(ownPath[..12])) return MonitorUse.Duplicate; // same source
            if (ownArea is { } a && SourceArea(active.Paths, active.Modes, active.ModeCount, i) is { } b && a.IntersectsWith(b))
                return MonitorUse.Duplicate;
        }
        return MonitorUse.Extension;
    }

    /// <summary>The active monitors as Windows arranges them, for the log: device, monitor name, size and place.</summary>
    public static string Describe()
    {
        if ((Query(QdcOnlyActivePaths | QdcVirtualModeAware) ?? QueryActive()) is not { } active) return "unknown";
        var parts = new List<string>();
        for (int i = 0; i < active.PathCount; i++)
        {
            ReadOnlySpan<byte> path = active.Paths.AsSpan(i * PathInfoSize, PathInfoSize);
            string area = SourceArea(active.Paths, active.Modes, active.ModeCount, i) is { } r ? $"{r.Width}x{r.Height} at ({r.X},{r.Y})" : "no mode";
            parts.Add($"{SourceName(path) ?? "?"} \"{TargetName(path)}\" {area}");
        }
        return string.Join("; ", parts);
    }

    private static string? SourceName(ReadOnlySpan<byte> path)
    {
        var request = new byte[SourceNameSize];
        BitConverter.TryWriteBytes(request.AsSpan(0), DisplayConfigDeviceInfoGetSourceName);
        BitConverter.TryWriteBytes(request.AsSpan(4), SourceNameSize);
        path[..12].CopyTo(request.AsSpan(8)); // source adapter LUID and source id
        return DisplayConfigGetDeviceInfo(request) == 0 ? Text(request.AsSpan(20, 64)) : null;
    }

    private static string TargetName(ReadOnlySpan<byte> path)
    {
        var request = new byte[TargetNameSize];
        BitConverter.TryWriteBytes(request.AsSpan(0), DisplayConfigDeviceInfoGetTargetName);
        BitConverter.TryWriteBytes(request.AsSpan(4), TargetNameSize);
        path.Slice(20, 12).CopyTo(request.AsSpan(8)); // target adapter LUID and target id
        return DisplayConfigGetDeviceInfo(request) == 0 ? Text(request.AsSpan(36, 128)) : "";
    }

    private static string Text(ReadOnlySpan<byte> utf16)
    {
        string text = System.Text.Encoding.Unicode.GetString(utf16);
        int end = text.IndexOf('\0');
        return end >= 0 ? text[..end] : text;
    }

    /// <summary>Desktop area of a path's source; null when the path carries no source mode.</summary>
    private static Rectangle? SourceArea(byte[] paths, byte[] modes, uint modeCount, int pathIndex)
    {
        ReadOnlySpan<byte> path = paths.AsSpan(pathIndex * PathInfoSize, PathInfoSize);
        uint index = BitConverter.ToUInt32(path[PathSourceModeIdxOffset..]);
        // A virtual-mode path packs the clone group (low half) and the source mode index (high half) into this field.
        if ((BitConverter.ToUInt32(path[PathFlagsOffset..]) & DisplayConfigPathSupportVirtualMode) != 0) index >>= 16;
        if (index >= modeCount) return null;
        ReadOnlySpan<byte> mode = modes.AsSpan((int)index * ModeInfoSize, ModeInfoSize);
        if (BitConverter.ToInt32(mode) != DisplayConfigModeInfoTypeSource) return null;
        // DISPLAYCONFIG_SOURCE_MODE: width, height, pixelFormat, position.
        return new Rectangle(BitConverter.ToInt32(mode[28..]), BitConverter.ToInt32(mode[32..]),
            BitConverter.ToInt32(mode[16..]), BitConverter.ToInt32(mode[20..]));
    }

    /// <summary>Switches <paramref name="device"/> to the mode unless it already runs it. Failures are logged only.</summary>
    public static void EnsureMode(string device, int width, int height, int refreshRate, IPremoLog log)
    {
        DEVMODE dm = NewDevMode();
        if (!EnumDisplaySettings(device, EnumCurrentSettings, ref dm)) return;
        if (dm.dmPelsWidth == width && dm.dmPelsHeight == height) return;
        dm.dmPelsWidth = width;
        dm.dmPelsHeight = height;
        dm.dmDisplayFrequency = refreshRate;
        dm.dmFields = DmPelsWidth | DmPelsHeight | DmDisplayFrequency;
        int result = ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero);
        log.Info(result == DispChangeSuccessful
            ? $"vdisplay: {device} set to {width}×{height}@{refreshRate}"
            : $"vdisplay: setting {device} to {width}×{height} failed (code {result})");
    }

    /// <summary>Device name of the primary monitor.</summary>
    public static string? PrimaryDevice()
    {
        foreach ((string name, int flags) in AttachedDevices())
            if ((flags & DisplayDevicePrimaryDevice) != 0) return name;
        return null;
    }

    /// <summary>
    /// Makes <paramref name="device"/> the primary monitor (the one at (0,0)). Every monitor keeps its mode
    /// and its place relative to the others; the whole layout only shifts. Applied in one SetDisplayConfig
    /// call, so Windows never sees an intermediate layout with overlapping monitors.
    /// </summary>
    public static bool SetPrimary(string device, IPremoLog log)
    {
        if (Bounds(device) is not { } target || QueryActive() is not { } active)
        {
            log.Info($"display: cannot read the layout to make {device} primary");
            return false;
        }
        (byte[] paths, uint pathCount, byte[] modes, uint modeCount) = active;
        for (int i = 0; i < modeCount; i++)
        {
            Span<byte> mode = modes.AsSpan(i * ModeInfoSize, ModeInfoSize);
            if (BitConverter.ToInt32(mode) != DisplayConfigModeInfoTypeSource) continue;
            // DISPLAYCONFIG_SOURCE_MODE: width, height, pixelFormat, then POINTL position at offset 12 of the union (28 overall).
            BitConverter.TryWriteBytes(mode[28..], BitConverter.ToInt32(mode[28..]) - target.X);
            BitConverter.TryWriteBytes(mode[32..], BitConverter.ToInt32(mode[32..]) - target.Y);
        }
        int result = ApplyConfig(paths, pathCount, modes, modeCount);
        log.Info(result == 0 ? $"display: {device} is now the primary monitor" : $"display: making {device} primary failed (code {result})");
        return result == 0;
    }

    /// <summary>
    /// One line per attached monitor: device, mode, position, primary. Equal strings mean an unchanged layout.
    /// <paramref name="except"/> leaves one device (the virtual monitor) out.
    /// </summary>
    public static string Summary(string? except = null)
    {
        var parts = new List<string>();
        foreach ((string name, int flags) in AttachedDevices())
        {
            if (name == except) continue;
            DEVMODE dm = NewDevMode();
            if (!EnumDisplaySettings(name, EnumCurrentSettings, ref dm)) continue;
            parts.Add($"{name} {dm.dmPelsWidth}x{dm.dmPelsHeight}@{dm.dmDisplayFrequency} at ({dm.dmPositionX},{dm.dmPositionY})" +
                ((flags & DisplayDevicePrimaryDevice) != 0 ? " primary" : ""));
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join("; ", parts);
    }

    /// <summary>The active display configuration as QueryDisplayConfig returns it; null when the query fails.</summary>
    internal static (byte[] Paths, uint PathCount, byte[] Modes, uint ModeCount)? QueryActive() => Query(QdcOnlyActivePaths);

    private static (byte[] Paths, uint PathCount, byte[] Modes, uint ModeCount)? Query(uint flags)
    {
        // The configuration can change between the two calls; ERROR_INSUFFICIENT_BUFFER then asks for another round.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount) != 0) return null;
            var paths = new byte[pathCount * PathInfoSize];
            var modes = new byte[modeCount * ModeInfoSize];
            int result = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result == 0) return (paths, pathCount, modes, modeCount);
            if (result != ErrorInsufficientBuffer) return null;
        }
        return null;
    }

    private static bool IsTarget(ReadOnlySpan<byte> path, Luid adapter, uint targetId) =>
        new Luid(BitConverter.ToUInt32(path[20..]), BitConverter.ToInt32(path[24..])) == adapter && BitConverter.ToUInt32(path[28..]) == targetId;

    /// <summary>
    /// What Windows knows about a monitor: how many display paths lead to it, on how many of them it is
    /// reported as connected, and whether one is active (the monitor is part of the desktop).
    /// </summary>
    public static (int Paths, int Available, bool Active) TargetState(Luid adapter, uint targetId)
    {
        if (Query(QdcAllPaths) is not { } all) return (0, 0, false);
        int paths = 0, available = 0;
        bool active = false;
        for (int i = 0; i < all.PathCount; i++)
        {
            ReadOnlySpan<byte> path = all.Paths.AsSpan(i * PathInfoSize, PathInfoSize);
            if (!IsTarget(path, adapter, targetId)) continue;
            paths++;
            if (BitConverter.ToInt32(path[PathTargetAvailableOffset..]) != 0) available++;
            if ((BitConverter.ToUInt32(path[PathFlagsOffset..]) & DisplayConfigPathActive) != 0) active = true;
        }
        return (paths, available, active);
    }

    /// <summary>Applies a configuration from <see cref="QueryActive"/>; with <paramref name="save"/> Windows also recalls it for this set of monitors.</summary>
    internal static int ApplyConfig(byte[] paths, uint pathCount, byte[] modes, uint modeCount, bool save = true) =>
        SetDisplayConfig(pathCount, paths, modeCount, modes, SdcApply | SdcUseSuppliedDisplayConfig | SdcAllowChanges | (save ? SdcSaveToDatabase : 0));

    /// <summary>
    /// Makes the desktop "the monitors of <paramref name="saved"/> exactly as they were, plus one more monitor
    /// (the virtual one) as an extension", and has Windows remember that for this set of monitors.
    /// Returns what was done, for the log.
    /// </summary>
    /// <remarks>
    /// Windows offers no call for "add this monitor as an extension". The one that works is a complete
    /// configuration: the user's paths with their modes, plus a path to the new monitor without modes
    /// (Windows then picks its preferred mode and a free place). While Windows duplicates the desktop across
    /// display adapters the new monitor cannot be addressed that way (see <see cref="UseOf"/>), and the same
    /// request in the virtual-mode form is refused (error 87, tried). So a monitor that is on but used
    /// wrongly is first switched off by applying the user's configuration alone; that always works.
    /// </remarks>
    internal static string MakeExtension((byte[] Paths, uint PathCount, byte[] Modes, uint ModeCount) saved, Luid adapter, uint targetId,
        Func<bool> cancelled)
    {
        string steps = "";
        if (UseOf(adapter, targetId, out _) != MonitorUse.Off)
        {
            int restore = ApplyConfig(saved.Paths, saved.PathCount, saved.Modes, saved.ModeCount, save: false);
            steps = $"the layout from before the session applied (code {restore}), ";
            for (int waited = 0; waited < 2000 && !cancelled() && UseOf(adapter, targetId, out _) != MonitorUse.Off; waited += 50)
                Thread.Sleep(50);
        }
        return steps + $"the virtual monitor added as an extension (code {ApplyWithExtra(saved, adapter, targetId)})";
    }

    /// <summary>
    /// The configuration described at <see cref="MakeExtension"/>. Returns 0 on success, a Win32 error code
    /// otherwise (-1: no display path leads to the monitor).
    /// </summary>
    internal static int ApplyWithExtra((byte[] Paths, uint PathCount, byte[] Modes, uint ModeCount) saved, Luid adapter, uint targetId)
    {
        ReadOnlySpan<byte> savedPaths = saved.Paths.AsSpan(0, (int)saved.PathCount * PathInfoSize);
        if (Query(QdcAllPaths) is not { } all) return -1;

        // Any path to the monitor whose source drives none of the user's monitors (sharing one would duplicate
        // it). One that Windows reports as connected is preferred; without one the request is made anyway,
        // so that the log shows Windows' answer.
        byte[]? extra = null;
        bool connected = false;
        for (int i = 0; i < all.PathCount && !connected; i++)
        {
            ReadOnlySpan<byte> path = all.Paths.AsSpan(i * PathInfoSize, PathInfoSize);
            if (!IsTarget(path, adapter, targetId)) continue;
            bool sourceTaken = false;
            for (int s = 0; s < saved.PathCount && !sourceTaken; s++)
                sourceTaken = savedPaths.Slice(s * PathInfoSize, 12).SequenceEqual(path[..12]);
            if (sourceTaken) continue;
            connected = BitConverter.ToInt32(path[PathTargetAvailableOffset..]) != 0;
            if (connected || extra is null) extra = path.ToArray();
        }
        if (extra is null) return -1;

        BitConverter.TryWriteBytes(extra.AsSpan(PathSourceModeIdxOffset), DisplayConfigPathModeIdxInvalid);
        BitConverter.TryWriteBytes(extra.AsSpan(PathTargetModeIdxOffset), DisplayConfigPathModeIdxInvalid);
        BitConverter.TryWriteBytes(extra.AsSpan(PathFlagsOffset), BitConverter.ToUInt32(extra, PathFlagsOffset) | DisplayConfigPathActive);
        byte[] paths = [.. savedPaths, .. extra];
        return ApplyConfig(paths, saved.PathCount + 1, saved.Modes, saved.ModeCount);
    }

    private static IEnumerable<(string Name, int Flags)> AttachedDevices()
    {
        var device = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        for (uint i = 0; EnumDisplayDevices(null, i, ref device, 0); i++)
        {
            if ((device.StateFlags & DisplayDeviceAttachedToDesktop) != 0) yield return (device.DeviceName, device.StateFlags);
            device.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
        }
    }

    private static DEVMODE NewDevMode() => new() { dmSize = (short)Marshal.SizeOf<DEVMODE>() };

    private const int EnumCurrentSettings = -1;
    private const int DmPelsWidth = 0x80000, DmPelsHeight = 0x100000, DmDisplayFrequency = 0x400000;
    private const int CdsUpdateRegistry = 0x1;
    private const int DispChangeSuccessful = 0;
    private const int DisplayDeviceAttachedToDesktop = 0x1, DisplayDevicePrimaryDevice = 0x4;
    private const uint QdcAllPaths = 0x1, QdcOnlyActivePaths = 0x2, QdcVirtualModeAware = 0x10;
    private const uint SdcUseSuppliedDisplayConfig = 0x20, SdcApply = 0x80, SdcSaveToDatabase = 0x200, SdcAllowChanges = 0x400;
    private const int PathInfoSize = 72, ModeInfoSize = 64, SourceNameSize = 84, TargetNameSize = 420;
    private const int PathSourceModeIdxOffset = 12, PathTargetModeIdxOffset = 32, PathTargetAvailableOffset = 60, PathFlagsOffset = 68;
    private const uint DisplayConfigPathActive = 0x1, DisplayConfigPathSupportVirtualMode = 0x8, DisplayConfigPathModeIdxInvalid = 0xFFFFFFFF;
    private const int DisplayConfigDeviceInfoGetSourceName = 1, DisplayConfigDeviceInfoGetTargetName = 2, DisplayConfigModeInfoTypeSource = 1;
    private const int ErrorInsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DISPLAY_DEVICE displayDevice, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string deviceName, ref DEVMODE devMode, IntPtr hwnd, int flags, IntPtr param);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint pathCount, byte[] paths, uint modeCount, byte[] modes, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] byte[] paths, ref uint modeCount, [Out] byte[] modes,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] request);
}
