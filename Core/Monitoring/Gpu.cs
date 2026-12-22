using System.Runtime.InteropServices;

namespace TaskDeck.Core.Monitoring;

internal sealed record GpuAdapter(string Name, string LuidKey, bool IsNvidia, ulong DedicatedMemory, ulong SharedMemory);

/// <summary>Lists graphics adapters through DXGI, for any vendor.</summary>
internal static class GpuAdapters
{
    public static List<GpuAdapter> List()
    {
        var list = new List<GpuAdapter>();
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out var factory) != 0) return list;
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter) == 0; i++)
            {
                if (adapter.GetDesc1(out var d) == 0 && (d.Flags & 2) == 0) // 2 = software renderer
                    list.Add(new GpuAdapter(d.Description.Trim(), $"luid_0x{d.LuidHigh:X8}_0x{d.LuidLow:X8}".ToLowerInvariant(),
                        d.VendorId == 0x10DE, (ulong)d.DedicatedVideoMemory, (ulong)d.SharedSystemMemory));
                Marshal.ReleaseComObject(adapter);
            }
            Marshal.ReleaseComObject(factory);
        }
        catch (Exception e) when (e is COMException or DllNotFoundException or InvalidCastException) { }
        return list.DistinctBy(a => a.LuidKey).ToList();
    }

    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid iid, out IDXGIFactory1 factory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Desc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow; public int LuidHigh;
        public uint Flags;
    }

    // Unused slots keep the COM vtable order.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIFactory1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIAdapter1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out Desc1 desc);
    }
}

/// <summary>Temperature and power for NVIDIA cards. Everything returns null when the driver library is absent.</summary>
internal sealed class Nvml
{
    readonly bool _ok;

    public Nvml()
    {
        try { _ok = nvmlInit_v2() == 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
    }

    public (int? Temp, double? Watts) Read(uint index)
    {
        if (!_ok || nvmlDeviceGetHandleByIndex_v2(index, out var device) != 0) return (null, null);
        int? temp = nvmlDeviceGetTemperature(device, 0, out var t) == 0 ? (int)t : null;
        double? watts = nvmlDeviceGetPowerUsage(device, out var mw) == 0 ? mw / 1000.0 : null;
        return (temp, watts);
    }

    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
}
