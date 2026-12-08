using System.Runtime.InteropServices;

namespace MirrorCamera.AiSegmentation;

/// <summary>
/// Queries Windows DXGI 1.1 hardware adapters so ONNX Runtime DirectML automatically targets
/// high-performance discrete GPUs (e.g. NVIDIA RTX) over integrated GPUs on hybrid laptops,
/// and avoids software WARP adapters (where multi-threaded AVX2 CPUExecutionProvider is faster).
/// </summary>
internal static unsafe class DxgiAdapterSelector
{
    private static readonly Guid IidIdxgiFactory1 = new("770AAE78-F26F-4DBA-A829-253C83D1B387");
    private const uint DxgiAdapterFlagSoftware = 2u;

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint ppFactory);

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiAdapterDesc1
    {
        public fixed ushort Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    public readonly record struct HardwareAdapterCandidate(int DeviceId, string Name, ulong DedicatedVramBytes);

    public static IReadOnlyList<HardwareAdapterCandidate> GetRankedHardwareAdapters()
    {
        var list = new List<HardwareAdapterCandidate>();
        nint factory = 0;

        try
        {
            int hr = CreateDXGIFactory1(in IidIdxgiFactory1, out factory);
            if (hr < 0 || factory == 0)
            {
                return [new HardwareAdapterCandidate(0, "Default GPU", 0)];
            }

            // IDXGIFactory1::EnumAdapters1 is vtable slot 12
            nint* factoryVtbl = *(nint**)factory;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)factoryVtbl[12];

            for (uint idx = 0; idx < 16; idx++)
            {
                int enumHr = enumAdapters1(factory, idx, out nint adapter);
                if (enumHr < 0 || adapter == 0)
                {
                    break;
                }

                try
                {
                    // IDXGIAdapter1::GetDesc1 is vtable slot 10
                    nint* adapterVtbl = *(nint**)adapter;
                    var getDesc1 = (delegate* unmanaged[Stdcall]<nint, out DxgiAdapterDesc1, int>)adapterVtbl[10];

                    if (getDesc1(adapter, out DxgiAdapterDesc1 desc) >= 0)
                    {
                        bool isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0 || desc.VendorId == 0x1414; // 0x1414 = Microsoft Basic Render Driver
                        if (!isSoftware)
                        {
                            string name = Marshal.PtrToStringUni((nint)desc.Description) ?? $"GPU {idx}";
                            list.Add(new HardwareAdapterCandidate((int)idx, name.Trim(), (ulong)desc.DedicatedVideoMemory));
                        }
                    }
                }
                finally
                {
                    ReleaseComObject(adapter);
                }
            }
        }
        catch
        {
            // If DXGI enumeration is unavailable, fall back to trying device 0
            if (list.Count == 0)
            {
                list.Add(new HardwareAdapterCandidate(0, "Default GPU", 0));
            }
        }
        finally
        {
            if (factory != 0)
            {
                ReleaseComObject(factory);
            }
        }

        // Sort discrete GPUs with highest dedicated VRAM first (e.g. RTX 4050 6GB ahead of Iris Xe 128MB)
        list.Sort((a, b) => b.DedicatedVramBytes.CompareTo(a.DedicatedVramBytes));
        return list;
    }

    private static void ReleaseComObject(nint ptr)
    {
        if (ptr == 0)
        {
            return;
        }

        nint* vtbl = *(nint**)ptr;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2];
        release(ptr);
    }
}
