using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FullThrottleGameMode.Core;

public sealed class TelemetryAndHealthEngine : IDisposable
{
    // --- AMD ADL2 P/Invoke ---
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr AdlMainMallocCallback(int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct ADLSingleSensorData
    {
        public int Supported;
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ADLPMLogDataOutput
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public ADLSingleSensorData[] Sensors;
    }

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Main_Control_Create(AdlMainMallocCallback callback, int enumConnectedAdapters, out IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Main_Control_Destroy(IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, ref ADLPMLogDataOutput output);

    private const int SparklineCapacity = 40;
    private const int AdlFailureThreshold = 3;
    private static readonly TimeSpan AdlReconnectCooldown = TimeSpan.FromSeconds(15);

    private readonly object _adlLock = new();
    private IntPtr _adlContext = IntPtr.Zero;
    private readonly AdlMainMallocCallback _mallocDelegate;
    private readonly List<IntPtr> _adlAllocs = new();
    private bool _adlInitialized;
    private volatile bool _disposed;
    private int _adlConsecutiveFailures;
    private DateTime _adlNextRetryUtc = DateTime.MinValue;
    private readonly NvidiaNvmlProbe _nvmlProbe = new();

    private PerformanceCounter? _cpuTimeCounter;
    private PerformanceCounter? _cpuPerfCounter;
    private readonly List<PerformanceCounter> _pCorePerfCounters = new();
    private readonly List<PerformanceCounter> _gpu3DFallbackCounters = new();
    private readonly double _cpuBaseMhz;
    private readonly string _cpuName;
    private readonly string _gpuName;
    private readonly DateTime _monitorStartTime;
    private DateTime _lastSlowPoll = DateTime.MinValue;
    private DateTime _lastVramPoll = DateTime.MinValue;
    private int _cachedWheaCount;
    private string _cachedAmdOc = "硬件监控与显存调度已就绪";
    private bool _cachedAmdOcReset;
    private double _cachedGpu3DPct;
    private double _cachedVramUsedMb;
    private double _cachedVramTotalMb;
    private string _cachedVramTopHog = string.Empty;
    private VramUsageSnapshot? _cachedVramBreakdown;
    private readonly Queue<(DateTime ts, int w)> _recentPowerWindow = new();

    private readonly object _historyLock = new();
    private readonly Queue<double> _cpuHistory = new(SparklineCapacity);
    private readonly Queue<double> _gpuPowerHistory = new(SparklineCapacity);
    private readonly Queue<double> _vramGbHistory = new(SparklineCapacity);

    // For top background process sampling
    private Dictionary<int, (string name, TimeSpan cpu)> _prevProcCpu = new();
    private DateTime _prevProcTime = DateTime.MinValue;
    private string _cachedTopHog = "后台负载平稳（无偷核进程）";
    private bool _cachedHasHog;

    public TelemetryAndHealthEngine(CpuTopologyInfo topology)
    {
        _monitorStartTime = DateTime.Now;
        _mallocDelegate = AdlMalloc;

        (_cpuName, _cpuBaseMhz) = ReadCpuStaticInfo();
        _gpuName = ReadGpuName();
        if (AppMetadata.SupportsAmdAdl)
            InitAdl2();
        InitPerfCounters(topology);
    }

    private IntPtr AdlMalloc(int size)
    {
        if (size <= 0) return IntPtr.Zero;
        IntPtr p = Marshal.AllocHGlobal(size);
        lock (_adlAllocs) { _adlAllocs.Add(p); }
        return p;
    }

    private static (string name, double baseMhz) ReadCpuStaticInfo()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string raw = (k?.GetValue("ProcessorNameString") as string ?? "Intel/AMD CPU").Trim();
            string clean = raw.Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
                              .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
                              .Replace("CPU", "", StringComparison.OrdinalIgnoreCase);
            while (clean.Contains("  ")) clean = clean.Replace("  ", " ");
            int mhz = Convert.ToInt32(k?.GetValue("~MHz") ?? 3700);
            return (clean.Trim(), mhz > 500 ? mhz : 3700);
        }
        catch { return ("CPU", 3700); }
    }

    private static string ReadGpuName()
    {
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
            {
                string? bestRadeonOrNvidia = null;
                string? fallback = null;
                foreach (string sub in cls.GetSubKeyNames())
                {
                    if (!sub.StartsWith("0")) continue;
                    using var sk = cls.OpenSubKey(sub);
                    string? desc = sk?.GetValue("DriverDesc") as string;
                    if (string.IsNullOrWhiteSpace(desc) ||
                        desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Basic", StringComparison.OrdinalIgnoreCase))
                        continue;

                    fallback ??= desc.Trim();
                    if (sk?.GetValue("PP_CNEscapeInput") != null ||
                        desc.Contains("RX ", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("RTX ", StringComparison.OrdinalIgnoreCase))
                    {
                        bestRadeonOrNvidia = desc.Trim();
                    }
                }
                if (!string.IsNullOrEmpty(bestRadeonOrNvidia)) return bestRadeonOrNvidia;
                if (!string.IsNullOrEmpty(fallback)) return fallback;
            }
        }
        catch { }
        return "独立显卡";
    }

    private void InitAdl2()
    {
        lock (_adlLock)
        {
            InitAdl2Locked();
        }
    }

    private void InitAdl2Locked()
    {
        if (_disposed || _adlInitialized) return;
        try
        {
            if (ADL2_Main_Control_Create(_mallocDelegate, 1, out IntPtr ctx) == 0 && ctx != IntPtr.Zero)
            {
                _adlContext = ctx;
                _adlInitialized = true;
                _adlConsecutiveFailures = 0;
            }
        }
        catch
        {
            _adlContext = IntPtr.Zero;
            _adlInitialized = false;
        }
    }

    private void DestroyAdl2Locked()
    {
        IntPtr ctx = _adlContext;
        _adlContext = IntPtr.Zero;
        _adlInitialized = false;
        if (ctx != IntPtr.Zero)
        {
            try { ADL2_Main_Control_Destroy(ctx); } catch { }
        }
        lock (_adlAllocs)
        {
            foreach (var ptr in _adlAllocs)
            {
                if (ptr != IntPtr.Zero)
                {
                    try { Marshal.FreeHGlobal(ptr); } catch { }
                }
            }
            _adlAllocs.Clear();
        }
    }

    private void InitPerfCounters(CpuTopologyInfo topology)
    {
        try
        {
            _cpuTimeCounter = new PerformanceCounter("Processor Information", "% Processor Time", "_Total", true);
            _cpuPerfCounter = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
            _cpuTimeCounter.NextValue();
            _cpuPerfCounter.NextValue();

            // Sample physical P-cores (even logical indices in PCoreLogicalIds) to report TRUE P-Core boost clocks
            var pIds = topology.PCoreLogicalIds.Where((_, idx) => idx % 2 == 0).Take(8).ToList();
            if (pIds.Count == 0) pIds.Add(0);
            foreach (int id in pIds)
            {
                try
                {
                    var pc = new PerformanceCounter("Processor Information", "% Processor Performance", $"0,{id}", true);
                    pc.NextValue();
                    _pCorePerfCounters.Add(pc);
                }
                catch { }
            }
        }
        catch { }
    }

    public TelemetrySnapshot Capture(
        TimerAndMemoryEngine timerMem,
        CpuTopologyAndPowerEngine power,
        GpuVramPriorityEngine? gpuVram = null,
        int activeGamePid = 0,
        IReadOnlyCollection<GameEntry>? configuredGames = null,
        int isolatedCpuCount = 0,
        AmdAdlxGpuTuningEngine? gpuTuning = null,
        AppConfig? config = null)
    {
        var snap = new TelemetrySnapshot
        {
            Timestamp = DateTime.Now,
            CpuName = _cpuName,
            CpuBaseClockMhz = _cpuBaseMhz,
            GpuName = _gpuName,
            ActivePowerPlanName = power.GetPowerSchemeName(power.GetActivePowerSchemeGuid())
        };

        // 1. CPU Load & TRUE P-Core Clock (never dilute P-core clock with idle E-cores)
        try
        {
            if (_cpuTimeCounter != null) snap.CpuTotalLoadPct = Math.Clamp(_cpuTimeCounter.NextValue(), 0, 100);
            if (_cpuPerfCounter != null)
            {
                double perfPct = _cpuPerfCounter.NextValue();
                snap.CpuAvgClockMhz = _cpuBaseMhz * perfPct / 100.0;
            }
            if (_pCorePerfCounters.Count > 0)
            {
                double maxPCoreMhz = 0;
                double sumPCoreMhz = 0;
                int cnt = 0;
                foreach (var pc in _pCorePerfCounters)
                {
                    double mhz = _cpuBaseMhz * pc.NextValue() / 100.0;
                    if (mhz > 500)
                    {
                        sumPCoreMhz += mhz;
                        if (mhz > maxPCoreMhz) maxPCoreMhz = mhz;
                        cnt++;
                    }
                }
                if (cnt > 0)
                {
                    snap.CpuPeakPCoreMhz = maxPCoreMhz;
                    snap.CpuAvgClockMhz = sumPCoreMhz / cnt;
                }
            }
            else
            {
                snap.CpuPeakPCoreMhz = snap.CpuAvgClockMhz;
            }
        }
        catch { }

        // 2. AMD ADL2 Live GPU Sensors (serialized with Dispose + auto-reconnect cooldown after driver reset/sleep)
        if (AppMetadata.SupportsAmdAdl && !_disposed)
        {
            lock (_adlLock)
            {
                if (!_disposed && !_adlInitialized && DateTime.UtcNow >= _adlNextRetryUtc && _adlNextRetryUtc != DateTime.MinValue)
                {
                    InitAdl2Locked();
                    if (!_adlInitialized)
                        _adlNextRetryUtc = DateTime.UtcNow + AdlReconnectCooldown;
                }

                if (!_disposed && _adlInitialized && _adlContext != IntPtr.Zero)
                {
                    try
                    {
                        var outData = new ADLPMLogDataOutput
                        {
                            Size = Marshal.SizeOf<ADLPMLogDataOutput>(),
                            Sensors = new ADLSingleSensorData[256]
                        };
                        int hr = ADL2_New_QueryPMLogData_Get(_adlContext, 0, ref outData);
                        if (hr == 0 && outData.Sensors != null && outData.Sensors.Length >= 74)
                        {
                            _adlConsecutiveFailures = 0;
                            var s = outData.Sensors;
                            snap.IsAmdAdlActive = true;
                            if (s[1].Supported != 0) snap.GpuClockMhz = s[1].Value;
                            if (s[2].Supported != 0) snap.GpuMemClockMhz = s[2].Value;
                            if (s[8].Supported != 0) snap.GpuEdgeTempC = s[8].Value;
                            if (s[9].Supported != 0) snap.GpuMemTempC = s[9].Value;
                            if (s[14].Supported != 0) snap.GpuFanRpm = s[14].Value;
                            if (s[19].Supported != 0) snap.GpuActivityPct = s[19].Value;
                            if (s[20].Supported != 0) snap.GpuMemActivityPct = s[20].Value;
                            if (s[21].Supported != 0) snap.GpuVoltageMv = s[21].Value;
                            if (s[27].Supported != 0) snap.GpuHotspotTempC = s[27].Value;

                            // RDNA 4 (RX 9070 XT) exposes live Board Power on Sensor 73; fallback 30 / 23 on older GPUs
                            if (s[73].Supported != 0 && s[73].Value > 0) snap.GpuPowerW = s[73].Value;
                            else if (s[30].Supported != 0 && s[30].Value > 0) snap.GpuPowerW = s[30].Value;
                            else if (s[23].Supported != 0 && s[23].Value > 0) snap.GpuPowerW = s[23].Value;

                            var nowTs = DateTime.Now;
                            _recentPowerWindow.Enqueue((nowTs, snap.GpuPowerW));
                            while (_recentPowerWindow.Count > 0 && (nowTs - _recentPowerWindow.Peek().ts).TotalSeconds > 30)
                                _recentPowerWindow.Dequeue();
                            snap.GpuPeakPowerW = _recentPowerWindow.Count > 0 ? _recentPowerWindow.Max(x => x.w) : snap.GpuPowerW;
                        }
                        else
                        {
                            _adlConsecutiveFailures++;
                            if (_adlConsecutiveFailures >= AdlFailureThreshold)
                            {
                                DestroyAdl2Locked();
                                _adlNextRetryUtc = DateTime.UtcNow + AdlReconnectCooldown;
                            }
                        }
                    }
                    catch
                    {
                        DestroyAdl2Locked();
                        _adlNextRetryUtc = DateTime.UtcNow + AdlReconnectCooldown;
                    }
                }
            }
        }

        // 2b. NVIDIA GeForce NVML Live GPU Sensors (RTX / GTX live wattage, core/VRAM clocks, temp & utilization)
        if (AppMetadata.SupportsNvidiaNvml && !_disposed && !snap.IsAmdAdlActive && _nvmlProbe.TryRead(out var nv))
        {
            snap.IsAmdAdlActive = true;
            snap.GpuPowerW = nv.PowerW;
            snap.GpuClockMhz = nv.GraphicsClockMhz;
            snap.GpuMemClockMhz = nv.MemClockMhz;
            snap.GpuEdgeTempC = nv.TempC;
            snap.GpuHotspotTempC = 0;
            snap.GpuActivityPct = nv.GpuUtilPct;
            snap.GpuMemActivityPct = nv.MemUtilPct;
            snap.GpuVoltageMv = 0;

            var nowTs = DateTime.Now;
            _recentPowerWindow.Enqueue((nowTs, snap.GpuPowerW));
            while (_recentPowerWindow.Count > 0 && (nowTs - _recentPowerWindow.Peek().ts).TotalSeconds > 30)
                _recentPowerWindow.Dequeue();
            snap.GpuPeakPowerW = _recentPowerWindow.Count > 0 ? _recentPowerWindow.Max(x => x.w) : snap.GpuPowerW;
        }

        // 3. Memory & Timer
        var mem = timerMem.QueryMemoryStats();
        snap.RamTotalGb = mem.totalGb;
        snap.RamUsedGb = mem.usedGb;
        snap.RamFreeGb = mem.freeGb;
        snap.RamStandbyGb = mem.standbyGb;
        snap.StandbyExactAvailable = mem.exactStandby;

        var tr = timerMem.QueryTimerResolution();
        snap.TimerResolutionMs = tr.currentMs;
        snap.TimerMaxPrecisionMs = tr.maxMs;

        // 4. Slow polls (every 5 seconds): WHEA, AMD OC status, Top background CPU hog
        if ((DateTime.Now - _lastSlowPoll).TotalSeconds >= 5)
        {
            _lastSlowPoll = DateTime.Now;
            PollWheaRuntimeErrors();
            PollAmdOcStatus(gpuTuning, config);
            PollTopBackgroundHog(activeGamePid, configuredGames);
            PollGpu3DTotalFallback();
        }

        // Live VRAM breakdown refreshes every 2s during active game (keeps RTSS 14.0/15.0G OSD responsive) and every 5s on desktop
        double vramIntervalSec = activeGamePid > 0 ? 2.0 : 5.0;
        if (gpuVram != null && (DateTime.Now - _lastVramPoll).TotalSeconds >= vramIntervalSec)
        {
            _lastVramPoll = DateTime.Now;
            var vs = gpuVram.QueryLiveVramUsage(activeGamePid);
            _cachedVramBreakdown = vs;
            _cachedVramUsedMb = vs.IsFresh() ? vs.TotalDedicatedMb : 0;
            _cachedVramTotalMb = vs.TotalAdapterMb;
            var topBg = vs.TopConsumers.FirstOrDefault(c => c.Pid != activeGamePid);
            _cachedVramTopHog = !vs.IsFresh() ? vs.MeasurementStatus :
                topBg != null ? $"{topBg.ProcessName} ({topBg.DedicatedMb:F0} MB)" : "当前未采到后台显存分项";
        }

        snap.WheaRuntimeErrorCount = _cachedWheaCount;
        snap.AmdOcSummary = _cachedAmdOc;
        snap.AmdOcResetWarning = _cachedAmdOcReset;
        snap.TopBackgroundHog = _cachedTopHog;
        snap.HasActiveBackgroundHog = _cachedHasHog;
        snap.WuWaHealthHint = "零 DLL 注入 · 反作弊双白名单 · 异常崩溃自动恢复保护";
        snap.GpuWin3DUtilPct = _cachedGpu3DPct;
        snap.GpuVramUsedMb = _cachedVramBreakdown?.IsFresh() == true ? _cachedVramUsedMb : 0;
        snap.GpuVramTotalMb = gpuVram?.TotalAdapterVramMb ?? _cachedVramTotalMb;
        snap.GpuVramTopHog = _cachedVramTopHog;
        snap.LiveVramBreakdown = _cachedVramBreakdown;
        snap.LastVramReclaimedMb = gpuVram?.LastVramReclaimedMb ?? 0;
        snap.GameGpuPriorityLabel = gpuVram?.ActiveGamePriorityLabel ?? string.Empty;
        snap.FrozenAppCount = gpuVram?.FrozenProcessCount ?? 0;
        snap.DemotedGpuCount = gpuVram?.DemotedBackgroundGpuCount ?? 0;
        snap.IsolatedCpuCount = isolatedCpuCount;

        // 5. Update rolling 40-point hardware sparklines
        lock (_historyLock)
        {
            PushSample(_cpuHistory, snap.CpuTotalLoadPct);
            PushSample(_gpuPowerHistory, snap.IsAmdAdlActive ? snap.GpuPowerW : snap.GpuWin3DUtilPct);
            if (_cachedVramBreakdown?.IsFresh() == true)
                PushSample(_vramGbHistory, snap.GpuVramUsedMb / 1024.0);

            snap.CpuLoadHistory = _cpuHistory.ToArray();
            snap.GpuPowerHistory = _gpuPowerHistory.ToArray();
            snap.VramUsedGbHistory = _vramGbHistory.ToArray();
        }

        return snap;
    }

    private static void PushSample(Queue<double> q, double val)
    {
        if (q.Count >= SparklineCapacity) q.Dequeue();
        q.Enqueue(val);
    }

    private void PollWheaRuntimeErrors()
    {
        try
        {
            string query = "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and TimeCreated[timediff(@SystemTime) <= 1800000]]]";
            var q = new EventLogQuery("System", PathType.LogName, query);
            int count = 0;
            using var reader = new EventLogReader(q);
            EventRecord? rec;
            while ((rec = reader.ReadEvent()) != null)
            {
                using (rec)
                {
                    if (rec.TimeCreated.HasValue && rec.TimeCreated.Value >= _monitorStartTime.AddSeconds(-5))
                        count++;
                }
            }
            _cachedWheaCount = count;
        }
        catch { }
    }

    /// <summary>
    /// v2.3: Reads live AMD ADLX tuning state first (accurate on RDNA 4 and instant after auto-OC / factory reset);
    /// falls back to registry PP_CNEscapeInput only if ADLX is unavailable.
    /// </summary>
    private void PollAmdOcStatus(AmdAdlxGpuTuningEngine? gpuTuning, AppConfig? config)
    {
        try
        {
            if (!AppMetadata.SupportsAmdAdlx)
            {
                _cachedAmdOc = _nvmlProbe.IsAvailable
                    ? "NVIDIA 专版 · NVML 实时功耗监控在线 · 显存优先调度就绪"
                    : "NVIDIA 专版 · 显存清场与优先级调度就绪";
                _cachedAmdOcReset = false;
                return;
            }

            var adlxSnap = gpuTuning?.GetSnapshot();
            if (adlxSnap != null && adlxSnap.Available)
            {
                if (config?.GpuOcProfile != null && config.GpuOcProfile.MatchesSnapshot(adlxSnap))
                {
                    _cachedAmdOc = $"游戏超频档在线：{config.GpuOcProfile.FormatCompactOverview()}";
                }
                else if (config?.UseCustomDesktopGpuProfile == true && config.GpuDesktopProfile != null && config.GpuDesktopProfile.MatchesSnapshot(adlxSnap))
                {
                    _cachedAmdOc = $"日常静音档在线：{config.GpuDesktopProfile.FormatCompactOverview()}";
                }
                else if (adlxSnap.IsAtFactory)
                {
                    if (config?.AutoGpuOverclockOnGameStart == true && config.GpuOcProfile != null)
                    {
                        var p = config.GpuOcProfile;
                        string cs = p.GfxMaxFreqOffsetMhz >= 0 ? "+" : "";
                        string ps = p.PowerLimitPct >= 0 ? "+" : "";
                        _cachedAmdOc = $"出厂默频 · 进游戏切超频 ({cs}{p.GfxMaxFreqOffsetMhz}MHz / {p.GfxVoltageOffsetMv}mV / {ps}{p.PowerLimitPct}%)";
                    }
                    else
                    {
                        _cachedAmdOc = $"当前出厂默频 · 显存 {adlxSnap.VramMaxFreqMhz} MHz · 功耗 0%";
                    }
                }
                else
                {
                    string cs = adlxSnap.GfxMaxFreqOffsetMhz >= 0 ? "+" : "";
                    string ps = adlxSnap.PowerLimitPct >= 0 ? "+" : "";
                    _cachedAmdOc = $"当前调优: 核心{cs}{adlxSnap.GfxMaxFreqOffsetMhz}MHz · {adlxSnap.GfxVoltageOffsetMv}mV · 显存{adlxSnap.VramMaxFreqMhz} · 功耗{ps}{adlxSnap.PowerLimitPct}%";
                }
                _cachedAmdOcReset = false;
                return;
            }

            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls == null) return;

            bool sawAnyRadeon = false;
            byte[]? activeOcBytes = null;

            foreach (string sub in cls.GetSubKeyNames().OrderByDescending(s => s))
            {
                if (!sub.StartsWith("0")) continue;
                using var sk = cls.OpenSubKey(sub);
                string? desc = sk?.GetValue("DriverDesc") as string;
                if (desc != null && desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                {
                    sawAnyRadeon = true;
                    if (sk?.GetValue("PP_CNEscapeInput") is byte[] bytes && bytes.Length >= 776)
                    {
                        activeOcBytes = bytes;
                        break;
                    }
                }
            }

            if (activeOcBytes != null)
            {
                int coreOff = BitConverter.ToInt32(activeOcBytes, 28);
                int memClk = BitConverter.ToInt32(activeOcBytes, 188);
                int pl = BitConverter.ToInt32(activeOcBytes, 208);
                int volt = BitConverter.ToInt32(activeOcBytes, 768);
                _cachedAmdOc = $"硬件调优在线: 核心{(coreOff >= 0 ? "+" : "")}{coreOff}MHz · 显存{memClk}MHz · 功耗{(pl >= 0 ? "+" : "")}{pl}% · 电压{volt}mV";
                _cachedAmdOcReset = false;
            }
            else if (sawAnyRadeon)
            {
                _cachedAmdOc = "默认出厂频率（若曾降压超频请检查驱动是否重置）";
                _cachedAmdOcReset = true;
            }
            else if (_nvmlProbe.IsAvailable)
            {
                _cachedAmdOc = "NVIDIA NVML 实时功耗监控在线 · 显存优先调度已就绪";
                _cachedAmdOcReset = false;
            }
            else
            {
                _cachedAmdOc = "显卡监控与显存优先调度已就绪";
                _cachedAmdOcReset = false;
            }
        }
        catch { }
    }

    /// <summary>
    /// v2.1 Fix: Excludes both activeGamePid and all configured enabled game process names so an active game is NEVER labeled as a background hog.
    /// </summary>
    private void PollTopBackgroundHog(int activeGamePid, IReadOnlyCollection<GameEntry>? configuredGames)
    {
        try
        {
            var excludedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Game--", "FullThrottleGameMode", "Idle", "System"
            };
            if (configuredGames != null)
            {
                foreach (var g in configuredGames)
                {
                    if (!string.IsNullOrWhiteSpace(g.ProcessName))
                        excludedNames.Add(g.ProcessName);
                }
            }

            var now = DateTime.Now;
            var cur = new Dictionary<int, (string name, TimeSpan cpu)>();
            var deltas = new List<(string name, double cores)>();
            double dt = (now - _prevProcTime).TotalSeconds;

            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id <= 4) continue;
                    var t = p.TotalProcessorTime;
                    string pName = p.ProcessName;
                    cur[p.Id] = (pName, t);
                    if (p.Id == activeGamePid || excludedNames.Contains(pName)) continue;

                    if (_prevProcTime != DateTime.MinValue && dt > 0.5 && _prevProcCpu.TryGetValue(p.Id, out var prev))
                    {
                        double dSec = (t - prev.cpu).TotalSeconds;
                        if (dSec > 0)
                        {
                            double cores = dSec / dt;
                            if (cores >= 0.45)
                            {
                                deltas.Add((pName, cores));
                            }
                        }
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }

            _prevProcCpu = cur;
            _prevProcTime = now;

            if (deltas.Count > 0)
            {
                var top = deltas.OrderByDescending(x => x.cores).First();
                _cachedTopHog = $"后台高占用：{top.name}.exe ({top.cores:F2} 核)";
                _cachedHasHog = true;
            }
            else
            {
                _cachedTopHog = "后台负载平稳（无偷核进程）";
                _cachedHasHog = false;
            }
        }
        catch { }
    }

    /// <summary>
    /// v2.1 Fix: Immediately skips PDH GPU Engine enumeration when native AMD ADL2 is active (zero 300-instance PDH GC churn!).
    /// </summary>
    private void PollGpu3DTotalFallback()
    {
        if (_adlInitialized) return;

        try
        {
            if (_gpu3DFallbackCounters.Count == 0)
            {
                var cat = new PerformanceCounterCategory("GPU Engine");
                var names = cat.GetInstanceNames()
                    .Where(n => n.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase))
                    .Take(12)
                    .ToArray();
                foreach (var n in names)
                {
                    try
                    {
                        var pc = new PerformanceCounter("GPU Engine", "Utilization Percentage", n, true);
                        pc.NextValue();
                        _gpu3DFallbackCounters.Add(pc);
                    }
                    catch { }
                }
                return;
            }

            double sum = 0;
            foreach (var pc in _gpu3DFallbackCounters.ToList())
            {
                try { sum += pc.NextValue(); }
                catch
                {
                    pc.Dispose();
                    _gpu3DFallbackCounters.Remove(pc);
                }
            }
            _cachedGpu3DPct = Math.Clamp(sum, 0, 100);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cpuTimeCounter?.Dispose(); } catch { }
        try { _cpuPerfCounter?.Dispose(); } catch { }
        foreach (var pc in _pCorePerfCounters) { try { pc.Dispose(); } catch { } }
        _pCorePerfCounters.Clear();
        foreach (var pc in _gpu3DFallbackCounters) { try { pc.Dispose(); } catch { } }
        _gpu3DFallbackCounters.Clear();
        lock (_adlLock)
        {
            DestroyAdl2Locked();
        }
        try { _nvmlProbe.Dispose(); } catch { }
    }
}
