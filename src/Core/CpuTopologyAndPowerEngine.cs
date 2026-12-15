using System.Runtime.InteropServices;
using System.Text;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode.Core;

public sealed class CpuTopologyInfo
{
    public int TotalLogicalProcessors { get; set; }
    public bool IsHybrid { get; set; }
    public List<int> PCoreLogicalIds { get; set; } = new();
    public List<int> ECoreLogicalIds { get; set; } = new();
    public ulong PCoreMask { get; set; }
    public ulong ECoreMask { get; set; }
    public ulong FullMask { get; set; }

    public string Summary => IsHybrid
        ? $"混合架构: P 核 {PCoreLogicalIds.Count} 线程 (0x{PCoreMask:X}) + E 核 {ECoreLogicalIds.Count} 线程 (0x{ECoreMask:X})"
        : $"对称架构: {TotalLogicalProcessors} 线程 (后台隔离尾核 0x{ECoreMask:X})";
}

public sealed class CpuTopologyAndPowerEngine
{
    public CpuTopologyInfo Topology { get; }
    private Guid _fullThrottleSchemeGuid = Guid.Empty;
    private readonly PowerPlanRecovery _powerRecovery = new();
    public bool HasPendingRecovery => _powerRecovery.Pending;

    public CpuTopologyAndPowerEngine(AppConfig config)
    {
        Topology = DetectTopology();
        if (!string.IsNullOrWhiteSpace(config.CustomPowerSchemeGuid) &&
            Guid.TryParse(config.CustomPowerSchemeGuid, out Guid saved))
        {
            _fullThrottleSchemeGuid = saved;
        }
    }

    public static CpuTopologyInfo DetectTopology()
    {
        var info = new CpuTopologyInfo
        {
            TotalLogicalProcessors = Environment.ProcessorCount
        };

        try
        {
            Win32Native.GetSystemCpuSetInformation(IntPtr.Zero, 0, out uint needed, IntPtr.Zero, 0);
            if (needed > 0)
            {
                IntPtr buf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (Win32Native.GetSystemCpuSetInformation(buf, needed, out uint returned, IntPtr.Zero, 0))
                    {
                        var entries = new List<(int logicalId, byte effClass)>();
                        int offset = 0;
                        while (offset + 24 <= returned)
                        {
                            int size = Marshal.ReadInt32(buf, offset);
                            int type = Marshal.ReadInt32(buf, offset + 4);
                            if (size <= 0) break;
                            if (type == 0) // CpuSetInformation
                            {
                                byte logicalIdx = Marshal.ReadByte(buf, offset + 14);
                                byte effClass = Marshal.ReadByte(buf, offset + 18);
                                entries.Add((logicalIdx, effClass));
                            }
                            offset += size;
                        }

                        if (entries.Count > 0)
                        {
                            byte maxEff = entries.Max(e => e.effClass);
                            byte minEff = entries.Min(e => e.effClass);
                            info.IsHybrid = maxEff != minEff;

                            foreach (var e in entries.OrderBy(x => x.logicalId))
                            {
                                if (e.logicalId < 64)
                                    info.FullMask |= 1UL << e.logicalId;

                                if (info.IsHybrid)
                                {
                                    if (e.effClass == maxEff)
                                    {
                                        info.PCoreLogicalIds.Add(e.logicalId);
                                        if (e.logicalId < 64) info.PCoreMask |= 1UL << e.logicalId;
                                    }
                                    else
                                    {
                                        info.ECoreLogicalIds.Add(e.logicalId);
                                        if (e.logicalId < 64) info.ECoreMask |= 1UL << e.logicalId;
                                    }
                                }
                                else
                                {
                                    info.PCoreLogicalIds.Add(e.logicalId);
                                    if (e.logicalId < 64) info.PCoreMask |= 1UL << e.logicalId;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        catch { }

        // Fallback if non-hybrid or API failed
        if (info.FullMask == 0)
        {
            int count = Math.Min(63, Environment.ProcessorCount);
            for (int i = 0; i < count; i++)
            {
                info.FullMask |= 1UL << i;
                info.PCoreLogicalIds.Add(i);
            }
            info.PCoreMask = info.FullMask;
        }

        if (!info.IsHybrid || info.ECoreMask == 0)
        {
            // Reserve last 25% logical threads (at least 2) for background throttling on symmetric CPUs
            int count = Math.Min(63, Environment.ProcessorCount);
            int bgCount = Math.Max(2, count / 4);
            for (int i = count - bgCount; i < count; i++)
            {
                info.ECoreLogicalIds.Add(i);
                info.ECoreMask |= 1UL << i;
            }
        }

        return info;
    }

    public Guid GetActivePowerSchemeGuid()
    {
        if (Win32Native.PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) == 0 && ptr != IntPtr.Zero)
        {
            try { return Marshal.PtrToStructure<Guid>(ptr); }
            finally { Win32Native.LocalFree(ptr); }
        }
        return Guid.Empty;
    }

    public string GetPowerSchemeName(Guid guid)
    {
        if (guid == Guid.Empty) return "未知";
        uint size = 0;
        Win32Native.PowerReadFriendlyName(IntPtr.Zero, ref guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if (size == 0) return guid.ToString();
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (Win32Native.PowerReadFriendlyName(IntPtr.Zero, ref guid, IntPtr.Zero, IntPtr.Zero, buf, ref size) == 0)
            {
                return Marshal.PtrToStringUni(buf) ?? guid.ToString();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
        return guid.ToString();
    }

    public (bool ok, string message) EnsureAndActivateFullThrottlePowerPlan(AppConfig config)
    {
        try
        {
            if (_powerRecovery.Pending) return (false, "上一轮电源方案尚未恢复，暂缓再次切换。");
            Guid current = GetActivePowerSchemeGuid();
            if (current == Guid.Empty) return (false, "无法读取当前电源方案，已跳过切换以保留还原能力。");

            // Ensure dedicated FullThrottle power plan exists (or fall back to High Performance if non-admin can't duplicate)
            Guid target = _fullThrottleSchemeGuid;
            bool validTarget = target != Guid.Empty && !string.IsNullOrEmpty(GetPowerSchemeName(target)) && GetPowerSchemeName(target) != target.ToString();

            if (!validTarget)
            {
                Guid src = Win32Native.GUID_HIGH_PERFORMANCE;
                if (Win32Native.PowerDuplicateScheme(IntPtr.Zero, ref src, out IntPtr newPtr) == 0 && newPtr != IntPtr.Zero)
                {
                    try
                    {
                        target = Marshal.PtrToStructure<Guid>(newPtr);
                        _fullThrottleSchemeGuid = target;
                        config.CustomPowerSchemeGuid = target.ToString();
                        config.Save();

                        byte[] nameBytes = Encoding.Unicode.GetBytes("Game-- 满血游戏模式\0");
                        Win32Native.PowerWriteFriendlyName(IntPtr.Zero, ref target, IntPtr.Zero, IntPtr.Zero, nameBytes, (uint)nameBytes.Length);
                    }
                    finally
                    {
                        Win32Native.LocalFree(newPtr);
                    }
                }
                else
                {
                    target = Win32Native.GUID_HIGH_PERFORMANCE;
                }
            }

            if (target == current) return (true, $"当前已在所选电源方案：{GetPowerSchemeName(current)}，保持原设置。");
            // Only tune the dedicated copy. Never mutate the user's current or the built-in fallback plan.
            if (target == _fullThrottleSchemeGuid && target != Win32Native.GUID_HIGH_PERFORMANCE)
                ApplyMaxPowerKnobs(target);

            uint rc = _powerRecovery.Activate(current, target,
                selected => { Guid value = selected; return Win32Native.PowerSetActiveScheme(IntPtr.Zero, ref value); },
                GetActivePowerSchemeGuid);
            if (rc == 0)
                return (true, $"已切换至满血电源方案：{GetPowerSchemeName(target)}");

            // Only attempt a fallback once we confirmed that the failed request left the original plan active.
            if (!_powerRecovery.Pending)
            {
                Guid hp = Win32Native.GUID_HIGH_PERFORMANCE;
                if (hp == current) return (true, "当前已在高性能电源方案，保持原设置。");
                rc = _powerRecovery.Activate(current, hp,
                    selected => { Guid value = selected; return Win32Native.PowerSetActiveScheme(IntPtr.Zero, ref value); },
                    GetActivePowerSchemeGuid);
                if (rc == 0) return (true, $"已切换至高性能电源方案：{GetPowerSchemeName(hp)}");
            }
            return (false, $"电源方案切换失败 (错误码 {rc})");
        }
        catch (Exception ex)
        {
            return (false, $"电源方案异常: {ex.Message}");
        }
    }

    private static void ApplyMaxPowerKnobs(Guid scheme)
    {
        Guid subProc = Win32Native.GUID_SUB_PROCESSOR;
        Guid minState = Win32Native.GUID_PROCTHROTTLEMIN;
        Guid minState1 = Win32Native.GUID_PROCTHROTTLEMIN1;
        Guid maxState = Win32Native.GUID_PROCTHROTTLEMAX;
        Guid maxState1 = Win32Native.GUID_PROCTHROTTLEMAX1;
        Guid cpMin = Win32Native.GUID_CPMINCORES;
        Guid cpMin1 = Win32Native.GUID_CPMINCORES1;
        Guid boost = Win32Native.GUID_PERFBOOSTMODE;
        Guid epp = Win32Native.GUID_PERFEPP;
        Guid epp1 = Win32Native.GUID_PERFEPP1;
        Guid sched = Win32Native.GUID_SCHEDPOLICY;
        Guid shortSched = Win32Native.GUID_SHORTSCHEDPOLICY;
        Guid subPcie = Win32Native.GUID_SUB_PCIEXPRESS;
        Guid aspm = Win32Native.GUID_PCIEXPRESS_ASPM;
        Guid subUsb = Win32Native.GUID_SUB_USB;
        Guid usbSusp = Win32Native.GUID_USB_SELECTIVE_SUSPEND;

        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref minState, 100);
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref minState1, 100);
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref maxState, 100);
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref maxState1, 100);
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref cpMin, 100);
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref cpMin1, 100);
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref boost, 2); // Aggressive
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref epp, 0);   // Max Performance (Class 0)
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref epp1, 0);  // Max Performance (Class 1 / P-Cores)
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref sched, 2); // Prefer Performant
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref shortSched, 2);
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subPcie, ref aspm, 0);  // Off
        Win32Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subUsb, ref usbSusp, 0); // Off
    }

    public string RestoreOriginalPowerPlan()
    {
        if (!_powerRecovery.Pending) return "电源方案无需还原";
        Guid original = _powerRecovery.Original;
        bool restored = _powerRecovery.Restore(
            selected => { Guid value = selected; return Win32Native.PowerSetActiveScheme(IntPtr.Zero, ref value); },
            GetActivePowerSchemeGuid);
        return restored ? $"已确认还原原电源方案：{GetPowerSchemeName(original)}"
            : "原电源方案尚未确认恢复，已保留状态供重试。";
    }
}

// State is committed before a native change and retained until a read confirms restoration.
internal sealed class PowerPlanRecovery
{
    internal Guid Original { get; private set; }
    internal bool Pending { get; private set; }

    internal uint Activate(Guid current, Guid target, Func<Guid, uint> set, Func<Guid> read)
    {
        if (Pending || current == Guid.Empty || target == Guid.Empty) return 87;
        Original = Guid.Empty;
        if (current == target) return 0;
        Original = current;
        Pending = true;
        uint result = set(target);
        if (result != 0 && read() == Original) { Pending = false; Original = Guid.Empty; }
        return result;
    }

    internal bool Restore(Func<Guid, uint> set, Func<Guid> read)
    {
        if (!Pending) return true;
        if (Original == Guid.Empty) return false;
        try
        {
            if (read() != Original && set(Original) != 0) return false;
            if (read() != Original) return false;
            Pending = false;
            Original = Guid.Empty;
            return true;
        }
        catch { return false; }
    }
}
