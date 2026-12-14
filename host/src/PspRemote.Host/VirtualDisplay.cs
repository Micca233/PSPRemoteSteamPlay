using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// One monitor added through the SudoVDA virtual display driver (docs/02 section "virtual display").
/// The driver removes every monitor of an owner that has not talked to it for three seconds, so a crashed
/// host leaves no stray screen. That is also why the pings start before the monitor is added: on a
/// machine where Windows needs longer than that to bring a new monitor up (it installs a device for it
/// the first time), a host that only starts pinging afterwards loses the monitor before it ever shows.
/// </summary>
internal sealed class VirtualDisplay : IDisposable
{
    /// <summary>Fixed, so Windows remembers this monitor's position and scaling between sessions.</summary>
    private static readonly Guid MonitorGuid = new("5f3c9d1e-7a52-4c8b-9e0f-505350524d54");

    private static readonly Guid InterfaceGuid = new("e5bcc234-1e0c-418a-a0d4-ef8b7501414d");

    private const uint IoctlAdd = 0x800, IoctlRemove = 0x801, IoctlGetWatchdog = 0x803, IoctlPing = 0x888, IoctlProtocolVersion = 0x8FF;

    /// <summary>Protocol major version this client speaks (third-party/sudovda/sudovda-ioctl.h).</summary>
    private const byte ProtocolMajor = 0;
    private const byte ProtocolMinor = 2;

    private readonly SafeFileHandle _device;
    private readonly IPremoLog _log;
    private readonly System.Threading.Timer _ping;
    private readonly object _gate = new();
    private string? _deviceName;
    private bool _removed;

    private VirtualDisplay(SafeFileHandle device, IPremoLog log, TimeSpan pingInterval)
    {
        _device = device;
        _log = log;
        _ping = new System.Threading.Timer(_ => Ping(), null, TimeSpan.Zero, pingInterval);
    }

    public Luid Adapter { get; private set; }

    public uint TargetId { get; private set; }

    /// <summary>GDI name such as \\.\DISPLAY9 once Windows has made the monitor part of the desktop; null before that.</summary>
    public string? DeviceName => _deviceName ??= DisplayModes.SourceNameForTarget(Adapter, TargetId);

    /// <summary>Makes <see cref="DeviceName"/> ask Windows again (the name can change when the monitors are rearranged).</summary>
    public void ForgetName() => _deviceName = null;

    /// <summary>Desktop rectangle of the monitor right now (the user may move it); empty while it is not part of the desktop.</summary>
    public Rectangle Bounds => DeviceName is { } name ? DisplayModes.Bounds(name) ?? Rectangle.Empty : Rectangle.Empty;

    /// <summary>"ok", or why the driver cannot be used; for the self-test and the tray.</summary>
    public static string Probe()
    {
        using SafeFileHandle? device = OpenDevice();
        if (device is null) return "not installed";
        return ProtocolError(device) ?? "ok";
    }

    public static bool DriverInstalled
    {
        get
        {
            using SafeFileHandle? device = OpenDevice();
            return device is not null;
        }
    }

    /// <summary>
    /// Plugs in a monitor of the given mode. Windows makes it part of the desktop a moment later
    /// (<see cref="DeviceName"/> turns non-null). Null (logged) when the driver is missing or refuses.
    /// </summary>
    public static VirtualDisplay? TryAdd(int width, int height, int refreshRate, IPremoLog log)
    {
        SafeFileHandle? device = OpenDevice();
        if (device is null)
        {
            log.Info("vdisplay: the SudoVDA driver is not installed");
            return null;
        }
        if (ProtocolError(device) is { } error)
        {
            log.Info($"vdisplay: {error}");
            device.Dispose();
            return null;
        }

        var watchdog = new byte[8];
        TimeSpan pingInterval = TimeSpan.FromSeconds(1);
        if (Control(device, IoctlGetWatchdog, null, watchdog) && BitConverter.ToUInt32(watchdog, 0) is uint timeout and > 0)
            pingInterval = TimeSpan.FromMilliseconds(Math.Max(200, timeout * 1000 / 3));
        var display = new VirtualDisplay(device, log, pingInterval);

        byte[] add = new byte[56];
        BitConverter.TryWriteBytes(add.AsSpan(0), (uint)width);
        BitConverter.TryWriteBytes(add.AsSpan(4), (uint)height);
        BitConverter.TryWriteBytes(add.AsSpan(8), (uint)refreshRate);
        MonitorGuid.TryWriteBytes(add.AsSpan(12));
        "PSP Remote"u8.CopyTo(add.AsSpan(28));   // DeviceName[14]
        "PSPREMOTE01"u8.CopyTo(add.AsSpan(42));  // SerialNumber[14]
        var added = new byte[12];
        if (!Control(device, IoctlAdd, add, added))
        {
            int code = Marshal.GetLastWin32Error();
            log.Info($"vdisplay: adding a {width}×{height} monitor failed: {new Win32Exception(code).Message} ({code})");
            display._removed = true; // nothing to remove
            display.Dispose();
            return null;
        }
        display.Adapter = new Luid(BitConverter.ToUInt32(added, 0), BitConverter.ToInt32(added, 4));
        display.TargetId = BitConverter.ToUInt32(added, 8);
        return display;
    }

    public void Dispose()
    {
        _ping.Dispose();
        lock (_gate)
        {
            if (_device.IsClosed) return;
            if (!_removed)
            {
                _removed = true;
                string name = _deviceName ?? "the virtual monitor";
                byte[] remove = MonitorGuid.ToByteArray();
                if (Control(_device, IoctlRemove, remove, null)) _log.Info($"vdisplay: removed {name}");
                else _log.Info($"vdisplay: removing {name} failed ({Marshal.GetLastWin32Error()}); the driver drops it within seconds");
            }
            _device.Dispose();
        }
    }

    private void Ping()
    {
        lock (_gate)
        {
            if (_removed || _device.IsClosed) return;
            if (!Control(_device, IoctlPing, null, null)) _log.Info($"vdisplay: ping failed ({Marshal.GetLastWin32Error()})");
        }
    }

    private static string? ProtocolError(SafeFileHandle device)
    {
        var version = new byte[4];
        if (!Control(device, IoctlProtocolVersion, null, version))
            return $"the driver does not report its protocol version ({Marshal.GetLastWin32Error()})";
        if (version[0] != ProtocolMajor || version[1] < ProtocolMinor)
            return $"driver protocol {version[0]}.{version[1]}.{version[2]} is not compatible with {ProtocolMajor}.{ProtocolMinor}";
        return null;
    }

    private static SafeFileHandle? OpenDevice()
    {
        Guid guid = InterfaceGuid;
        IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == new IntPtr(-1)) return null;
        try
        {
            var data = new SpDeviceInterfaceData { cbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data); i++)
            {
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                IntPtr detail = Marshal.AllocHGlobal(size);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W: cbSize is 8 on 64-bit (DWORD + WCHAR[1], padded).
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref data, detail, size, out _, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(detail + 4)!;
                    SafeFileHandle handle = CreateFile(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite,
                        IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                    if (!handle.IsInvalid) return handle;
                    handle.Dispose();
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
            return null;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool Control(SafeFileHandle device, uint function, byte[]? input, byte[]? output)
    {
        uint code = (0x22u << 16) | (function << 2); // CTL_CODE(FILE_DEVICE_UNKNOWN, function, METHOD_BUFFERED, FILE_ANY_ACCESS)
        return DeviceIoControl(device, code, input, input?.Length ?? 0, output, output?.Length ?? 0, out _, IntPtr.Zero);
    }

    private const int DigcfPresent = 0x2, DigcfDeviceInterface = 0x10;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint FileShareRead = 1, FileShareWrite = 2, OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr parent, int flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr deviceInfo, ref Guid interfaceGuid, uint index, ref SpDeviceInterfaceData data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SpDeviceInterfaceData data, IntPtr detail, int detailSize,
        out int requiredSize, IntPtr deviceInfo);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[]? output, int outputSize,
        out int returned, IntPtr overlapped);
}
