using System.Runtime.InteropServices;

namespace FullThrottleGameMode.Core;

internal readonly struct NvmlTelemetrySample
{
    public int PowerW { get; init; }
    public int TempC { get; init; }
    public int GraphicsClockMhz { get; init; }
    public int MemClockMhz { get; init; }
    public int GpuUtilPct { get; init; }
    public int MemUtilPct { get; init; }
    public int FanSpeedPct { get; init; }
}

/// <summary>
/// Zero-dependency runtime loader for NVIDIA NVML (nvml.dll, bundled with every GeForce driver).
/// Provides live GPU board power (W), core/VRAM clocks, temperature, and utilization on RTX/GTX cards
/// while staying 100% dormant on AMD/Intel systems.
/// </summary>
internal sealed class NvidiaNvmlProbe : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitV2Fn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexV2Fn(uint index, out IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerUsageFn(IntPtr device, out uint milliwatts);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetTemperatureFn(IntPtr device, uint sensorType, out uint tempC);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetClockInfoFn(IntPtr device, uint clockType, out uint mhz);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUtilizationRatesFn(IntPtr device, out NvmlUtilization utilization);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetFanSpeedFn(IntPtr device, out uint speedPct);

    private readonly object _lock = new();
    private IntPtr _dllHandle;
    private IntPtr _device;
    private bool _initialized;
    private bool _disposed;

    private NvmlShutdownFn? _shutdown;
    private NvmlDeviceGetPowerUsageFn? _getPower;
    private NvmlDeviceGetTemperatureFn? _getTemp;
    private NvmlDeviceGetClockInfoFn? _getClock;
    private NvmlDeviceGetUtilizationRatesFn? _getUtil;
    private NvmlDeviceGetFanSpeedFn? _getFan;

    public bool IsAvailable => _initialized && !_disposed && _device != IntPtr.Zero;

    public NvidiaNvmlProbe()
    {
        TryInitialize();
    }

    private void TryInitialize()
    {
        lock (_lock)
        {
            if (_disposed || _initialized) return;
            try
            {
                IntPtr h = IntPtr.Zero;
                string[] candidates =
                {
                    "nvml.dll",
                    Path.Combine(Environment.SystemDirectory, "nvml.dll"),
                    @"C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll"
                };
                foreach (string c in candidates)
                {
                    if (NativeLibrary.TryLoad(c, out h) && h != IntPtr.Zero)
                        break;
                }
                if (h == IntPtr.Zero) return;

                if (!TryGetExport<NvmlInitV2Fn>(h, "nvmlInit_v2", out var initFn) ||
                    !TryGetExport<NvmlShutdownFn>(h, "nvmlShutdown", out var shutdownFn) ||
                    !TryGetExport<NvmlDeviceGetHandleByIndexV2Fn>(h, "nvmlDeviceGetHandleByIndex_v2", out var getHandleFn))
                {
                    NativeLibrary.Free(h);
                    return;
                }

                if (initFn!() != 0)
                {
                    NativeLibrary.Free(h);
                    return;
                }

                if (getHandleFn!(0, out IntPtr dev) != 0 || dev == IntPtr.Zero)
                {
                    try { shutdownFn!(); } catch { }
                    NativeLibrary.Free(h);
                    return;
                }

                _dllHandle = h;
                _device = dev;
                _shutdown = shutdownFn;
                TryGetExport(h, "nvmlDeviceGetPowerUsage", out _getPower);
                TryGetExport(h, "nvmlDeviceGetTemperature", out _getTemp);
                TryGetExport(h, "nvmlDeviceGetClockInfo", out _getClock);
                TryGetExport(h, "nvmlDeviceGetUtilizationRates", out _getUtil);
                TryGetExport(h, "nvmlDeviceGetFanSpeed", out _getFan);
                _initialized = true;
            }
            catch
            {
                CleanupLocked();
            }
        }
    }

    private static bool TryGetExport<T>(IntPtr handle, string name, out T? fn) where T : Delegate
    {
        fn = null;
        if (NativeLibrary.TryGetExport(handle, name, out IntPtr proc) && proc != IntPtr.Zero)
        {
            fn = Marshal.GetDelegateForFunctionPointer<T>(proc);
            return true;
        }
        return false;
    }

    public bool TryRead(out NvmlTelemetrySample sample)
    {
        sample = default;
        lock (_lock)
        {
            if (_disposed || !_initialized || _device == IntPtr.Zero) return false;
            try
            {
                int powerW = 0, tempC = 0, gfxMhz = 0, memMhz = 0, gpuUtil = 0, memUtil = 0, fanPct = 0;
                bool anyOk = false;

                if (_getPower != null && _getPower(_device, out uint mw) == 0)
                {
                    powerW = (int)Math.Round(mw / 1000.0);
                    anyOk = true;
                }
                if (_getTemp != null && _getTemp(_device, 0, out uint t) == 0) // NVML_TEMPERATURE_GPU = 0
                {
                    tempC = (int)t;
                    anyOk = true;
                }
                if (_getClock != null)
                {
                    if (_getClock(_device, 0, out uint gc) == 0) { gfxMhz = (int)gc; anyOk = true; } // NVML_CLOCK_GRAPHICS = 0
                    if (_getClock(_device, 2, out uint mc) == 0) { memMhz = (int)mc; anyOk = true; } // NVML_CLOCK_MEM = 2
                }
                if (_getUtil != null && _getUtil(_device, out var util) == 0)
                {
                    gpuUtil = (int)Math.Clamp(util.Gpu, 0u, 100u);
                    memUtil = (int)Math.Clamp(util.Memory, 0u, 100u);
                    anyOk = true;
                }
                if (_getFan != null && _getFan(_device, out uint fp) == 0)
                {
                    fanPct = (int)Math.Clamp(fp, 0u, 100u);
                }

                if (!anyOk) return false;
                sample = new NvmlTelemetrySample
                {
                    PowerW = powerW,
                    TempC = tempC,
                    GraphicsClockMhz = gfxMhz,
                    MemClockMhz = memMhz,
                    GpuUtilPct = gpuUtil,
                    MemUtilPct = memUtil,
                    FanSpeedPct = fanPct
                };
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private void CleanupLocked()
    {
        _initialized = false;
        _device = IntPtr.Zero;
        if (_shutdown != null)
        {
            try { _shutdown(); } catch { }
            _shutdown = null;
        }
        if (_dllHandle != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_dllHandle); } catch { }
            _dllHandle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CleanupLocked();
        }
    }
}
