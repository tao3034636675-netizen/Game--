using System.Runtime.InteropServices;

namespace FullThrottleGameMode.Core;

// Read-only DXGI descriptions link dedicated capacity to the LUID in Windows performance counters.
internal static class GraphicsAdapterMemoryProbe
{
    internal sealed record Adapter(string CounterPrefix, double CapacityMb);

    [DllImport("dxgi.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1(IntPtr self, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1(IntPtr self, out AdapterDescription description);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    internal static Adapter? FindLargestDedicatedAdapter()
    {
        IntPtr factory = IntPtr.Zero;
        try
        {
            var id = new Guid("770AAE78-F26F-4DBA-A829-253C83D1B387");
            if (CreateDXGIFactory1(ref id, out factory) < 0 || factory == IntPtr.Zero) return null;
            Adapter? best = null;
            var enumerate = Method<EnumAdapters1>(factory, 12);
            for (uint index = 0; index < 32; index++)
            {
                IntPtr adapter = IntPtr.Zero;
                try
                {
                    if (enumerate(factory, index, out adapter) < 0 || adapter == IntPtr.Zero) break;
                    if (Method<GetDesc1>(adapter, 10)(adapter, out var desc) < 0 || (desc.Flags & 2) != 0) continue;
                    double mb = desc.DedicatedVideoMemory.ToUInt64() / (1024.0 * 1024.0);
                    if (mb <= 0 || (best != null && mb <= best.CapacityMb)) continue;
                    best = new Adapter($"luid_0x{unchecked((uint)desc.LuidHigh):X8}_0x{desc.LuidLow:X8}_", mb);
                }
                finally { if (adapter != IntPtr.Zero) Marshal.Release(adapter); }
            }
            return best;
        }
        catch { return null; }
        finally { if (factory != IntPtr.Zero) Marshal.Release(factory); }
    }
}
