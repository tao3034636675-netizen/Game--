using System.Runtime.InteropServices;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode.Core;

public sealed class TimerAndMemoryEngine : IDisposable
{
    private bool _timerLocked;
    private uint _lockedDesiredRes;
    private readonly Func<uint, bool, (int status, uint actual)> _setTimer;
    private readonly Func<(int status, uint min, uint max, uint current)> _queryTimer;
    private DateTime _lastPurgeTime = DateTime.MinValue;
    public int TotalStandbyPurgeCount { get; private set; }
    public double TotalFreedStandbyGb { get; private set; }
    public bool HasPendingRecovery => _timerLocked;

    public TimerAndMemoryEngine() : this(
        (desired, acquire) => { int status = Win32Native.NtSetTimerResolution(desired, acquire, out uint actual); return (status, actual); },
        () => { int status = Win32Native.NtQueryTimerResolution(out uint min, out uint max, out uint current); return (status, min, max, current); }) { }

    internal TimerAndMemoryEngine(Func<uint, bool, (int status, uint actual)> setTimer,
        Func<(int status, uint min, uint max, uint current)> queryTimer)
    {
        _setTimer = setTimer;
        _queryTimer = queryTimer;
    }

    public (double minMs, double maxMs, double currentMs) QueryTimerResolution()
    {
        var result = _queryTimer();
        if (result.status == 0)
        {
            return (result.min / 10000.0, result.max / 10000.0, result.current / 10000.0);
        }
        return (15.625, 0.5, 15.625);
    }

    public (bool ok, string message) LockHighPrecisionTimer()
    {
        if (_timerLocked) return (true, "高精度计时器已锁定");

        var query = _queryTimer();
        uint maxRes = query.status == 0 ? query.max : 5000;

        // Prefer 0.5ms (5000 * 100ns) or hardware max precision
        uint desired = Math.Max(maxRes, 5000u);
        var (status, actual) = _setTimer(desired, true);
        if (status == 0)
        {
            _timerLocked = true;
            _lockedDesiredRes = desired;
            return (true, $"系统时钟精度已申请至 {actual / 10000.0:F3} ms");
        }
        return (false, $"时钟精度锁定失败 (NTSTATUS 0x{status:X8})");
    }

    public string ReleaseHighPrecisionTimer()
    {
        if (!_timerLocked) return "计时器未锁定";
        var (status, actual) = _setTimer(_lockedDesiredRes, false);
        // 0xC0000245 = STATUS_TIMER_RESOLUTION_NOT_SET (already cleared by kernel for this process)
        if (status != 0 && status != unchecked((int)0xC0000245))
            return $"高精度时钟释放失败 (NTSTATUS 0x{status:X8})，保留状态供重试";
        _timerLocked = false;
        _lockedDesiredRes = 0;
        if (status != 0)
        {
            var q = _queryTimer();
            actual = q.status == 0 ? q.current : 10000u;
        }
        return $"已释放高精度时钟锁（当前 {actual / 10000.0:F3} ms）";
    }

    public (double totalGb, double usedGb, double freeGb, double standbyGb, bool exactStandby) QueryMemoryStats()
    {
        var ms = new Win32Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Win32Native.MEMORYSTATUSEX>() };
        if (!Win32Native.GlobalMemoryStatusEx(ref ms))
            return (0, 0, 0, 0, false);

        double totalGb = ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
        double availGb = ms.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
        double usedGb = Math.Max(0, totalGb - availGb);

        // Try exact kernel Standby List query via NtQuerySystemInformation(80)
        Win32Native.TryEnablePrivilege(Win32Native.SE_PROFILE_SINGLE_PROCESS_NAME);
        int structSize = Marshal.SizeOf<Win32Native.SYSTEM_MEMORY_LIST_INFORMATION>();
        IntPtr ptr = Marshal.AllocHGlobal(structSize);
        try
        {
            int status = Win32Native.NtQuerySystemInformation(Win32Native.SystemMemoryListInformation, ptr, structSize, out _);
            if (status == 0)
            {
                var info = Marshal.PtrToStructure<Win32Native.SYSTEM_MEMORY_LIST_INFORMATION>(ptr);
                ulong pageSize = (ulong)Environment.SystemPageSize; // 4096
                ulong freePages = info.FreePageCount.ToUInt64() + info.ZeroPageCount.ToUInt64();
                ulong standbyPages = 0;
                if (info.PageCountByPriority != null)
                {
                    foreach (var p in info.PageCountByPriority)
                        standbyPages += p.ToUInt64();
                }

                double freeGb = (freePages * pageSize) / (1024.0 * 1024.0 * 1024.0);
                double standbyGb = (standbyPages * pageSize) / (1024.0 * 1024.0 * 1024.0);
                return (totalGb, usedGb, freeGb, standbyGb, true);
            }
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }

        // Standard user fallback: report AvailPhys as free
        return (totalGb, usedGb, availGb, 0, false);
    }

    public (bool ok, double freedGb, string message) PurgeStandbyList(bool ignoreCooldown = false)
    {
        // Enforce 300s (5-min) cooldown on auto-purge so we NEVER thrash active game texture/shader cache!
        if (!ignoreCooldown && (DateTime.Now - _lastPurgeTime).TotalSeconds < 300)
            return (false, 0, "冷却中（5分钟保护，防止反复清理导致游戏贴图重读卡顿）");

        var before = QueryMemoryStats();
        bool privOk = Win32Native.TryEnablePrivilege(Win32Native.SE_PROFILE_SINGLE_PROCESS_NAME);
        if (!privOk)
        {
            return (false, 0, "需要管理员权限才能调用内核清理 Standby List（请点击顶部「以管理员运行」）");
        }

        IntPtr cmdPtr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(cmdPtr, Win32Native.MemoryPurgeStandbyList);
            int status = Win32Native.NtSetSystemInformation(Win32Native.SystemMemoryListInformation, cmdPtr, sizeof(int));
            if (status == 0)
            {
                _lastPurgeTime = DateTime.Now;
                TotalStandbyPurgeCount++;
                var after = QueryMemoryStats();
                double freed = before.exactStandby ? Math.Max(0, before.standbyGb - after.standbyGb) : 0;
                TotalFreedStandbyGb += freed;
                return (true, freed, freed > 0.05
                    ? $"已清理 Standby 备用缓存，释放 {freed:F2} GB 物理内存（空闲升至 {after.freeGb:F2} GB）"
                    : $"已执行 Standby 备用列表清理（当前空闲 {after.freeGb:F2} GB）");
            }
            return (false, 0, $"Standby 清理返回 NTSTATUS 0x{status:X8}（需管理员权限）");
        }
        finally
        {
            Marshal.FreeHGlobal(cmdPtr);
        }
    }

    public (bool triggered, string? message) CheckAndAutoPurgeIfNeeded(int standbyThresholdMb, int freeThresholdMb)
    {
        var mem = QueryMemoryStats();
        if (!mem.exactStandby) return (false, null);

        double standbyMb = mem.standbyGb * 1024.0;
        double freeMb = mem.freeGb * 1024.0;

        if (standbyMb >= standbyThresholdMb && freeMb <= freeThresholdMb)
        {
            var res = PurgeStandbyList(ignoreCooldown: false);
            return (res.ok, res.ok ? $"[自动触发] {res.message}" : null);
        }
        return (false, null);
    }

    public void Dispose()
    {
        ReleaseHighPrecisionTimer();
    }
}
