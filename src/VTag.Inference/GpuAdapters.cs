using System.Runtime.InteropServices;

namespace VTag.Inference;

public sealed record GpuAdapter(int Index, string Name, uint VendorId, bool IsUma, bool SupportsDirectML = true)
{
    public bool IsIntelIntegrated => VendorId == 0x8086 && IsUma;
}

public static unsafe class GpuAdapters
{
    private const int DxgiNotFound = unchecked((int)0x887A0002);
    private const int FeatureLevel11 = 0xB000;
    private const int FeatureArchitecture1 = 16;
    private const uint SoftwareAdapter = 2;
    private static readonly Guid FactoryId = new("7b7166ec-21c7-44ae-b21a-c9ae321ae369");
    private static readonly Guid DeviceId = new("189819f1-1db6-4b57-be54-1821339b85f7");
    private static readonly Guid AdapterOneId = new("29038f61-3839-4626-91fd-086879011a05");

    public static IReadOnlyList<GpuAdapter> List()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        Guid iid = FactoryId;
        nint factory;
        Marshal.ThrowExceptionForHR(CreateDXGIFactory(&iid, &factory));
        try
        {
            // DirectML uses IDXGIFactory::EnumAdapters order, including non-target adapters.
            var enumerate = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 7);
            var adapters = new List<GpuAdapter>();
            for (int index = 0; ; index++)
            {
                nint adapter;
                int result = enumerate(factory, (uint)index, &adapter);
                if (result == DxgiNotFound)
                    return adapters.AsReadOnly();
                Marshal.ThrowExceptionForHR(result);
                try
                {
                    AdapterDescription description;
                    var describe = (delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)Slot(adapter, 8);
                    Marshal.ThrowExceptionForHR(describe(adapter, &description));
                    var name = new ReadOnlySpan<char>(description.Name, 128).TrimEnd('\0').ToString();
                    bool uma = false;
                    bool hardware = IsHardware(adapter) && TryCreateDevice(adapter, out uma);
                    adapters.Add(new GpuAdapter(index, name, description.VendorId, uma, hardware));
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
        }
        finally
        {
            Marshal.Release(factory);
        }
    }

    private static bool IsHardware(nint adapter)
    {
        Guid iid = AdapterOneId;
        nint typed;
        var query = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(adapter, 0);
        if (query(adapter, &iid, &typed) < 0)
            return false;
        try
        {
            AdapterDescriptionOne description;
            var describe = (delegate* unmanaged[Stdcall]<nint, AdapterDescriptionOne*, int>)Slot(typed, 10);
            return describe(typed, &description) >= 0 && (description.Flags & SoftwareAdapter) == 0;
        }
        finally
        {
            Marshal.Release(typed);
        }
    }

    private static bool TryCreateDevice(nint adapter, out bool uma)
    {
        uma = false;
        Guid iid = DeviceId;
        nint device;
        if (D3D12CreateDevice(adapter, FeatureLevel11, &iid, &device) < 0)
            return false;
        try
        {
            var check = (delegate* unmanaged[Stdcall]<nint, int, Architecture*, uint, int>)Slot(device, 13);
            Architecture architecture = default;
            uma = check(device, FeatureArchitecture1, &architecture, (uint)sizeof(Architecture)) >= 0 &&
                architecture.Uma != 0;
            return true;
        }
        finally
        {
            Marshal.Release(device);
        }
    }

    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory(Guid* iid, nint* factory);

    [DllImport("d3d12.dll", ExactSpelling = true)]
    private static extern int D3D12CreateDevice(nint adapter, int featureLevel, Guid* iid, nint* device);

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDescription
    {
        public fixed char Name[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubsystemId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLowPart;
        public int LuidHighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDescriptionOne
    {
        public AdapterDescription Description;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Architecture
    {
        public uint NodeIndex;
        public int TileBasedRenderer;
        public int Uma;
        public int CacheCoherentUma;
        public int IsolatedMmu;
    }
}
