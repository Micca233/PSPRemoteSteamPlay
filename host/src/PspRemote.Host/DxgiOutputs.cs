using System.Runtime.InteropServices;

namespace PspRemote.Host;

/// <summary>
/// Finds the DXGI adapter and output index of a monitor. ffmpeg's ddagrab counts outputs per adapter
/// (the adapter of its D3D11 device), so capturing a monitor that hangs off another GPU, such as a
/// virtual monitor rendered by the discrete GPU, needs both numbers.
/// </summary>
internal static class DxgiOutputs
{
    /// <summary>(adapter, output) of the GDI device \\.\DISPLAYn, or null when DXGI does not list it.</summary>
    public static (int Adapter, int Output)? Find(string deviceName)
    {
        Guid factoryId = typeof(IDXGIFactory1).GUID;
        if (CreateDXGIFactory1(ref factoryId, out IDXGIFactory1? factory) != 0 || factory is null) return null;
        try
        {
            for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter) == 0 && adapter is not null; a++)
            {
                try
                {
                    for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output) == 0 && output is not null; o++)
                    {
                        try
                        {
                            if (output.GetDesc(out DXGI_OUTPUT_DESC desc) == 0 && string.Equals(desc.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                                return ((int)a, (int)o);
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(output);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter);
                }
            }
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public int Left, Top, Right, Bottom;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    // Vtable order matters; methods that are never called are declared without parameters as placeholders.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumAdapters();
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1? adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        [PreserveSig] int EnumOutputs(uint index, out IDXGIOutput? output);
    }

    [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutput
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        [PreserveSig] int GetDesc(out DXGI_OUTPUT_DESC desc);
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1? factory);
}
