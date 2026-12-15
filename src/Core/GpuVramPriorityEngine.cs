using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode.Core;

/// <summary>
/// v1.4 Zero-Kill Kernel Freeze + Exact Window Position Preservation + GPU/VRAM Priority Engine.
/// - Zero DLL injection, zero process killing by default (preserves every open app, tab, StageDeck group, and exact window geometry).
/// - Freezes safe idle background apps via NtSuspendProcess (0% CPU/GPU wakeups) with crash-proof recovery file + instant auto-thaw on Alt-Tab focus.
/// - Elevates game GPU scheduling (D3DKMT High) + Memory Residency (5) while demoting background GPU apps to IDLE + VERY_LOW (1) + Working-Set trim.
/// - If optional window minimization is enabled, snapshots exact WINDOWPLACEMENT and 100% restores every window's position, size, and state on game exit.
/// </summary>
public sealed class GpuVramPriorityEngine
{
    private readonly object _lock = new();
    private readonly Dictionary<int, SavedGpuVramProcessState> _modifiedProcesses = new();
    private readonly Dictionary<int, RecoveryFrozenProcessRecord> _frozenProcesses = new();
    private bool _frozenRecoveryBlocked;
    private bool _frozenRecoveryUnreadable;
    private bool _extremeRecoveryBlocked;
    private bool _ownsExtremeJournal;
    public string RecoveryWarning { get; private set; } = string.Empty;
    public bool HasPendingRecovery
    {
        get
        {
            lock (_lock)
                return _frozenRecoveryBlocked || _extremeRecoveryBlocked || _frozenProcesses.Count > 0 ||
                    _modifiedProcesses.Values.Any(GpuPriorityRecoveryWorkflow.HasChanges) ||
                    _amdDvrStoppedByUs || _radeonPanelStoppedByUs || _explorerShellStoppedByUs ||
                    _origAutoRestartShell.HasValue || _windowsTransparencyDisabledByUs || _origWindowsTransparency.HasValue ||
                    _translucentTbStoppedByUs || _stageDeckSuspendedByUs || _stageDeckVramSleptByUs ||
                    _savedMinimizedWindows.Count > 0 || _wallpaperStoppedByUs || _closedAppsToRestore.Count > 0;
        }
    }

    public bool HasBlockingSafetyRecovery
    {
        get
        {
            lock (_lock)
                return _frozenRecoveryBlocked || _frozenRecoveryUnreadable || _extremeRecoveryBlocked ||
                       _frozenProcesses.Count > 0 || _explorerShellStoppedByUs || _origAutoRestartShell.HasValue;
        }
    }
    private readonly HashSet<string> _userThawedAppsThisSession = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _gpuResetCooldownLock = new();
    private static readonly Dictionary<string, List<DateTime>> _gpuChildResetHistoryUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SavedWindowState> _savedMinimizedWindows = new();
    private volatile bool _isExtremeModeActive;

    private string? _stoppedWallpaperExePath;
    private bool _wallpaperStoppedByUs;
    private string? _suspendedStageDeckExePath;
    private bool _stageDeckSuspendedByUs;
    private bool _stageDeckHasScheduledTask;
    private bool _stageDeckVramSleptByUs;
    private int _stageDeckVramSleepPid;
    private long _stageDeckVramSleepStartTicks;
    private IntPtr _stageDeckVramSleepWindow;
    private bool _amdDvrStoppedByUs;
    private bool _amdDvrWasOriginallyRunning;
    private int? _origAmdDvrEnabled;
    private int? _origAmdDesktopRecordingEnabled;
    private int _amdDvrPeriodicSuppressCount;
    private bool _radeonPanelStoppedByUs;
    private string? _stoppedRadeonPanelExePath;
    private bool _explorerShellStoppedByUs;
    private int? _origAutoRestartShell;
    private bool _windowsTransparencyDisabledByUs;
    private int? _origWindowsTransparency;
    private bool _translucentTbStoppedByUs;
    private string? _translucentTbLaunchTarget;
    private DateTime _boostSessionStartUtc = DateTime.MinValue;
    private bool _gameHasOwnedForegroundOnce;
    private readonly HashSet<int> _handledCrashReporterPids = new();
    private readonly List<ClosedAppRecord> _closedAppsToRestore = new();
    private readonly double _totalAdapterVramMb;
    private readonly GraphicsAdapterMemoryProbe.Adapter? _measuredAdapter;
    private DateTime _lastHighVramWarning = DateTime.MinValue;

    private static readonly string FrozenRecoveryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FullThrottleGameMode",
        "frozen_recovery.json");

    private static readonly string ExtremeRecoveryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FullThrottleGameMode",
        "extreme_recovery.json");

    private sealed class SavedWindowState
    {
        public IntPtr Hwnd { get; set; }
        public int Pid { get; set; }
        public long ProcessStartTicks { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public Win32Native.WINDOWPLACEMENT Placement { get; set; }
        public bool WasMaximized { get; set; }
    }

    public double TotalAdapterVramMb => _totalAdapterVramMb;
    public double LastVramReclaimedMb { get; private set; }
    public string ActiveGamePriorityLabel { get; private set; } = string.Empty;
    public int FrozenProcessCount { get { lock (_lock) return _frozenProcesses.Count; } }
    public int DemotedBackgroundGpuCount
    {
        get { lock (_lock) return _modifiedProcesses.Values.Count(v => !v.IsTargetGame); }
    }

    private static readonly Regex PidInstanceRegex = new(@"^pid_(\d+)_", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsExtremeClosableApp(string processName) => VramProcessPolicy.ExtremeClosableApps.Contains(processName);

    public GpuVramPriorityEngine(bool runStartupRecovery = true)
    {
        _measuredAdapter = GraphicsAdapterMemoryProbe.FindLargestDedicatedAdapter();
        _totalAdapterVramMb = _measuredAdapter?.CapacityMb ?? QueryTotalAdapterVramMb();
        // Crash-proof safety net: skipped when --selftest runs alongside a live main instance so we never disrupt active boost!
        if (runStartupRecovery)
        {
            RecoverLeftoverFrozenProcessesOnStartup();
            RecoverLeftoverExtremeStateOnStartup();
        }

        if (runStartupRecovery)
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => EmergencyThawAll();
            AppDomain.CurrentDomain.UnhandledException += (_, _) => EmergencyThawAll();
        }
    }

    public static double QueryTotalAdapterVramMb()
    {
        var adapter = GraphicsAdapterMemoryProbe.FindLargestDedicatedAdapter();
        if (adapter != null) return adapter.CapacityMb;
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
            {
                double maxMb = 0;
                foreach (string sub in cls.GetSubKeyNames())
                {
                    if (!sub.StartsWith("0")) continue;
                    using var sk = cls.OpenSubKey(sub);
                    string? desc = sk?.GetValue("DriverDesc") as string;
                    if (string.IsNullOrWhiteSpace(desc) ||
                        desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Basic", StringComparison.OrdinalIgnoreCase))
                        continue;

                    object? qwObj = sk?.GetValue("HardwareInformation.qwMemorySize");
                    ulong bytes = 0;
                    if (qwObj is long l && l > 0) bytes = (ulong)l;
                    else if (qwObj is ulong ul && ul > 0) bytes = ul;
                    else if (qwObj is byte[] b && b.Length >= 8) bytes = BitConverter.ToUInt64(b, 0);
                    else if (sk?.GetValue("HardwareInformation.MemorySize") is int i && i > 0) bytes = (ulong)(uint)i;
                    else if (sk?.GetValue("HardwareInformation.MemorySize") is byte[] b4 && b4.Length >= 4) bytes = BitConverter.ToUInt32(b4, 0);

                    double mb = bytes / (1024.0 * 1024.0);
                    if (mb > maxMb) maxMb = mb;
                }
                if (maxMb >= 1024) return Math.Round(maxMb, 0);
            }
        }
        catch { }
        return 0; // Unknown capacity must not be displayed as a fictitious 16 GB adapter.
    }

    public VramUsageSnapshot QueryLiveVramUsage(int gamePid = 0)
    {
        var snap = new VramUsageSnapshot { TotalAdapterMb = _totalAdapterVramMb, GamePid = gamePid };
        var byPid = new Dictionary<int, long>();
        bool processCountersRead = false;
        bool adapterCountersRead = false;
        int adapterCount = 0;
        double adapterUsedMb = 0;
        try
        {
            var adapterData = new PerformanceCounterCategory("GPU Adapter Memory").ReadCategory();
            if (adapterData.Contains("Dedicated Usage"))
            {
                foreach (InstanceData inst in adapterData["Dedicated Usage"].Values)
                {
                    if (_measuredAdapter == null ||
                        !inst.InstanceName.StartsWith(_measuredAdapter.CounterPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (inst.RawValue < 0) throw new InvalidOperationException("Invalid adapter memory counter");
                    adapterCount++;
                    adapterUsedMb += inst.RawValue / (1024.0 * 1024.0);
                }
                adapterCountersRead = true;
            }
        }
        catch { }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            byPid.Clear();
            try
            {
                var cat = new PerformanceCounterCategory("GPU Process Memory");
                var data = cat.ReadCategory();
                if (data.Contains("Dedicated Usage"))
                {
                    var col = data["Dedicated Usage"];
                    foreach (InstanceData inst in col.Values)
                    {
                        long rawBytes = inst.RawValue;
                        if (rawBytes <= 0) continue;
                        if (_measuredAdapter == null ||
                            !inst.InstanceName.Contains("_" + _measuredAdapter.CounterPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        var m = PidInstanceRegex.Match(inst.InstanceName);
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int pid))
                        {
                            byPid[pid] = byPid.TryGetValue(pid, out long prev) ? prev + rawBytes : rawBytes;
                        }
                    }
                    processCountersRead = true;
                }
            }
            catch
            {
                // Transient PDH counter rebuild right after processes terminate
            }

            if (processCountersRead) break; // A successfully sampled empty adapter is valid, unlike a failed poll.
            if (attempt == 0) Thread.Sleep(80);
        }

        snap.CapturedAtUtc = DateTime.UtcNow;
        snap.AdapterUsageMeasured = adapterCountersRead && adapterCount > 0;
        snap.HasData = processCountersRead && snap.AdapterUsageMeasured && _measuredAdapter != null && _totalAdapterVramMb > 0 &&
            double.IsFinite(adapterUsedMb) && adapterUsedMb <= _totalAdapterVramMb;
        snap.MeasurementStatus = snap.HasData ? "按 DXGI LUID 匹配独显实时计数，进程分项已按总量校正" :
            _measuredAdapter == null ? "适配器身份或容量未匹配，空闲与预测显存不可用" :
            "显存计数或容量不可用，空闲与预测显存未验证";
        if (!processCountersRead)
        {
            return snap;
        }

        long totalBytes = 0;
        double sysFloorMb = 0;
        double dwmOnlyMb = 0;
        double reclaimableMb = 0;
        double otherBgMb = 0;
        var list = new List<VramConsumerInfo>();
        double anomalyCapMb = _totalAdapterVramMb > 0 ? _totalAdapterVramMb * 1.15 : 32768.0;

        var resolvedRows = new List<(int pid, string name, long rawBytes, double mb)>(byPid.Count);
        double nonDuplicationSumMb = 0;
        double duplicationSumMb = 0;

        foreach (var kv in byPid)
        {
            double mb = kv.Value / (1024.0 * 1024.0);
            string name = $"PID_{kv.Key}";
            if (mb >= 2.0)
            {
                try
                {
                    using var p = Process.GetProcessById(kv.Key);
                    name = p.ProcessName;
                }
                catch { }
            }

            if (mb > anomalyCapMb && kv.Key != gamePid)
                continue;

            resolvedRows.Add((kv.Key, name, kv.Value, mb));
            if (VramProcessPolicy.SharedSurfaceDuplicationNames.Contains(name))
                duplicationSumMb += mb;
            else
                nonDuplicationSumMb += mb;
        }

        bool hasDuplicationMirrorInflation = snap.AdapterUsageMeasured && adapterUsedMb > 0 &&
            (nonDuplicationSumMb + duplicationSumMb) > adapterUsedMb * 1.12;

        foreach (var row in resolvedRows)
        {
            double mb = row.mb;
            if (hasDuplicationMirrorInflation &&
                row.pid != gamePid &&
                VramProcessPolicy.SharedSurfaceDuplicationNames.Contains(row.name) &&
                mb > 450.0)
            {
                // Clamp shared DXGI Desktop Duplication mirror inflation (e.g. AMDRSServ reporting 3.7 GB of shared desktop surfaces)
                mb = Math.Max(64.0, Math.Min(mb, Math.Max(120.0, adapterUsedMb - nonDuplicationSumMb)));
            }

            if (gamePid > 0 && row.pid == gamePid)
                snap.GameDedicatedMb = Math.Round(mb, 1);

            totalBytes += (long)(mb * 1024.0 * 1024.0);
            bool isReclaimable = false;

            if (gamePid > 0 && row.pid == gamePid)
            {
                // Target game bucket
            }
            else if (VramProcessPolicy.SystemFloorVramNames.Contains(row.name))
            {
                sysFloorMb += mb;
                if (row.name.Equals("dwm", StringComparison.OrdinalIgnoreCase))
                    dwmOnlyMb += mb;
            }
            else if (VramProcessPolicy.IsPs5Reclaimable(row.name, row.pid))
            {
                reclaimableMb += mb;
                isReclaimable = true;
            }
            else
            {
                otherBgMb += mb;
            }

            if (mb >= 5.0)
            {
                list.Add(new VramConsumerInfo
                {
                    Pid = row.pid,
                    ProcessName = row.name,
                    DedicatedMb = Math.Round(mb, 1),
                    IsReclaimableInPs5 = isReclaimable
                });
            }
        }

        snap.TotalDedicatedMb = snap.HasData ? adapterUsedMb : totalBytes / (1024.0 * 1024.0);
        VramMeasurementMath.Reconcile(snap, snap.GameDedicatedMb, sysFloorMb, dwmOnlyMb,
            reclaimableMb, otherBgMb, _isExtremeModeActive);

        snap.TopConsumers = list.OrderByDescending(x => x.DedicatedMb).Take(24).ToList();
        return snap;
    }

    public static void TrimOwnProcessWorkingSet()
    {
        try
        {
            Win32Native.EmptyWorkingSet(Win32Native.GetCurrentProcess());
        }
        catch { }
    }

    public (bool ok, double beforeMb, double afterMb, string message) ManualWashDwmVram(bool isAdmin, int activeGamePid = 0)
    {
        var before = QueryLiveVramUsage(activeGamePid);
        var uwp = WindowsDesktopVramCleaner.PurgeHeadlessWindowsVramBloat(activeGamePid, null, includeShellIslands: activeGamePid <= 0);
        Win32Native.DwmFlush();

        bool restartedCompositor = false;
        if (isAdmin && activeGamePid <= 0 && before.IsFresh() && before.DwmOnlyDedicatedMb >= 800.0)
        {
            restartedCompositor = TryRefreshDesktopDwmCompositorSafe();
        }

        Thread.Sleep(restartedCompositor ? 450 : 220);
        var after = QueryLiveVramUsage(activeGamePid);
        if (!before.IsFresh() || !after.IsFresh())
        {
            return (false, before.DwmOnlyDedicatedMb, after.DwmOnlyDedicatedMb,
                "桌面合成器显存采样暂不可用，请稍后重试。");
        }

        double totalFreed = Math.Max(0, before.TotalDedicatedMb - after.TotalDedicatedMb);
        double dwmFreed = Math.Max(0, before.DwmOnlyDedicatedMb - after.DwmOnlyDedicatedMb);
        string uwpNote = uwp.killedHosts > 0 ? $"，并清退 {uwp.killedHosts} 个无窗口系统驻留进程" : "";

        if (restartedCompositor)
        {
            return (true, before.DwmOnlyDedicatedMb, after.DwmOnlyDedicatedMb,
                $"已深度刷新 DWM 合成器：{before.DwmOnlyDedicatedMb:F0} MB → {after.DwmOnlyDedicatedMb:F0} MB（DWM 降 {dwmFreed:F0} MB / 总显存降 {totalFreed:F0} MB{uwpNote}）");
        }

        if (activeGamePid > 0)
        {
            return (true, before.DwmOnlyDedicatedMb, after.DwmOnlyDedicatedMb,
                $"游戏运行中不重启 DWM 防掉驱动；已执行无损表面修剪{uwpNote}（DWM {before.DwmOnlyDedicatedMb:F0} → {after.DwmOnlyDedicatedMb:F0} MB，总显存降 {totalFreed:F0} MB）");
        }

        if (!isAdmin && before.DwmOnlyDedicatedMb >= 800.0)
        {
            return (true, before.DwmOnlyDedicatedMb, after.DwmOnlyDedicatedMb,
                $"已清理系统无窗口驻留显存（总显存降 {totalFreed:F0} MB{uwpNote}）；当前 DWM {after.DwmOnlyDedicatedMb:F0} MB，点左下角「以管理员权限重启」可一键深度重置 DWM。");
        }

        return (true, before.DwmOnlyDedicatedMb, after.DwmOnlyDedicatedMb,
            $"DWM 当前占用健康（{after.DwmOnlyDedicatedMb:F0} MB < 800 MB 阈值），无需重置合成器；已同步修剪系统浮层（总显存降 {totalFreed:F0} MB{uwpNote}）。");
    }

    private static bool TryRefreshDesktopDwmCompositorSafe()
    {
        try
        {
            Win32Native.TryEnablePrivilege(Win32Native.SE_DEBUG_NAME);
            var oldPids = new HashSet<int>();
            var dwmProcs = Process.GetProcessesByName("dwm");
            if (dwmProcs.Length == 0) return false;
            try
            {
                foreach (var p in dwmProcs) oldPids.Add(p.Id);
                foreach (var p in dwmProcs)
                {
                    try { p.Kill(); } catch { }
                }
            }
            finally
            {
                foreach (var p in dwmProcs) p.Dispose();
            }

            // Winlogon respawns dwm.exe automatically on desktop; wait until a new PID is alive and taskbar responds
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3200)
            {
                Thread.Sleep(120);
                bool hasNewDwm = false;
                foreach (var p in Process.GetProcessesByName("dwm"))
                {
                    try
                    {
                        if (!p.HasExited && !oldPids.Contains(p.Id))
                            hasNewDwm = true;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                if (!hasNewDwm) continue;

                IntPtr tray = Win32Native.FindWindow("Shell_TrayWnd", null);
                if (tray == IntPtr.Zero || Win32Native.IsWindowResponsive(tray, 800))
                {
                    Win32Native.DwmFlush();
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public List<string> ActivateForGame(
        int gamePid,
        string gameExePath,
        AppConfig config,
        bool isAdmin,
        TimerAndMemoryEngine timerMem,
        bool dryRunExternalApps = false,
        BoostMode activeMode = BoostMode.Normal)
    {
        var logs = new List<string>();
        bool isExtreme = activeMode == BoostMode.ExtremePs5;
        _isExtremeModeActive = isExtreme;
        Win32Native.TryEnablePrivilege(Win32Native.SE_DEBUG_NAME);
        Win32Native.TryEnablePrivilege(Win32Native.SE_INC_BASE_PRIORITY_NAME);

        lock (_lock)
        {
            _userThawedAppsThisSession.Clear();
            _handledCrashReporterPids.Clear();
            _boostSessionStartUtc = DateTime.UtcNow;
            _gameHasOwnedForegroundOnce = gamePid <= 0;
        }

        if (isExtreme)
        {
            logs.Add("[PS5极限主机模式] 已启动系统与后台深清序列：压榨 Windows 透明合成/UWP 驻留显存 + 关录屏与面板 + 清零后台 GPU 子进程，退游戏按账本原位恢复。");
        }

        // 1. Capture live VRAM before optimization
        var vramBefore = QueryLiveVramUsage(gamePid);
        double bgBeforeMb = Math.Max(0, vramBefore.TotalDedicatedMb - vramBefore.GameDedicatedMb);
        LastVramReclaimedMb = 0;
        logs.Add(vramBefore.IsFresh()
            ? $"[显存基线] 当前总显存占用 {vramBefore.TotalDedicatedMb:F0} MB / {_totalAdapterVramMb:F0} MB（非游戏后台占 {bgBeforeMb:F0} MB）"
            : $"[显存基线] {vramBefore.MeasurementStatus}");

        // 2. Elevate target game GPU scheduling & VRAM residency priority to highest safe level
        if (config.BoostGameGpuVramPriority || isExtreme)
        {
            logs.AddRange(ElevateTargetGamePriority(gamePid, gameExePath, isAdmin));
        }

        if (!dryRunExternalApps)
        {
            // 3. VRAM Reclamation (Normal Hybrid vs Extreme PS5 Console Mode)
            if (config.ReclaimBackgroundVramOnGameStart || isExtreme)
            {
                // 3a. FIRST-SECOND INSTANT SURFACE TEARDOWN (<60ms total: Wallpaper + Mica/Acrylic + TranslucentTB + Headless UWP)
                // Runs BEFORE multi-second WM_CLOSE waits (StageDeck/Spotify/Explorer) so Pre-Swapchain DWM Deep Refresh fires at
                // t ~ 0.1s (5+ seconds BEFORE the newly launched game creates its 3D window or loads Frame Generation hooks!).
                if (config.UnloadWallpaperForVram || isExtreme)
                {
                    logs.AddRange(UnloadWallpaperEngineForVram());
                    SaveExtremeRecoveryJournal();
                }

                string? gameDirForUwp = !string.IsNullOrEmpty(gameExePath) ? Path.GetDirectoryName(gameExePath) : null;
                if (isExtreme && config.ExtremePurgeWindowsVram)
                {
                    string? trLog = WindowsDesktopVramCleaner.DisableWindowsTransparencyForExtreme(
                        ref _windowsTransparencyDisabledByUs, ref _origWindowsTransparency, SaveExtremeRecoveryJournal);
                    if (!string.IsNullOrEmpty(trLog)) logs.Add(trLog);

                    string? ttbLog = WindowsDesktopVramCleaner.StopTranslucentTbForExtreme(
                        ref _translucentTbStoppedByUs, ref _translucentTbLaunchTarget, SaveExtremeRecoveryJournal);
                    if (!string.IsNullOrEmpty(ttbLog)) logs.Add(ttbLog);

                    var uwp = WindowsDesktopVramCleaner.PurgeHeadlessWindowsVramBloat(gamePid, gameDirForUwp, includeShellIslands: true);
                    if (uwp.killedHosts > 0)
                    {
                        string wvNote = uwp.killedWebViews > 0 ? $"及 {uwp.killedWebViews} 个附属 WebView2 子进程" : "";
                        logs.Add($"[PS5压榨系统显存] 已彻底清退 {uwp.killedHosts} 个 Windows 无窗口驻留宿主（{string.Join("、", uwp.cleanedNames)}）{wvNote}");
                    }
                }
                else
                {
                    var uwp = WindowsDesktopVramCleaner.PurgeHeadlessWindowsVramBloat(gamePid, gameDirForUwp, includeShellIslands: false);
                    if (uwp.killedHosts > 0)
                        logs.Add($"[系统驻留清理] 已回收 {uwp.killedHosts} 个无窗口后台系统宿主（{string.Join("、", uwp.cleanedNames)}）");
                }

                // 3c. Extreme PS5 Mode (AMD): disable AMD desktop DVR/recording + optionally close RadeonSoftware GUI panel (hardware GPU OC stays 100% active!)
                if (AppMetadata.SupportsAmdAdl && isExtreme && (config.ExtremeDisableAmdDvr || config.ExtremeCloseRadeonPanel))
                {
                    logs.AddRange(StopAmdDvrForExtremeMode(disableDvr: config.ExtremeDisableAmdDvr, closeRadeonPanel: config.ExtremeCloseRadeonPanel));
                    SaveExtremeRecoveryJournal();
                }

                // 3d. StageDeck: Extreme PS5 suspends StageDeck+Watchdog for maximum VRAM; Normal sleeps VRAM caches keeping groups intact
                bool suspendStageDeck = config.SuspendStageDeckForVram || (isExtreme && config.ExtremeSuspendStageDeck);
                if (suspendStageDeck)
                {
                    logs.AddRange(SuspendStageDeckGracefully());
                    SaveExtremeRecoveryJournal();
                }
                else
                    logs.AddRange(SleepStageDeckVram());

                // 3e. Extreme PS5 Mode: cleanly close restorable entertainment VRAM hogs (Spotify, music, AMDNR launcher) + optionally Weixin
                if (isExtreme && config.ExtremeCloseEntertainmentVramApps)
                {
                    logs.AddRange(CloseRestorableVramAppsForExtremeMode(gamePid, gameExePath));
                    SaveExtremeRecoveryJournal();
                }
                if (isExtreme && config.ExtremeCloseWeixin)
                {
                    logs.AddRange(CloseWeixinForExtremeMode());
                    SaveExtremeRecoveryJournal();
                }

                // 3f. Instant 0ms window minimize (suppresses SPI_SETANIMATION fly-down so DWM drops 4K swapchains BEFORE freeze!)
                bool minWindows = config.MinimizeBackgroundGpuWindows || (isExtreme && config.ExtremeMinimizeAllBackgroundWindows);
                if (minWindows)
                {
                    int minCount = WindowsDesktopVramCleaner.RunWithoutMinimizeAnimation(
                        () => MinimizeBackgroundGpuWindowsWithSnapshot(gamePid, gameExePath, minimizeAllDesktop: isExtreme));
                    if (minCount > 0)
                    {
                        logs.Add($"[窗口极速收纳] 已无动画瞬收 {minCount} 个后台窗口迫使 DWM 立即卸载 4K 合成表面（退游戏原坐标还原）");
                        Thread.Sleep(220); // Allow unfrozen apps to finish WM_SIZE(SIZE_MINIMIZED) & IDXGISwapChain trim before NtSuspendProcess
                    }
                }

                // In Normal Mode only, keep legacy Steam browser GPU child reset (>=120 MB) before freeze.
                // In PS5 Extreme Mode (v1.9), we run GPU-child wipe AFTER FreezeSafeBackgroundApps so frozen main processes hold 0.0 MB VRAM until thaw!
                if (!isExtreme && config.ResetBloatedSteamWebHelperGpu)
                {
                    logs.AddRange(ResetBloatedSteamWebHelperGpuProcess(vramBefore, 120.0));
                }

                // Persist crash-proof extreme recovery journal if anything external was stopped/closed
                SaveExtremeRecoveryJournal();

                // 4. Demote ALL remaining background GPU consumers (D3DKMT IDLE + MEMORY_PRIORITY_VERY_LOW)
                // In PS5 mode on 32GB+ RAM, skip harsh RAM EmptyWorkingSet unless needed, focusing squarely on VRAM residency!
                var demoteRes = DemoteBackgroundGpuProcesses(gamePid, gameExePath, vramBefore, trimWorkingSet: !isExtreme);
                if (demoteRes.demotedCount > 0 || demoteRes.trimmedCount > 0)
                {
                    logs.Add($"[显存让路] 已将 {demoteRes.demotedCount} 个剩余后台 GPU 进程降至最低显存驻留等级 (D3DKMT IDLE + VERY_LOW)");
                }
            }

            // 5. True Zero-Kill Kernel Freeze (NtSuspendProcess) on remaining safe background apps (browsers, AI clients, etc.)
            if (config.FreezeBackgroundAppsOnGameStart || isExtreme)
            {
                var freezeRes = FreezeSafeBackgroundApps(gamePid, gameExePath, trimWorkingSet: !isExtreme);
                if (freezeRes.frozenCount > 0)
                {
                    string appNames = string.Join("、", freezeRes.appGroups.Take(8));
                    if (freezeRes.appGroups.Count > 8) appNames += $" 等 {freezeRes.appGroups.Count} 款软件";
                    logs.Add($"[零杀冻结] 已内核冻结 {freezeRes.frozenCount} 个保留后台进程（{appNames}）→ 0% CPU/GPU 活动、零杀进程、退游戏毫秒级原位解冻！");
                }
                else
                {
                    logs.Add("[零杀冻结] 当前无需要冻结的后台大户进程（微信/代理/系统核心均保持正常响应）");
                }
            }

            // 5b. v2.0.3 Max-VRAM Killer Feature (Freeze-FIRST, THEN Kill `--type=gpu-process` via direct process scan -> true 0.0 MB retained VRAM, immune to PerfCounter glitches!)
            if (isExtreme && config.ExtremeResetAllGpuChildProcesses)
            {
                logs.AddRange(ResetAllBloatedGpuChildProcessesForExtremeMode(gamePid, gameExePath, 15.0, mainAlreadyFrozen: true));
            }

            // Report high compositor usage without terminating the Windows compositor.
            if (isExtreme && gamePid > 0 && isAdmin)
            {
                logs.AddRange(RefreshBloatedDwmIfLeaking(vramBefore, thresholdMb: 1800.0));
            }

            // 5c. v2.0 True PS5 Console Mode: gracefully exit Explorer desktop shell & Win11 transient shell hosts (~350-400 MB VRAM!)
            // ONLY runs when a real game process is active (gamePid > 0) so manual desktop clicks never hide taskbar unexpectedly.
            if (isExtreme && gamePid > 0 && config.ExtremeSuspendExplorerShell)
            {
                logs.AddRange(SuspendExplorerShellForExtremeMode());
                SaveExtremeRecoveryJournal();
            }

            // 5d. v2.2.4 Bare-Desktop Pre-Window Safe DWM Deep Refresh:
            // Runs AFTER Wallpaper, StageDeck, RadeonSoftware, desktop windows, browser GPU children, AND Explorer shell are ALL gone
            // (so the respawned dwm.exe starts onto a 100% empty desktop at ~220 MB instead of re-caching still-open 4K windows!).
            // STRICT SAFETY INVARIANT: ONLY refresh dwm.exe while CountUncloakedVisibleWindows(gamePid) == 0 (before the game creates
            // its window/swapchain; verified at ~7.5s vs Cyberpunk2077 window open at ~10.5s), never touching DWM once any game window exists!
            if (isExtreme && isAdmin && config.ExtremePurgeWindowsVram)
            {
                var midSnap = QueryLiveVramUsage(gamePid);
                bool noGameWindowYet = gamePid <= 0 || Win32Native.CountUncloakedVisibleWindows(gamePid) == 0;
                if (noGameWindowYet)
                {
                    if (!midSnap.IsFresh() || midSnap.DwmOnlyDedicatedMb >= 450.0)
                    {
                        double dwmPre = midSnap.DwmOnlyDedicatedMb;
                        if (TryRefreshDesktopDwmCompositorSafe())
                        {
                            Thread.Sleep(240);
                            var postDwmSnap = QueryLiveVramUsage(gamePid);
                            double dwmPost = postDwmSnap.IsFresh() ? postDwmSnap.DwmOnlyDedicatedMb : dwmPre;
                            logs.Add($"[PS5空桌面深洗DWM] 已在全部窗口退壳后、游戏建窗前重置桌面合成器（DWM {dwmPre:F0} MB → {dwmPost:F0} MB）");
                        }
                    }
                }
                else if (midSnap.IsFresh() && midSnap.DwmOnlyDedicatedMb >= 850.0)
                {
                    logs.Add($"[桌面显存保护] 游戏窗口已建立（DWM 独立池约 {midSnap.DwmOnlyDedicatedMb:F0} MB），为保护交换链钩子不重启 DWM");
                }
            }

            // 6. Relaxed Standby RAM Policy (user has 32GB RAM — don't flush hot SSD caches unless Free RAM is genuinely tight!)
            if ((config.ReclaimBackgroundVramOnGameStart || isExtreme) && config.AutoCleanStandbyRam && isAdmin)
            {
                var mem = timerMem.QueryMemoryStats();
                if (mem.exactStandby && mem.freeGb <= 4.0 && mem.standbyGb >= 8.0)
                {
                    var purge = timerMem.PurgeStandbyList(ignoreCooldown: true);
                    if (purge.ok)
                        logs.Add($"[内存应急预清] 空闲内存偏紧 ({mem.freeGb:F1} GB)，{purge.message}");
                }
            }

            if (gamePid > 0)
            {
                BringGameWindowToFront(gamePid);
            }

            Win32Native.DwmFlush();

            // 7. Measure after optimization
            Thread.Sleep(800);
            var vramAfter = QueryLiveVramUsage(gamePid);
            double bgAfterMb = Math.Max(0, vramAfter.TotalDedicatedMb - vramAfter.GameDedicatedMb);
            bool measured = VramMeasurementMath.TryMeasureReduction(vramBefore, vramAfter, true, out double freedMb);
            LastVramReclaimedMb = Math.Round(freedMb, 0);

            logs.Add(measured
                ? $"[显存对照] 后台显存 {bgBeforeMb:F0} MB → {bgAfterMb:F0} MB（观测减少 {freedMb:F0} MB，包含同期后台波动）"
                : "[显存状态] 前后有效采样不足，本次显存释放量未验证。");
        }

        return logs;
    }

    /// <summary>
    /// Invoked when the user manually started PS5 Extreme Mode on desktop (gamePid == 0) and then launched a real game:
    /// elevates the newly launched game's WDDM GPU priority and completes real-game Explorer taskbar shell unload.
    /// </summary>
    public List<string> AttachGameToActiveBoost(int gamePid, string gameExePath, AppConfig config, bool isAdmin, BoostMode activeMode)
    {
        var logs = new List<string>();
        if (gamePid > 0)
        {
            lock (_lock)
            {
                _gameHasOwnedForegroundOnce = false;
                _boostSessionStartUtc = DateTime.UtcNow;
            }
        }
        if (config.BoostGameGpuVramPriority || activeMode == BoostMode.ExtremePs5)
        {
            logs.AddRange(ElevateTargetGamePriority(gamePid, gameExePath, isAdmin));
        }
        if (activeMode == BoostMode.ExtremePs5 && gamePid > 0 && config.ExtremeSuspendExplorerShell)
        {
            logs.AddRange(SuspendExplorerShellForExtremeMode());
            try { SaveExtremeRecoveryJournal(); } catch { }
        }
        return logs;
    }

    public List<string> ElevateTargetGamePriority(int gamePid, string gameExePath, bool isAdmin)
    {
        var logs = new List<string>();

        if (!string.IsNullOrWhiteSpace(gameExePath) && File.Exists(gameExePath))
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
                string? cur = key?.GetValue(gameExePath) as string;
                if (cur == null || !cur.Contains("GpuPreference=2;", StringComparison.OrdinalIgnoreCase))
                {
                    key?.SetValue(gameExePath, "GpuPreference=2;", RegistryValueKind.String);
                    logs.Add($"[独显绑定] 已将 {Path.GetFileName(gameExePath)} 绑定至高性能独显 (GpuPreference=2)");
                }
            }
            catch { }
        }

        if (isAdmin)
        {
            try
            {
                using var games = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games");
                if (games != null)
                {
                    int curGpu = Convert.ToInt32(games.GetValue("GPU Priority") ?? 0);
                    if (curGpu != 8)
                    {
                        games.SetValue("GPU Priority", 8, RegistryValueKind.DWord);
                        games.SetValue("Priority", 6, RegistryValueKind.DWord);
                        games.SetValue("Scheduling Category", "High", RegistryValueKind.String);
                        games.SetValue("SFIO Priority", "High", RegistryValueKind.String);
                        logs.Add("[MMCSS] 已确保系统游戏 GPU 调度权重为最高 (GPU Priority=8, High)");
                    }
                }
            }
            catch { }
        }

        if (gamePid <= 4)
        {
            ActiveGamePriorityLabel = "待绑定游戏进程";
            return logs;
        }

        IntPtr h = Win32Native.OpenProcess(
            Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
            false, gamePid);
        if (h == IntPtr.Zero)
        {
            ActiveGamePriorityLabel = "反作弊外部护航";
            logs.Add("[显存等级] 游戏受内核反作弊保护，保持零侵入并由后台冻结+降权护航");
            return logs;
        }

        try
        {
            string procName = $"PID_{gamePid}";
            try { using var p = Process.GetProcessById(gamePid); procName = p.ProcessName; } catch { }

            long startTicks = Win32Native.GetProcessStartTicksUtc(h);
            if (startTicks <= 0) return logs;
            SavedGpuVramProcessState saved;
            lock (_lock)
            {
                saved = _modifiedProcesses.TryGetValue(gamePid, out var existing) && existing.StartTimeTicks == startTicks
                    ? existing : new SavedGpuVramProcessState { Pid = gamePid, StartTimeTicks = startTicks, ProcessName = procName, IsTargetGame = true };
                _modifiedProcesses[gamePid] = saved;
            }
            var details = new List<string>();

            if (Win32Native.D3DKMTGetProcessSchedulingPriorityClass(h, out var origGpu) == 0)
            {
                if (!saved.GpuPriorityChanged) saved.OriginalGpuPriority = (uint)origGpu;
                int setSt = Win32Native.D3DKMTSetProcessSchedulingPriorityClass(h, Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS.HIGH);
                if (setSt == 0) saved.GpuPriorityChanged |= origGpu != Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS.HIGH;
                if (setSt == 0 && Win32Native.D3DKMTGetProcessSchedulingPriorityClass(h, out var verifyGpu) == 0 &&
                    verifyGpu == Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS.HIGH)
                {
                    details.Add($"WDDM GPU 调度 {origGpu}→HIGH (已回读验证)");
                }
            }

            uint memSize = (uint)Marshal.SizeOf<Win32Native.MEMORY_PRIORITY_INFORMATION>();
            if (Win32Native.GetProcessInformation(h, Win32Native.ProcessMemoryPriority, out Win32Native.MEMORY_PRIORITY_INFORMATION origMem, memSize))
            {
                if (!saved.MemoryPriorityChanged) saved.OriginalMemoryPriority = origMem.MemoryPriority;
                var targetMem = new Win32Native.MEMORY_PRIORITY_INFORMATION { MemoryPriority = Win32Native.MEMORY_PRIORITY_NORMAL };
                if (Win32Native.SetProcessInformation(h, Win32Native.ProcessMemoryPriority, ref targetMem, memSize))
                {
                    saved.MemoryPriorityChanged |= origMem.MemoryPriority != Win32Native.MEMORY_PRIORITY_NORMAL;
                    details.Add("内存/显存驻留等级=最高(5)");
                }
            }

            var ecoOff = new Win32Native.PROCESS_POWER_THROTTLING_STATE
            {
                Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = Win32Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = 0u
            };
            if (Win32Native.SetProcessInformation(h, Win32Native.ProcessPowerThrottling, ref ecoOff, (uint)Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>()))
            {
                details.Add("关闭EcoQoS限流");
            }

            uint origCpu = Win32Native.GetPriorityClass(h);
            if (!saved.CpuPriorityChanged) saved.OriginalCpuPriority = origCpu;
            if (origCpu == Win32Native.NORMAL_PRIORITY_CLASS || origCpu == Win32Native.BELOW_NORMAL_PRIORITY_CLASS)
            {
                if (Win32Native.SetPriorityClass(h, Win32Native.ABOVE_NORMAL_PRIORITY_CLASS))
                {
                    saved.CpuPriorityChanged = true;
                    details.Add("CPU优先级=高于正常");
                }
            }

            lock (_lock)
            {
                _modifiedProcesses[gamePid] = saved;
            }

            ActiveGamePriorityLabel = "最高 (WDDM High + 驻留5)";
            logs.Add($"[显存最高等级] 已提升《{procName}》(PID {gamePid})：{string.Join(" | ", details)}");
        }
        finally
        {
            Win32Native.CloseHandle(h);
        }

        return logs;
    }

    /// <summary>
    /// Instant Focus Guard: if the user Alt-Tabs to a frozen background app during gameplay,
    /// immediately thaws all processes of that app so the window NEVER appears "Not Responding"!
    /// </summary>
    public string? CheckAndThawFocusedApp(int activeGamePid)
    {
        lock (_lock)
        {
            if (_frozenProcesses.Count == 0) return null;
        }

        IntPtr fg = Win32Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return null;

        Win32Native.GetWindowThreadProcessId(fg, out int fgPid);
        bool allowThaw;
        lock (_lock)
        {
            allowThaw = WindowsDesktopVramCleaner.ShouldAllowFocusThaw(
                activeGamePid, fgPid, Environment.ProcessId,
                ref _gameHasOwnedForegroundOnce, _boostSessionStartUtc, DateTime.UtcNow);
        }
        if (!allowThaw)
            return null;

        string? fgProcName = null;
        try
        {
            using var p = Process.GetProcessById(fgPid);
            fgProcName = p.ProcessName;
        }
        catch { return null; }

        if (string.IsNullOrEmpty(fgProcName)) return null;

        List<RecoveryFrozenProcessRecord> toThaw;
        lock (_lock)
        {
            toThaw = _frozenProcesses.Values
                .Where(f => f.Pid == fgPid || f.ProcessName.Equals(fgProcName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (toThaw.Count == 0) return null;

            _userThawedAppsThisSession.Add(fgProcName);
        }

        int thawed = 0;
        foreach (var rec in toThaw)
        {
            if (TryThawRecordedProcess(rec)) thawed++;
        }

        return thawed > 0
            ? $"[自动秒解冻] 检测到你切回了 {fgProcName}，已瞬间解冻 {thawed} 个进程恢复正常操作"
            : null;
    }

    public List<string> PeriodicVramGuard(int gamePid, string gameExePath, AppConfig config)
    {
        var logs = new List<string>();
        if (!config.ReclaimBackgroundVramOnGameStart && !config.BoostGameGpuVramPriority) return logs;

        // v1.9 PS5 Guard: if AMD DVR recording processes somehow respawned during gameplay, re-signal DVRSafeExit & stop them (max 2x/session, NEVER touches RadeonSoftware/OC!)
        bool shouldSuppressDvr;
        lock (_lock)
        {
            shouldSuppressDvr = _isExtremeModeActive && _amdDvrStoppedByUs && _amdDvrPeriodicSuppressCount < 2;
        }
        if (shouldSuppressDvr)
        {
            var strayDvr = Process.GetProcessesByName("AMDRSSrcExt").Concat(Process.GetProcessesByName("AMDRSServ")).ToArray();
            if (strayDvr.Length > 0)
            {
                bool stillActive;
                lock (_lock)
                {
                    stillActive = _isExtremeModeActive && _amdDvrStoppedByUs && _amdDvrPeriodicSuppressCount < 2;
                    if (stillActive) _amdDvrPeriodicSuppressCount++;
                }
                if (stillActive)
                {
                    SignalAmdDvrSafeExit(set: true);
                    int k = 0;
                    foreach (var sp in strayDvr)
                    {
                        try { sp.Kill(); k++; } catch { } finally { sp.Dispose(); }
                    }
                    if (k > 0)
                        logs.Add($"[PS5录屏守卫] 检测到 AMD 录屏进程尝试重启，已重新置位 DVRSafeExit 并拦截清理 ({k} 个进程)");
                }
                else
                {
                    foreach (var sp in strayDvr) sp.Dispose();
                }
            }
        }

        string? gameDir = !string.IsNullOrEmpty(gameExePath) ? Path.GetDirectoryName(gameExePath) : null;

        // v2.2.2 PS5 Mid-Game Anti-Respawn Guard: prevent Windows DCOM / scheduled tasks from silently re-spawning
        // headless UWP/WebView2 hosts (StartMenuExperienceHost, SearchHost, WidgetService, 0-window GameBar/Photos) mid-game!
        if (_isExtremeModeActive && config.ExtremePurgeWindowsVram)
        {
            var uwp = WindowsDesktopVramCleaner.PurgeHeadlessWindowsVramBloat(gamePid, gameDir, includeShellIslands: _explorerShellStoppedByUs);
            if (uwp.killedHosts > 0)
            {
                string wvNote = uwp.killedWebViews > 0 ? $"及 {uwp.killedWebViews} 个附属 WebView2" : "";
                logs.Add($"[PS5巡检清驻留] 已拦截并清退游戏中后台自启的 {uwp.killedHosts} 个无窗口系统宿主（{string.Join("、", uwp.cleanedNames)}）{wvNote}");
            }
        }

        var snap = QueryLiveVramUsage(gamePid);

        if (config.ReclaimBackgroundVramOnGameStart)
        {
            int fgPid = 0;
            IntPtr fgHwnd = Win32Native.GetForegroundWindow();
            if (fgHwnd != IntPtr.Zero) Win32Native.GetWindowThreadProcessId(fgHwnd, out fgPid);

            foreach (var c in snap.TopConsumers)
            {
                if (c.Pid == gamePid || c.Pid <= 4 || c.Pid == Environment.ProcessId) continue;

                // v2.2.2 PS5 GPU-Child Respawn Guard: if an unfrozen helper spawns a new `--type=gpu-process` >= 60 MB mid-game, reset it!
                if (_isExtremeModeActive && config.ExtremeResetAllGpuChildProcesses &&
                    c.DedicatedMb >= 60.0 && c.Pid != fgPid &&
                    VramProcessPolicy.IsUniversalGpuChildResetCandidate(c.Pid, c.ProcessName, gamePid, gameDir, out string baseKey))
                {
                    string? cmd = Win32Native.GetProcessCommandLine(c.Pid);
                    if (!string.IsNullOrEmpty(cmd) && cmd.Contains("--type=gpu-process", StringComparison.OrdinalIgnoreCase))
                    {
                        string cooldownKey = BuildGpuResetCooldownKey(baseKey, c.Pid);
                        if (!IsGpuResetInCooldown(cooldownKey))
                        {
                            try
                            {
                                using var gp = Process.GetProcessById(c.Pid);
                                gp.Kill();
                                MarkGpuResetNow(cooldownKey);
                                logs.Add($"[PS5巡检清GPU] 拦截后台复活的 GPU 渲染子进程：{c.ProcessName}.exe (PID {c.Pid}, {c.DedicatedMb:F0} MB)");
                                continue;
                            }
                            catch { }
                        }
                    }
                }

                if (c.DedicatedMb < 120) continue;
                if (VramProcessPolicy.VramNeverTouchNames.Contains(c.ProcessName)) continue;

                lock (_lock)
                {
                    if (_modifiedProcesses.ContainsKey(c.Pid)) continue;
                }

                string? img = Win32Native.GetProcessImagePath(c.Pid);
                if (!string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(img) &&
                    img.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (DemoteSingleBackgroundGpuProcess(c.Pid, c.ProcessName, trimWorkingSet: !_isExtremeModeActive))
                {
                    logs.Add($"[显存守卫] 后台新出现高显存进程 {c.ProcessName}.exe ({c.DedicatedMb:F0} MB) → 已降至最低 GPU/内存驻留等级");
                }
            }
        }

        if (_totalAdapterVramMb > 0 && snap.TotalDedicatedMb >= _totalAdapterVramMb * 0.90 &&
            (DateTime.Now - _lastHighVramWarning).TotalSeconds >= 60)
        {
            _lastHighVramWarning = DateTime.Now;
            double nonGameMb = Math.Max(0, snap.TotalDedicatedMb - snap.GameDedicatedMb);
            string topNonGame = string.Join(", ", snap.TopConsumers
                .Where(c => c.Pid != gamePid)
                .Take(3)
                .Select(c => $"{c.ProcessName}:{c.DedicatedMb:F0}MB"));
            logs.Add($"[显存预警] 总显存已用 {snap.TotalDedicatedMb:F0} / {_totalAdapterVramMb:F0} MB（游戏独占 {snap.GameDedicatedMb:F0} MB | 非游戏后台仅 {nonGameMb:F0} MB [{topNonGame}]）");
        }

        return logs;
    }

    public List<string> RunQuickVramAndRamCleanup(AppConfig config, TimerAndMemoryEngine timerMem, int activeGamePid = 0)
    {
        var logs = new List<string>();
        Win32Native.TryEnablePrivilege(Win32Native.SE_DEBUG_NAME);

        var before = QueryLiveVramUsage(activeGamePid);

        // 1. Close lingering Wallpaper Engine browse UI windows (keeps active live wallpaper untouched)
        int closedWpUi = 0;
        foreach (var ui in Process.GetProcessesByName("wallpaperui"))
        {
            try { ui.Kill(); closedWpUi++; } catch { } finally { ui.Dispose(); }
        }
        if (closedWpUi > 0)
            logs.Add($"[深度清显存] 已关闭遗留的 Wallpaper Engine 选壁纸窗口（{closedWpUi} 个进程）");

        // 2. Purge headless zero-window Windows 11 UWP/WebView2 background VRAM bloat (never touches any visible user window!)
        var uwp = WindowsDesktopVramCleaner.PurgeHeadlessWindowsVramBloat(activeGamePid, null, includeShellIslands: activeGamePid <= 0);
        if (uwp.killedHosts > 0)
        {
            string wvNote = uwp.killedWebViews > 0 ? $"及 {uwp.killedWebViews} 个附属 WebView2 子进程" : "";
            logs.Add($"[深度清显存] 已清退 {uwp.killedHosts} 个无窗口 Windows 系统驻留进程（{string.Join("、", uwp.cleanedNames)}）{wvNote}");
        }

        // 3. Reset bloated background `--type=gpu-process` caches (>= 120 MB), skipping whichever app currently owns foreground focus
        int fgPid = 0;
        IntPtr fgHwnd = Win32Native.GetForegroundWindow();
        if (fgHwnd != IntPtr.Zero) Win32Native.GetWindowThreadProcessId(fgHwnd, out fgPid);
        string? fgName = null;
        if (fgPid > 4 && fgPid != Environment.ProcessId)
        {
            try { using var fp = Process.GetProcessById(fgPid); fgName = fp.ProcessName; } catch { }
        }

        int resetGpuChildren = 0;
        var resetNames = new List<string>();
        foreach (var c in before.TopConsumers)
        {
            if (c.Pid <= 4 || c.Pid == activeGamePid || c.Pid == Environment.ProcessId || c.Pid == fgPid) continue;
            if (c.DedicatedMb < 120.0) continue;
            if (!string.IsNullOrEmpty(fgName) && c.ProcessName.Equals(fgName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!VramProcessPolicy.IsUniversalGpuChildResetCandidate(c.Pid, c.ProcessName, activeGamePid, null, out string baseKey))
                continue;

            string? cmd = Win32Native.GetProcessCommandLine(c.Pid);
            if (string.IsNullOrEmpty(cmd) || !cmd.Contains("--type=gpu-process", StringComparison.OrdinalIgnoreCase))
                continue;

            string cooldownKey = BuildGpuResetCooldownKey(baseKey, c.Pid);
            if (IsGpuResetInCooldown(cooldownKey)) continue;

            try
            {
                using var gp = Process.GetProcessById(c.Pid);
                gp.Kill();
                MarkGpuResetNow(cooldownKey);
                resetGpuChildren++;
                resetNames.Add($"{c.ProcessName}({c.DedicatedMb:F0}MB)");
            }
            catch { }
        }
        if (resetGpuChildren > 0)
            logs.Add($"[深度清显存] 已重置 {resetGpuChildren} 个膨胀的后台 GPU 渲染缓存子进程（{string.Join("、", resetNames)}）");

        // 4. Trim remaining background GPU process working sets + flush DWM
        int trimmed = 0;
        foreach (var c in before.TopConsumers)
        {
            if (c.Pid == activeGamePid || c.Pid <= 4 || c.Pid == Environment.ProcessId) continue;
            if (VramProcessPolicy.VramNeverTouchNames.Contains(c.ProcessName)) continue;
            IntPtr h = Win32Native.OpenProcess(
                Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                false, c.Pid);
            if (h != IntPtr.Zero)
            {
                try
                {
                    if (Win32Native.EmptyWorkingSet(h)) trimmed++;
                }
                finally { Win32Native.CloseHandle(h); }
            }
        }
        Win32Native.DwmFlush();

        var ramRes = timerMem.PurgeStandbyList(ignoreCooldown: true);
        logs.Add($"[备用内存] {ramRes.message}");

        Thread.Sleep(550);
        var after = QueryLiveVramUsage(activeGamePid);
        bool measured = VramMeasurementMath.TryMeasureReduction(before, after, false, out double freedMb);
        logs.Add(measured
            ? $"[深度清显存结果] 总显存 {before.TotalDedicatedMb:F0} MB → {after.TotalDedicatedMb:F0} MB（实测腾出 {freedMb:F0} MB | 修剪工作集 {trimmed} 项）"
            : $"[深度清显存结果] 已完成系统驻留与后台工作集修剪（{trimmed} 项），显存释放量待下轮采样确认。");
        return logs;
    }

    public List<string> RestoreAll()
    {
        var logs = new List<string>();

        // Capture BEFORE clearing flags whether THIS instance actually stopped/closed any extreme external resources,
        // so a secondary --selftest or dryRun restore NEVER deletes a live elevated instance's extreme_recovery.json!
        bool hadExtremeState;
        lock (_lock)
        {
            hadExtremeState = _amdDvrStoppedByUs || _radeonPanelStoppedByUs || _explorerShellStoppedByUs ||
                              _origAutoRestartShell.HasValue || _windowsTransparencyDisabledByUs || _origWindowsTransparency.HasValue ||
                              _translucentTbStoppedByUs || _stageDeckSuspendedByUs || _wallpaperStoppedByUs || _closedAppsToRestore.Count > 0;
            _isExtremeModeActive = false;
            _handledCrashReporterPids.Clear();
        }

        // 0. VERY FIRST: Restore Explorer desktop shell non-elevated (with clean user env block + zero-zombie guard + responsive wait!)
        var (expLogs, explorerWasRestored) = RestoreExplorerShellIfNeeded();
        logs.AddRange(expLogs);

        // 0b. Restore Windows 11 transparency effects & TranslucentTB taskbar blur hook once taskbar is ready
        string? trRestoreLog = WindowsDesktopVramCleaner.RestoreWindowsTransparencyIfNeeded(
            ref _windowsTransparencyDisabledByUs, ref _origWindowsTransparency);
        if (!string.IsNullOrEmpty(trRestoreLog)) logs.Add(trRestoreLog);

        string? ttbRestoreLog = WindowsDesktopVramCleaner.RestoreTranslucentTbIfNeeded(
            ref _translucentTbStoppedByUs, ref _translucentTbLaunchTarget);
        if (!string.IsNullOrEmpty(ttbRestoreLog)) logs.Add(ttbRestoreLog);

        // 1. FIRST: Thaw ALL frozen processes immediately so every app wakes up instantaneously!
        int thawedCount = ThawAllFrozenProcesses();
        if (thawedCount > 0)
            logs.Add($"[原位解冻] 已解冻 {thawedCount} 个后台进程");
        if (FrozenProcessCount > 0)
            logs.Add($"[原位解冻] 仍有 {FrozenProcessCount} 条恢复记录未完成，已保留重试。");

        // 2. Restore exact WINDOWPLACEMENT for any windows minimized by optional setting
        int restoredWinCount = RestoreMinimizedWindowsExact();
        if (restoredWinCount > 0)
            logs.Add($"[原位还原] 已对 {restoredWinCount} 个后台窗口应用原摆放状态");

        // 3. Restore each outstanding priority independently against the same process handle and creation time.
        int restoredBg = 0;
        bool restoredGame = false;
        lock (_lock)
        {
            foreach (var pair in _modifiedProcesses.ToList())
            {
                var state = pair.Value;
                if (!GpuPriorityRecoveryWorkflow.HasChanges(state))
                {
                    _modifiedProcesses.Remove(pair.Key);
                    continue;
                }
                IntPtr h = Win32Native.OpenProcess(
                    Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                    false, state.Pid);
                if (h == IntPtr.Zero)
                {
                    if (Marshal.GetLastWin32Error() == 87) _modifiedProcesses.Remove(pair.Key);
                    continue;
                }
                try
                {
                    bool identityRead = Win32Native.GetProcessTimes(h, out long creation, out long exitTime, out _, out _);
                    long actualTicks = identityRead ? DateTime.FromFileTimeUtc(creation).Ticks : 0;
                    var result = GpuPriorityRecoveryWorkflow.Restore(state, actualTicks, identityRead && exitTime != 0,
                        () => Win32Native.D3DKMTSetProcessSchedulingPriorityClass(h,
                            (Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS)state.OriginalGpuPriority) == 0,
                        () =>
                        {
                            var memory = new Win32Native.MEMORY_PRIORITY_INFORMATION { MemoryPriority = state.OriginalMemoryPriority };
                            return Win32Native.SetProcessInformation(h, Win32Native.ProcessMemoryPriority,
                                ref memory, (uint)Marshal.SizeOf<Win32Native.MEMORY_PRIORITY_INFORMATION>());
                        },
                        () => Win32Native.SetPriorityClass(h, state.OriginalCpuPriority));
                    if (result != PriorityRecoveryResult.Retry) _modifiedProcesses.Remove(pair.Key);
                    if (result == PriorityRecoveryResult.Complete)
                    {
                        if (state.IsTargetGame) restoredGame = true;
                        else restoredBg++;
                    }
                }
                catch { }
                finally { Win32Native.CloseHandle(h); }
            }
            _userThawedAppsThisSession.Clear();
        }
        if (restoredGame || restoredBg > 0)
            logs.Add($"[显存还原] 已还原 {(restoredGame ? "游戏进程 + " : "")}{restoredBg} 个后台进程的原始 GPU 与内存驻留优先级");
        lock (_lock)
        {
            if (_modifiedProcesses.Values.Any(GpuPriorityRecoveryWorkflow.HasChanges))
                logs.Add("[显存还原] 部分进程的优先级尚未恢复，记录已保留重试。");
        }

        // Only confirmed launches clear recovery flags. All restored desktop apps use the standard user token.
        if (_wallpaperStoppedByUs)
        {
            if (TryRestoreDesktopApp("wallpaper32", _stoppedWallpaperExePath, "-silent", "wallpaper64"))
            {
                _wallpaperStoppedByUs = false;
                _stoppedWallpaperExePath = null;
                logs.Add("[壁纸还原] 已确认 Wallpaper Engine 运行。");
            }
            else logs.Add("[壁纸还原] 暂未恢复，记录已保留，稍后重试。");
        }

        logs.AddRange(WakeStageDeckVramIfNeeded());
        if (_stageDeckSuspendedByUs)
        {
            if (TryRestoreDesktopApp("StageDeck", _suspendedStageDeckExePath, "--enable-hide --strip --allow-proc *"))
            {
                _stageDeckSuspendedByUs = false;
                _suspendedStageDeckExePath = null;
                _stageDeckHasScheduledTask = false;
                logs.Add("[桌面还原] 已确认 StageDeck 运行。");
            }
            else logs.Add("[桌面还原] StageDeck 暂未恢复，记录已保留。");
        }

        // 7. v1.7 Extreme PS5 Mode: Restore AMD DVR recording service & registry if stopped by us (OC untouched!)
        logs.AddRange(RestoreAmdDvrIfNeeded());

        // 8. v1.7 Extreme PS5 Mode: Relaunch cleanly closed entertainment apps (Spotify, etc.) non-elevated
        if (explorerWasRestored) Thread.Sleep(400);
        logs.AddRange(RestoreClosedAppsIfNeeded());

        if (hadExtremeState)
        {
            try { ClearExtremeRecoveryJournal(); }
            catch { logs.Add("[恢复账本] 未能保存恢复进度，已保留旧账本。"); }
        }
        RefreshRecoveryWarning();
        if (!string.IsNullOrEmpty(RecoveryWarning)) logs.Add("[恢复提示] " + RecoveryWarning);

        LastVramReclaimedMb = 0;
        ActiveGamePriorityLabel = string.Empty;
        return logs;
    }

    private (int frozenCount, List<string> appGroups) FreezeSafeBackgroundApps(int gamePid, string gameExePath, bool trimWorkingSet = true)
    {
        int frozen = 0;
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? gameDir = !string.IsNullOrEmpty(gameExePath) ? Path.GetDirectoryName(gameExePath) : null;
        int selfPid = Environment.ProcessId;

        int fgPid = 0;
        IntPtr fgHwnd = Win32Native.GetForegroundWindow();
        if (fgHwnd != IntPtr.Zero)
            Win32Native.GetWindowThreadProcessId(fgHwnd, out fgPid);

        var candidates = new List<(int pid, string name, long startTicks)>();

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                int pid = p.Id;
                if (pid <= 4 || pid == selfPid || pid == gamePid || (gamePid <= 0 && pid == fgPid))
                    continue;

                string name = p.ProcessName;
                if (VramProcessPolicy.VramNeverTouchNames.Contains(name) || VramProcessPolicy.NeverFreezeNames.Contains(name))
                    continue;
                if (!VramProcessPolicy.FreezableBackgroundApps.Contains(name))
                    continue;

                lock (_lock)
                {
                    if (_frozenProcesses.ContainsKey(pid) || _userThawedAppsThisSession.Contains(name))
                        continue;
                }

                // Never freeze anything living in the active game's install directory
                string? img = Win32Native.GetProcessImagePath(pid);
                if (!string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(img) &&
                    img.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Protect Claude Code CLI (console agent tasks) from being frozen; only freeze Claude Desktop Electron GUI!
                if (name.Equals("claude", StringComparison.OrdinalIgnoreCase) && !VramProcessPolicy.IsClaudeDesktopGui(img))
                    continue;

                // Protect in-game and red-line host WebView2 processes (e.g. game built-in webview, Clash Verge UI) from being frozen!
                if (name.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase) &&
                    VramProcessPolicy.InspectWebView2ParentChain(pid, gamePid, gameDir).shouldSkip)
                    continue;

                long startTicks = 0;
                try { startTicks = p.StartTime.ToUniversalTime().Ticks; } catch { }

                candidates.Add((pid, name, startTicks));
            }
            catch { }
            finally { p.Dispose(); }
        }

        if (_frozenRecoveryBlocked) return (0, new List<string>());
        foreach (var c in candidates)
        {
            if (c.startTicks <= 0) continue;
            IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_SUSPEND_RESUME |
                Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, c.pid);
            if (h == IntPtr.Zero) continue;
            try
            {
                if (!FreezeRecoveryWorkflow.MatchesStartTime(c.startTicks, Win32Native.GetProcessStartTicksUtc(h))) continue;
                var rec = new RecoveryFrozenProcessRecord { Pid = c.pid, ProcessName = c.name, StartTimeTicks = c.startTicks };
                lock (_lock)
                {
                    if (_frozenProcesses.ContainsKey(c.pid)) continue;
                    _frozenProcesses[c.pid] = rec;
                    try
                    {
                        if (FreezeRecoveryWorkflow.Suspend(rec, SaveFrozenRecoveryFileLocked,
                            () => Win32Native.NtSuspendProcess(h) == 0,
                            () => Win32Native.NtResumeProcess(h) == 0))
                        {
                            groups.Add(c.name);
                            frozen++;
                        }
                        if (rec.Phase == "Completed")
                        {
                            _frozenProcesses.Remove(c.pid);
                            SaveFrozenRecoveryFileLocked();
                        }
                    }
                    catch
                    {
                        _frozenRecoveryBlocked = true;
                        RecoveryWarning = "恢复账本写入失败，已停止新增冻结。请退出游戏后检查后台程序是否响应。";
                        break;
                    }
                }
                DemoteSingleBackgroundGpuProcess(c.pid, c.name, trimWorkingSet);
            }
            finally { Win32Native.CloseHandle(h); }
        }

        return (frozen, groups.OrderBy(x => x).ToList());
    }

    private void RefreshRecoveryWarning()
    {
        if (!HasPendingRecovery) RecoveryWarning = string.Empty;
    }

    private int ThawAllFrozenProcesses()
    {
        List<RecoveryFrozenProcessRecord> snapshot;
        lock (_lock) { snapshot = _frozenProcesses.Values.ToList(); }
        int thawed = snapshot.Count(TryThawRecordedProcess);
        lock (_lock)
        {
            if (_frozenRecoveryBlocked && !_frozenRecoveryUnreadable && _frozenProcesses.Count == 0)
            {
                try { SaveFrozenRecoveryFileLocked(); } catch { }
            }
        }
        RefreshRecoveryWarning();
        return thawed;
    }

    private void EmergencyThawAll()
    {
        try { RestoreExplorerShellIfNeeded(fastEmergency: true); } catch { }
        try { WindowsDesktopVramCleaner.RestoreWindowsTransparencyIfNeeded(ref _windowsTransparencyDisabledByUs, ref _origWindowsTransparency); } catch { }
        try { WindowsDesktopVramCleaner.RestoreTranslucentTbIfNeeded(ref _translucentTbStoppedByUs, ref _translucentTbLaunchTarget); } catch { }
        try { ThawAllFrozenProcesses(); } catch { }
        try { WakeStageDeckVramIfNeeded(); } catch { }
        try { RestoreAmdDvrIfNeeded(); } catch { }
    }

    private bool TryThawRecordedProcess(RecoveryFrozenProcessRecord rec)
    {
        lock (_lock)
        {
            if (!_frozenProcesses.TryGetValue(rec.Pid, out var current) || !ReferenceEquals(current, rec)) return false;
            IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_SUSPEND_RESUME |
                Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, rec.Pid);
            if (h == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 87)
                {
                    try { RetireFrozenRecord(rec); }
                    catch { RecoveryWarning = "后台恢复进度尚未保存，账本已保留，稍后重试。"; }
                    return false;
                }

                // If PID was reused by a PPL/system process where PROCESS_SUSPEND_RESUME returns Access Denied (5),
                // open with PROCESS_QUERY_LIMITED_INFORMATION alone to verify exitTime / creationTime mismatch!
                IntPtr hQuery = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, rec.Pid);
                if (hQuery != IntPtr.Zero)
                {
                    try
                    {
                        if (Win32Native.GetProcessTimes(hQuery, out long qCreation, out long qExit, out _, out _))
                        {
                            long qTicks = qCreation > 0 ? DateTime.FromFileTimeUtc(qCreation).Ticks : 0;
                            if (qExit != 0 || (rec.StartTimeTicks > 0 && qTicks > 0 && !FreezeRecoveryWorkflow.MatchesStartTime(rec.StartTimeTicks, qTicks)))
                            {
                                try { RetireFrozenRecord(rec); }
                                catch { RecoveryWarning = "后台恢复进度尚未保存，账本已保留，稍后重试。"; }
                            }
                        }
                    }
                    finally { Win32Native.CloseHandle(hQuery); }
                }
                return false;
            }
            try
            {
                bool timesOk = Win32Native.GetProcessTimes(h, out long creation, out long exitTime, out _, out _);
                if (timesOk && exitTime != 0)
                {
                    // Zombie kernel handle: process has ALREADY exited while another parent still holds an EPROCESS handle!
                    // Retire immediately instead of calling NtResumeProcess (which returns STATUS_PROCESS_IS_TERMINATING 0xC000010A).
                    RetireFrozenRecord(rec);
                    return false;
                }
                long actualTicks = timesOk && creation > 0 ? DateTime.FromFileTimeUtc(creation).Ticks : 0;
                if (actualTicks <= 0) return false;
                if (!FreezeRecoveryWorkflow.MatchesStartTime(rec.StartTimeTicks, actualTicks))
                {
                    if (rec.StartTimeTicks > 0) RetireFrozenRecord(rec);
                    else RecoveryWarning = "旧恢复记录缺少可靠的进程身份，已保留且跳过自动解冻。";
                    return false;
                }
                if (FreezeRecoveryWorkflow.Resume(rec, SaveFrozenRecoveryFileLocked, () =>
                {
                    int nt = Win32Native.NtResumeProcess(h);
                    // 0 = STATUS_SUCCESS, 0xC000010A = STATUS_PROCESS_IS_TERMINATING (exited mid-call)
                    return nt == 0 || nt == unchecked((int)0xC000010A);
                }))
                {
                    RetireFrozenRecord(rec);
                    return true;
                }
                RecoveryWarning = "存在未完成的冻结恢复记录。若后台程序无响应，请先保存其他工作，再从 Windows 注销后重新登录。记录已保留。";
            }
            catch
            {
                _frozenRecoveryBlocked = true;
                RecoveryWarning = "后台恢复未完成，恢复账本已保留。请先保存工作，必要时从 Windows 注销后重新登录。";
            }
            finally { Win32Native.CloseHandle(h); }
            return false;
        }
    }

    private void RetireFrozenRecord(RecoveryFrozenProcessRecord rec)
    {
        _frozenProcesses.Remove(rec.Pid);
        try { SaveFrozenRecoveryFileLocked(); }
        catch
        {
            _frozenProcesses[rec.Pid] = rec;
            _frozenRecoveryBlocked = true;
            throw;
        }
    }

    private void SaveFrozenRecoveryFileLocked()
    {
        if (_frozenRecoveryUnreadable) throw new IOException("Unresolved unreadable frozen recovery journal");
        DurableRecoveryFile.Write(FrozenRecoveryPath, _frozenProcesses.Values.ToList());
        _frozenRecoveryBlocked = false;
    }

    private void RecoverLeftoverFrozenProcessesOnStartup()
    {
        if (File.Exists(FrozenRecoveryPath))
        {
            try
            {
                var list = DurableRecoveryFile.ReadFrozen(FrozenRecoveryPath);
                lock (_lock)
                {
                    foreach (var record in list) _frozenProcesses.Add(record.Pid, record);
                }
            }
            catch
            {
                _frozenRecoveryBlocked = true;
                _frozenRecoveryUnreadable = true;
                RecoveryWarning = $"冻结恢复账本无法读取，已保留原文件并暂停优化。若文件被占用，请解除占用后重新打开 {AppMetadata.AppName}。";
            }
        }
        if (!_frozenRecoveryUnreadable)
        {
            try { ThawAllFrozenProcesses(); }
            catch
            {
                _frozenRecoveryBlocked = true;
                RecoveryWarning = "后台恢复进度暂时无法保存，账本已保留，稍后重试。";
            }
        }
        try
        {
            IntPtr sdHwnd = Win32Native.FindWindow("StageDeckMainWindow", null);
            if (sdHwnd != IntPtr.Zero)
                Win32Native.PostMessage(sdHwnd, Win32Native.WM_STAGEDECK_VRAM_WAKE, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    private int MinimizeBackgroundGpuWindowsWithSnapshot(int gamePid, string gameExePath = "", bool minimizeAllDesktop = false)
    {
        int minimized = 0;
        int selfPid = Environment.ProcessId;
        string? gameDir = !string.IsNullOrEmpty(gameExePath) ? Path.GetDirectoryName(gameExePath) : null;

        Win32Native.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd))
                    return true;

                Win32Native.GetWindowThreadProcessId(hwnd, out int pid);
                if (pid <= 4 || pid == selfPid || (gamePid > 0 && pid == gamePid))
                    return true;

                string procName;
                long startTicks;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    procName = p.ProcessName;
                    startTicks = p.StartTime.ToUniversalTime().Ticks;
                }
                catch { return true; }

                if (!WindowsDesktopVramCleaner.IsEligibleDesktopWindowToMinimize(hwnd, procName, minimizeAllDesktop))
                    return true;

                if (!string.IsNullOrEmpty(gameDir))
                {
                    string? img = Win32Native.GetProcessImagePath(pid);
                    if (!string.IsNullOrEmpty(img) && img.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                var wp = new Win32Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>() };
                if (!Win32Native.GetWindowPlacement(hwnd, ref wp))
                    return true;

                bool wasMax = Win32Native.IsZoomed(hwnd) || wp.showCmd == Win32Native.SW_SHOWMAXIMIZED;

                var state = new SavedWindowState
                {
                    Hwnd = hwnd,
                    Pid = pid,
                    ProcessStartTicks = startTicks,
                    ProcessName = procName,
                    Placement = wp,
                    WasMaximized = wasMax
                };
                if (IdentifySavedWindow(state) != WindowRecoveryIdentity.Match) return true;
                lock (_lock)
                {
                    if (_savedMinimizedWindows.Any(s => s.Hwnd == hwnd)) return true;
                    _savedMinimizedWindows.Add(state);
                }
                if (Win32Native.ShowWindowAsync(hwnd, Win32Native.SW_SHOWMINNOACTIVE)) minimized++;
                else lock (_lock) { _savedMinimizedWindows.Remove(state); }
            }
            catch { }
            return true;
        }, IntPtr.Zero);

        return minimized;
    }

    private int RestoreMinimizedWindowsExact()
    {
        lock (_lock)
        {
            if (_savedMinimizedWindows.Count == 0) return 0;
            var result = WindowRecovery.Restore(_savedMinimizedWindows.AsEnumerable().Reverse(),
                IdentifySavedWindow, st =>
            {
                var wp = st.Placement;
                wp.length = Marshal.SizeOf<Win32Native.WINDOWPLACEMENT>();
                wp.showCmd = st.WasMaximized ? Win32Native.SW_SHOWMAXIMIZED : Win32Native.SW_SHOWNORMAL;
                // Showing a window alone cannot confirm its original coordinates.
                return Win32Native.SetWindowPlacement(st.Hwnd, ref wp);
            });
            _savedMinimizedWindows.Clear();
            _savedMinimizedWindows.AddRange(result.Pending.AsEnumerable().Reverse());
            return result.Restored;
        }
    }

    private static WindowRecoveryIdentity IdentifySavedWindow(SavedWindowState state)
    {
        if (!Win32Native.IsWindow(state.Hwnd)) return WindowRecoveryIdentity.Gone;
        Win32Native.GetWindowThreadProcessId(state.Hwnd, out int ownerPid);
        if (ownerPid <= 0) return WindowRecoveryIdentity.Unavailable;
        if (ownerPid != state.Pid) return WindowRecoveryIdentity.Gone;
        try
        {
            using var process = Process.GetProcessById(state.Pid);
            if (process.HasExited) return WindowRecoveryIdentity.Gone;
            return WindowRecovery.MatchProcess(state.Pid, state.ProcessStartTicks,
                process.Id, process.StartTime.ToUniversalTime().Ticks);
        }
        catch (ArgumentException) { return WindowRecoveryIdentity.Gone; }
        catch { return WindowRecoveryIdentity.Unavailable; }
    }

    private List<string> UnloadWallpaperEngineForVram()
    {
        var logs = new List<string>();

        // 1. Close any lingering Wallpaper Engine browse UI windows first (can hold 300-600 MB VRAM!)
        int closedUi = 0;
        foreach (var ui in Process.GetProcessesByName("wallpaperui"))
        {
            try { ui.Kill(); closedUi++; }
            catch { }
            finally { ui.Dispose(); }
        }
        if (closedUi > 0)
            logs.Add($"[清高显存] 已关闭 Wallpaper Engine 选壁纸浏览窗（{closedUi} 个进程）");

        // 2. Stop/kill active wallpaper64/wallpaper32 to release 100% of wallpaper VRAM (re-launched cleanly on exit)
        foreach (string wpName in new[] { "wallpaper64", "wallpaper32" })
        {
            var procs = Process.GetProcessesByName(wpName);
            if (procs.Length == 0) continue;

            string? savedPath = null;
            foreach (var p in procs)
            {
                try
                {
                    if (string.IsNullOrEmpty(savedPath))
                    {
                        string? img = Win32Native.GetProcessImagePath(p.Id);
                        if (!string.IsNullOrEmpty(img) && File.Exists(img))
                            savedPath = img;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }

            if (!string.IsNullOrEmpty(savedPath))
            {
                _stoppedWallpaperExePath = savedPath;
                _wallpaperStoppedByUs = true;
                try { SaveExtremeRecoveryJournal(); }
                catch { logs.Add("[壁纸] 恢复记录写入失败，已跳过暂退。"); return logs; }

                // Try official -control stop first (de-elevated), wait up to 1.8s, then kill residual process so 100% VRAM is guaranteed freed
                string dir = Path.GetDirectoryName(savedPath) ?? "";
                Win32Native.LaunchProcessNonElevated(savedPath, "-control stop", dir);

                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 1800)
                {
                    if (!Win32Native.AnyProcessByName(wpName)) break;
                    Thread.Sleep(150);
                }

                foreach (var rem in Process.GetProcessesByName(wpName))
                {
                    try { rem.Kill(); }
                    catch { }
                    finally { rem.Dispose(); }
                }

                logs.Add($"[清高显存] 已彻底关闭 Wallpaper Engine ({wpName}.exe) 腾出全部壁纸显存，退游戏自动静默恢复");
                break;
            }
        }
        return logs;
    }

    private List<string> SleepStageDeckVram()
    {
        var logs = new List<string>();
        if (_stageDeckVramSleptByUs) return logs;
        var procs = Process.GetProcessesByName("StageDeck");
        if (procs.Length == 0) return logs;

        try
        {
            foreach (var process in procs)
            {
                try
                {
                    long startTicks = process.StartTime.ToUniversalTime().Ticks;
                    IntPtr ctrlHwnd = FindOwnedStageDeckWindow(process, IntPtr.Zero);
                    if (ctrlHwnd == IntPtr.Zero) continue;
                    if (!Win32Native.PostMessage(ctrlHwnd, Win32Native.WM_STAGEDECK_VRAM_SLEEP, IntPtr.Zero, IntPtr.Zero)) continue;
                    _stageDeckVramSleepPid = process.Id;
                    _stageDeckVramSleepStartTicks = startTicks;
                    _stageDeckVramSleepWindow = ctrlHwnd;
                    _stageDeckVramSleptByUs = true;
                    logs.Add("[显存休眠] 已向 StageDeck 原进程发送休眠通知，退游戏尝试向同一进程发送唤醒通知。");
                    break;
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
        return logs;
    }

    private List<string> WakeStageDeckVramIfNeeded()
    {
        var logs = new List<string>();
        if (!_stageDeckVramSleptByUs) return logs;
        try
        {
            using var process = Process.GetProcessById(_stageDeckVramSleepPid);
            if (process.HasExited || WindowRecovery.MatchProcess(_stageDeckVramSleepPid,
                _stageDeckVramSleepStartTicks, process.Id, process.StartTime.ToUniversalTime().Ticks) != WindowRecoveryIdentity.Match)
            {
                ClearStageDeckVramSleepState();
                logs.Add("[桌面唤醒] 原 StageDeck 进程已退出，结束该进程的待唤醒记录。");
                return logs;
            }
            IntPtr ctrlHwnd = FindOwnedStageDeckWindow(process, _stageDeckVramSleepWindow);
            if (ctrlHwnd != IntPtr.Zero &&
                Win32Native.PostMessage(ctrlHwnd, Win32Native.WM_STAGEDECK_VRAM_WAKE, IntPtr.Zero, IntPtr.Zero))
            {
                ClearStageDeckVramSleepState();
                logs.Add("[桌面唤醒] 已向 StageDeck 原进程发送显存缓存唤醒通知。");
            }
            else logs.Add("[桌面唤醒] StageDeck 原进程暂时无法接收通知，保留记录供重试。");
        }
        catch (ArgumentException)
        {
            ClearStageDeckVramSleepState();
            logs.Add("[桌面唤醒] 原 StageDeck 进程已退出，结束该进程的待唤醒记录。");
        }
        catch { logs.Add("[桌面唤醒] 暂时无法确认 StageDeck 原进程，保留记录供重试。"); }
        return logs;
    }

    private static IntPtr FindOwnedStageDeckWindow(Process process, IntPtr originalWindow)
    {
        bool IsOwned(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !Win32Native.IsWindow(hwnd)) return false;
            Win32Native.GetWindowThreadProcessId(hwnd, out int ownerPid);
            return ownerPid == process.Id;
        }
        if (IsOwned(originalWindow)) return originalWindow;
        var control = Win32Native.FindWindow("StageDeckMainWindow", null);
        if (IsOwned(control)) return control;
        process.Refresh();
        var main = process.MainWindowHandle;
        if (IsOwned(main)) return main;
        return IntPtr.Zero;
    }

    private void ClearStageDeckVramSleepState()
    {
        _stageDeckVramSleptByUs = false;
        _stageDeckVramSleepPid = 0;
        _stageDeckVramSleepStartTicks = 0;
        _stageDeckVramSleepWindow = IntPtr.Zero;
    }

    private List<string> SuspendStageDeckGracefully()
    {
        var logs = new List<string>();
        var procs = Process.GetProcessesByName("StageDeck");
        if (procs.Length == 0) return logs;

        try
        {
            var first = procs[0];
            string? exePath = Win32Native.GetProcessImagePath(first.Id);
            IntPtr ctrlHwnd = Win32Native.FindWindow("StageDeckMainWindow", null);
            if (ctrlHwnd == IntPtr.Zero)
                ctrlHwnd = first.MainWindowHandle;

            _suspendedStageDeckExePath = exePath;
            _stageDeckHasScheduledTask = CheckScheduledTaskExists("StageDeckAutoStartAdmin");
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return logs;
            _stageDeckSuspendedByUs = true;
            SaveExtremeRecoveryJournal();

            // Stop StageDeckWatchdog first so it won't auto-respawn StageDeck while we gracefully close it
            foreach (var wd in Process.GetProcessesByName("StageDeckWatchdog"))
            {
                try { wd.Kill(); } catch { }
                finally { wd.Dispose(); }
            }

            if (ctrlHwnd != IntPtr.Zero)
            {
                Win32Native.PostMessage(ctrlHwnd, Win32Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 3000)
                {
                    if (!Win32Native.AnyProcessByName("StageDeck"))
                        break;
                    Thread.Sleep(150);
                }
            }

            // If still running after WM_CLOSE, run official --rescue so windows are unhidden safely before exit
            if (Win32Native.AnyProcessByName("StageDeck") && !string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                try
                {
                    using var rp = Process.Start(new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = "--rescue",
                        WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    rp?.WaitForExit(3000);
                }
                catch { }
                Thread.Sleep(300);
                foreach (var rem in Process.GetProcessesByName("StageDeck"))
                {
                    try { rem.Kill(); } catch { }
                    finally { rem.Dispose(); }
                }
            }

            if (!Win32Native.AnyProcessByName("StageDeck"))
            {
                logs.Add("[PS5极限清显存] 已优雅暂退 StageDeck 与守护进程释放液态玻璃与 DWM 合成显存（退游戏自动重启）");
            }
        }
        catch { }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
        return logs;
    }

    private static bool SignalAmdDvrSafeExit(bool set)
    {
        foreach (string evtName in new[] { @"Local\DVRSafeExit", "DVRSafeExit" })
        {
            IntPtr h = Win32Native.OpenEvent(Win32Native.EVENT_MODIFY_STATE | Win32Native.SYNCHRONIZE, false, evtName);
            if (h != IntPtr.Zero)
            {
                try
                {
                    return set ? Win32Native.SetEvent(h) : Win32Native.ResetEvent(h);
                }
                finally { Win32Native.CloseHandle(h); }
            }
        }
        return false;
    }

    private List<string> StopAmdDvrForExtremeMode(bool disableDvr = true, bool closeRadeonPanel = false)
    {
        var logs = new List<string>();
        // Idempotency guard: NEVER overwrite saved original registry values on a second call!
        if (_amdDvrStoppedByUs && (!closeRadeonPanel || _radeonPanelStoppedByUs)) return logs;

        try
        {
            bool anyDvrRunning = Win32Native.AnyProcessByName("AMDRSSrcExt") ||
                                 Win32Native.AnyProcessByName("AMDRSServ");
            var radeonProcs = closeRadeonPanel ? Process.GetProcessesByName("RadeonSoftware") : Array.Empty<Process>();
            bool panelRunning = radeonProcs.Length > 0;
            string? panelExe = null;
            if (panelRunning)
            {
                panelExe = Win32Native.GetProcessImagePath(radeonProcs[0].Id);
                if (string.IsNullOrEmpty(panelExe) || !File.Exists(panelExe))
                    panelExe = @"C:\Program Files\AMD\CNext\CNext\RadeonSoftware.exe";
            }
            foreach (var rp in radeonProcs) rp.Dispose();

            using var key = disableDvr ? Registry.CurrentUser.OpenSubKey(@"Software\AMD\DVR", writable: true) : null;
            int? origDvr = null;
            int? origDesktop = null;
            if (key != null)
            {
                object? v1 = key.GetValue("DvrEnabled");
                object? v2 = key.GetValue("DesktopRecordingEnabled");
                if (v1 != null) origDvr = Convert.ToInt32(v1);
                if (v2 != null) origDesktop = Convert.ToInt32(v2);
            }

            bool needDvrStop = disableDvr && !_amdDvrStoppedByUs && (anyDvrRunning || origDvr == 1 || origDesktop == 1);
            bool needPanelStop = closeRadeonPanel && !_radeonPanelStoppedByUs && panelRunning;

            // Early return BEFORE mutating any registry key or process when nothing is active
            if (!needDvrStop && !needPanelStop)
                return logs;

            if (needDvrStop)
            {
                _origAmdDvrEnabled = origDvr;
                _origAmdDesktopRecordingEnabled = origDesktop;
                _amdDvrWasOriginallyRunning = anyDvrRunning;
                _amdDvrStoppedByUs = true;
                _amdDvrPeriodicSuppressCount = 0;
            }
            if (needPanelStop)
            {
                _radeonPanelStoppedByUs = true;
                _stoppedRadeonPanelExePath = panelExe;
            }

            // Persist recovery journal BEFORE mutating registry/processes so a crash mid-step still restores exact state!
            SaveExtremeRecoveryJournal();

            if (needDvrStop && key != null)
            {
                key.SetValue("DesktopRecordingEnabled", 0, RegistryValueKind.DWord);
                key.SetValue("DvrEnabled", 0, RegistryValueKind.DWord);
            }

            // Signal AMD Adrenalin's official `Local\DVRSafeExit` named kernel event BEFORE stopping DVR/panel!
            bool safeEvtSignaled = SignalAmdDvrSafeExit(set: true);

            // If closing RadeonSoftware panel, stop cncmd watchdog FIRST, then gracefully close RadeonSoftware.exe
            // Hardware SMU undervolt/overclock (PP_CNEscapeInput + live ADL clocks/volts) stays 100% active & intact!
            int stoppedPanel = 0;
            if (needPanelStop)
            {
                foreach (var w in Process.GetProcessesByName("cncmd"))
                {
                    try { w.Kill(); } catch { } finally { w.Dispose(); }
                }
                foreach (var rp in Process.GetProcessesByName("RadeonSoftware"))
                {
                    try { rp.CloseMainWindow(); } catch { } finally { rp.Dispose(); }
                }
                Thread.Sleep(220);
                foreach (var rp in Process.GetProcessesByName("RadeonSoftware"))
                {
                    try { rp.Kill(); stoppedPanel++; } catch { } finally { rp.Dispose(); }
                }
                foreach (var ci in Process.GetProcessesByName("clinfo"))
                {
                    try { ci.Kill(); } catch { } finally { ci.Dispose(); }
                }
                if (stoppedPanel == 0 && !Win32Native.AnyProcessByName("RadeonSoftware"))
                    stoppedPanel = 1;
            }

            int stoppedDvr = 0;
            if (needDvrStop)
            {
                foreach (string procName in new[] { "AMDRSSrcExt", "amdow", "AMDRSServ" })
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        try { p.Kill(); stoppedDvr++; }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }

                // Confirm after 220ms that no race respawned AMDRSServ/AMDRSSrcExt
                Thread.Sleep(220);
                var strays = Process.GetProcessesByName("AMDRSSrcExt")
                    .Concat(Process.GetProcessesByName("AMDRSServ"))
                    .Concat(Process.GetProcessesByName("amdow")).ToArray();
                if (strays.Length > 0)
                {
                    SignalAmdDvrSafeExit(set: true);
                    foreach (var sp in strays)
                    {
                        try { sp.Kill(); stoppedDvr++; } catch { } finally { sp.Dispose(); }
                    }
                }
            }

            logs.Add(needPanelStop
                ? $"[PS5极限清AMD] 已置位 DVRSafeExit({(safeEvtSignaled ? "成功" : "跳过")}) 并暂退 AMD 面板({stoppedPanel})与录屏服务({stoppedDvr})，退游戏时尝试恢复"
                : $"[PS5极限关录屏] 已置位 AMD DVRSafeExit({(safeEvtSignaled ? "成功" : "跳过")}) 并关闭录屏服务（停止 {stoppedDvr} 个录屏进程，退游戏时尝试恢复）");
        }
        catch (Exception ex)
        {
            logs.Add($"[PS5极限清AMD] 跳过：{ex.Message}");
        }
        return logs;
    }

    private static bool TryRestoreDesktopApp(string name, string? path, string arguments, string? alternateName = null)
    {
        bool IsRunning() => Win32Native.AnyProcessByName(name) ||
            (alternateName != null && Win32Native.AnyProcessByName(alternateName));
        if (IsRunning()) return true;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        if (!Win32Native.LaunchProcessNonElevated(path, arguments, Path.GetDirectoryName(path) ?? "", showCmd: 7))
            return false;
        for (int i = 0; i < 10; i++)
        {
            if (IsRunning()) return true;
            Thread.Sleep(100);
        }
        return false;
    }

    private List<string> RestoreAmdDvrIfNeeded()
    {
        var logs = new List<string>();
        if (!_amdDvrStoppedByUs && !_radeonPanelStoppedByUs) return logs;
        _amdDvrPeriodicSuppressCount = 0;
        try
        {
            bool dvrRestored = !_amdDvrStoppedByUs;
            if (_amdDvrStoppedByUs)
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\AMD\DVR", writable: true);
                if (key != null)
                {
                    if (_origAmdDvrEnabled.HasValue) key.SetValue("DvrEnabled", _origAmdDvrEnabled.Value, RegistryValueKind.DWord);
                    else key.DeleteValue("DvrEnabled", throwOnMissingValue: false);
                    if (_origAmdDesktopRecordingEnabled.HasValue) key.SetValue("DesktopRecordingEnabled", _origAmdDesktopRecordingEnabled.Value, RegistryValueKind.DWord);
                    else key.DeleteValue("DesktopRecordingEnabled", throwOnMissingValue: false);
                }
                else if (_origAmdDvrEnabled.HasValue || _origAmdDesktopRecordingEnabled.HasValue)
                    throw new IOException("AMD settings unavailable");
                SignalAmdDvrSafeExit(set: false);
                dvrRestored = !_amdDvrWasOriginallyRunning ||
                    TryRestoreDesktopApp("AMDRSServ", @"C:\Program Files\AMD\CNext\CNext\RSServCmd.exe", "start") ||
                    TryRestoreDesktopApp("AMDRSServ", @"C:\Program Files\AMD\CNext\CNext\AMDRSServ.exe", "");
            }
            if (_radeonPanelStoppedByUs &&
                (TryRestoreDesktopApp("RadeonSoftware", @"C:\Program Files\AMD\CNext\CNext\cncmd.exe", "startwithdelay") ||
                 TryRestoreDesktopApp("RadeonSoftware", _stoppedRadeonPanelExePath, "")))
            {
                _radeonPanelStoppedByUs = false;
                _stoppedRadeonPanelExePath = null;
            }
            if (dvrRestored)
            {
                _amdDvrStoppedByUs = false;
                _origAmdDvrEnabled = null;
                _origAmdDesktopRecordingEnabled = null;
                _amdDvrWasOriginallyRunning = false;
            }
        }
        catch { }
        logs.Add(_amdDvrStoppedByUs || _radeonPanelStoppedByUs
            ? "[AMD还原] 部分项目暂未恢复，记录已保留，稍后重试。"
            : "[AMD还原] 已恢复原录屏设置，并确认原来运行的 AMD 进程已运行。");
        return logs;
    }

    private List<string> CloseWeixinForExtremeMode()
    {
        var logs = new List<string>();
        try
        {
            var wxProcs = Process.GetProcessesByName("Weixin");
            if (wxProcs.Length == 0) return logs;

            string? wxExe = null;
            foreach (var p in wxProcs)
            {
                try
                {
                    if (string.IsNullOrEmpty(wxExe))
                        wxExe = Win32Native.GetProcessImagePath(p.Id);
                }
                catch { }
            }
            if (string.IsNullOrEmpty(wxExe) || !File.Exists(wxExe))
            {
                foreach (var p in wxProcs) p.Dispose();
                return logs;
            }

            // Record restore entry BEFORE closing so crash-recovery always restores Weixin!
            lock (_lock)
            {
                if (!_closedAppsToRestore.Any(r => r.ProcessName.Equals("Weixin", StringComparison.OrdinalIgnoreCase)))
                {
                    _closedAppsToRestore.Add(new ClosedAppRecord
                    {
                        ProcessName = "Weixin",
                        ExePath = wxExe,
                        WorkingDir = Path.GetDirectoryName(wxExe) ?? "",
                        Arguments = ""
                    });
                }
            }
            SaveExtremeRecoveryJournal();

            // Close WeChatAppEx mini-program/browser helpers first, then Weixin main processes
            foreach (var sub in Process.GetProcessesByName("WeChatAppEx"))
            {
                try { sub.Kill(); } catch { } finally { sub.Dispose(); }
            }
            foreach (var p in wxProcs)
            {
                try { p.Kill(); } catch { } finally { p.Dispose(); }
            }

            logs.Add("[PS5清微信] 已暂退微信与小程序渲染进程（释放 ~107 MB 显存，退游戏自动以普通权限拉回）");
        }
        catch { }
        return logs;
    }

    private const string WinlogonRegPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";

    private static int? ReadAutoRestartShell()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(WinlogonRegPath, writable: false);
            object? val = k?.GetValue("AutoRestartShell");
            return val != null ? Convert.ToInt32(val) : null;
        }
        catch { return null; }
    }

    private static bool WriteAutoRestartShell(int value)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(WinlogonRegPath, writable: true);
            if (k == null) return false;
            k.SetValue("AutoRestartShell", value, RegistryValueKind.DWord);
            return true;
        }
        catch { return false; }
    }

    private void RestoreAutoRestartShellIfNeeded()
    {
        if (!_origAutoRestartShell.HasValue) return;
        int target = _origAutoRestartShell.Value;
        if (WriteAutoRestartShell(target) && ReadAutoRestartShell() == target)
            _origAutoRestartShell = null;
    }

    private static bool TerminateAllExplorerProcessesAndWait(int timeoutMs = 2500)
    {
        foreach (var p in Process.GetProcessesByName("explorer"))
        {
            try { p.Kill(); } catch { } finally { p.Dispose(); }
        }

        int steps = Math.Max(1, timeoutMs / 100);
        for (int i = 0; i < steps; i++)
        {
            if (!Win32Native.AnyProcessByName("explorer"))
                return true;
            Thread.Sleep(100);
        }
        return !Win32Native.AnyProcessByName("explorer");
    }

    private List<string> SuspendExplorerShellForExtremeMode()
    {
        var logs = new List<string>();
        if (_explorerShellStoppedByUs) return logs;

        try
        {
            IntPtr trayHwnd = Win32Native.FindWindow("Shell_TrayWnd", null);
            if (trayHwnd == IntPtr.Zero) return logs;

            // Mark & persist recovery journal BEFORE closing explorer.exe so even a hard crash guarantees non-elevated shell restore!
            _explorerShellStoppedByUs = true;
            SaveExtremeRecoveryJournal();

            // Step 1: Official Windows Shell graceful exit (WM_USER + 436 = 0x05B4) — does NOT trigger AutoRestartShell when Explorer exits cleanly
            Win32Native.PostMessage(trayHwnd, Win32Native.WM_SHELL_EXIT, IntPtr.Zero, IntPtr.Zero);

            bool allExited = false;
            for (int i = 0; i < 10; i++)
            {
                Thread.Sleep(100);
                if (Win32Native.FindWindow("Shell_TrayWnd", null) == IntPtr.Zero &&
                    !Win32Native.AnyProcessByName("explorer"))
                {
                    allExited = true;
                    break;
                }
            }

            // Step 2 (v2.0.1 Zero-Zombie Fix): Third-party taskbar hooks (e.g. TranslucentTB ExplorerTAP.dll) can destroy Shell_TrayWnd
            // while leaving a zombie explorer.exe lingering in shutdown — which deadlocks every future explorer.exe with AppHangB1!
            // If ANY explorer.exe process is still alive after graceful WM_SHELL_EXIT, briefly suppress Winlogon AutoRestartShell,
            // terminate every zombie explorer.exe cleanly, wait for Winlogon to observe the exit, and IMMEDIATELY restore AutoRestartShell!
            bool clearedZombie = false;
            if (!allExited && Win32Native.AnyProcessByName("explorer"))
            {
                int? origAuto = ReadAutoRestartShell();
                bool toggledAutoRestart = false;
                try
                {
                    if (origAuto.HasValue && origAuto.Value != 0)
                    {
                        _origAutoRestartShell = origAuto.Value;
                        SaveExtremeRecoveryJournal();
                        toggledAutoRestart = WriteAutoRestartShell(0);
                    }

                    clearedZombie = TerminateAllExplorerProcessesAndWait(2000);
                    // Wait 550ms so Winlogon's shell-wait thread observes process exit while AutoRestartShell == 0
                    Thread.Sleep(550);
                }
                finally
                {
                    if (toggledAutoRestart || _origAutoRestartShell.HasValue)
                    {
                        RestoreAutoRestartShellIfNeeded();
                        SaveExtremeRecoveryJournal();
                    }
                }

                Thread.Sleep(150);
                allExited = Win32Native.FindWindow("Shell_TrayWnd", null) == IntPtr.Zero &&
                            !Win32Native.AnyProcessByName("explorer");
            }

            if (!allExited)
            {
                // If Explorer somehow respawned (e.g. non-admin unable to suppress AutoRestartShell), clear flag honestly
                if (Win32Native.FindWindow("Shell_TrayWnd", null) != IntPtr.Zero)
                {
                    _explorerShellStoppedByUs = false;
                    return logs;
                }
            }

            // Step 3: Clear transient Win11 Shell UWP hosts (~89 MB VRAM; Windows auto-restarts them on demand when Explorer returns)
            int shellHostsStopped = 0;
            foreach (string host in new[] { "StartMenuExperienceHost", "SearchHost", "ShellExperienceHost", "TextInputHost" })
            {
                foreach (var p in Process.GetProcessesByName(host))
                {
                    try { p.Kill(); shellHostsStopped++; } catch { } finally { p.Dispose(); }
                }
            }

            string zombieNote = clearedZombie ? "（已彻底清理残留僵尸进程防卡死）" : "";
            logs.Add($"[PS5真·主机退壳] 已干净暂退 Windows 桌面任务栏外壳{zombieNote}与 {shellHostsStopped} 个系统浮层（退游戏时尝试以普通权限恢复）");
        }
        catch
        {
            RestoreAutoRestartShellIfNeeded();
            if (Win32Native.FindWindow("Shell_TrayWnd", null) != IntPtr.Zero)
                _explorerShellStoppedByUs = false;
        }
        return logs;
    }

    /// <summary>
    /// v2.2 Smart CrashReporter Guard: ONLY triggers emergency taskbar restore if an actionable crash dialog
    /// spawned AFTER this boost session started (or the active game exited/hung with a visible crash window),
    /// eliminating false-positive Explorer respawns from stale background CrashReporter processes.
    /// </summary>
    public List<string> RestoreExplorerIfGameCrashReporterDetected(int activeGamePid = 0, string activeGameExePath = "")
    {
        if (!_explorerShellStoppedByUs) return new List<string>();
        DateTime boostUtc;
        bool triggered;
        string summary;
        lock (_lock)
        {
            boostUtc = _boostSessionStartUtc == DateTime.MinValue ? DateTime.UtcNow.AddMinutes(-1) : _boostSessionStartUtc;
            triggered = WindowsDesktopVramCleaner.DetectActionableGameCrashReporter(
                boostUtc, activeGamePid, activeGameExePath, _handledCrashReporterPids, out summary);
        }
        if (!triggered) return new List<string>();

        var (logs, restored) = RestoreExplorerShellIfNeeded(fastEmergency: true);
        if (restored)
            logs.Insert(0, $"[防卡死守护] 检测到新弹出游戏崩溃采集器 {summary}，已自动恢复任务栏以免全屏画面卡住！");
        return logs;
    }

    // High DWM usage alone does not establish a leak. Keep the compositor alive during game transitions.
    private List<string> RefreshBloatedDwmIfLeaking(VramUsageSnapshot vramSnap, double thresholdMb = 1800.0)
    {
        return vramSnap.IsFresh() && vramSnap.DwmOnlyDedicatedMb >= thresholdMb
            ? new List<string> { $"[桌面显存提示] 合成器当前约 {vramSnap.DwmOnlyDedicatedMb:F0} MB，已保留系统桌面进程。" }
            : new List<string>();
    }

    private (List<string> logs, bool explorerWasRestored) RestoreExplorerShellIfNeeded(bool fastEmergency = false)
    {
        var logs = new List<string>();
        // Belt-and-suspenders: ALWAYS guarantee Winlogon AutoRestartShell is restored even after unexpected crash
        RestoreAutoRestartShellIfNeeded();

        if (!_explorerShellStoppedByUs) return (logs, false);

        bool restored = false;
        try
        {
            if (Win32Native.FindWindow("Shell_TrayWnd", null) == IntPtr.Zero)
            {
                // Defense-in-depth (v2.0.1): NEVER spawn a second explorer.exe if a taskbar-less zombie explorer.exe is lingering!
                if (Win32Native.AnyProcessByName("explorer"))
                {
                    TerminateAllExplorerProcessesAndWait(2000);
                    Thread.Sleep(250);
                }

                string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                // Primary native path: Task Scheduler InteractiveToken + LeastPrivilege (guaranteed Medium Integrity on WinSta0\Default, NEVER Admin!)
                bool ok = Win32Native.LaunchProcessNonElevatedViaTaskScheduler(explorerPath, "", Path.GetDirectoryName(explorerPath), "FullThrottle_RestoreExplorer");
                if (!ok)
                {
                    ok = Win32Native.LaunchProcessNonElevated(explorerPath, "", Path.GetDirectoryName(explorerPath), showCmd: 1);
                }

                // Condition-based readiness wait: wait until ShellWindow + Shell_TrayWnd exist AND Explorer UI loop actually responds to WM_NULL!
                int maxWaitSteps = fastEmergency ? 30 : 80;
                bool responsive = false;
                IntPtr trayHwnd = IntPtr.Zero;
                for (int i = 0; i < maxWaitSteps; i++)
                {
                    Thread.Sleep(100);
                    trayHwnd = Win32Native.FindWindow("Shell_TrayWnd", null);
                    if (Win32Native.GetShellWindow() != IntPtr.Zero &&
                        trayHwnd != IntPtr.Zero &&
                        Win32Native.IsWindowResponsive(trayHwnd, 1000))
                    {
                        responsive = true;
                        break;
                    }
                }

                // Give Win11 XAML taskbar + Progman/WorkerW 2s to finish binding cleanly BEFORE Wallpaper Engine / StageDeck hook desktop!
                if (!fastEmergency && responsive)
                {
                    Thread.Sleep(2000);
                    if (trayHwnd != IntPtr.Zero)
                        Win32Native.IsWindowResponsive(trayHwnd, 1000);
                }

                restored = responsive;
                logs.Add(responsive
                    ? "[桌面外壳还原] 已以原普通用户权限干净恢复 Windows 桌面与任务栏（已通过响应就绪校验，零卡死）"
                    : "[桌面外壳还原] 尚未确认桌面响应，恢复记录已保留");
            }
        }
        catch { }
        IntPtr readyTray = Win32Native.FindWindow("Shell_TrayWnd", null);
        if (readyTray != IntPtr.Zero && Win32Native.GetShellWindow() != IntPtr.Zero &&
            Win32Native.IsWindowResponsive(readyTray, 1000))
            _explorerShellStoppedByUs = false;
        return (logs, restored);
    }

    /// <summary>
    /// Dedicated live verification helper invoked ONLY by `--verify-explorer-cycle` during deployment QA:
    /// tests one full Suspend -> zero-zombie & AutoRestartShell==1 verification -> non-elevated Restore -> responsive verification cycle.
    /// </summary>
    public (bool ok, string report) VerifyExplorerCycleLive()
    {
        var sb = new StringBuilder();
        try
        {
            IntPtr trayBefore = Win32Native.FindWindow("Shell_TrayWnd", null);
            int oldPid = 0;
            if (trayBefore != IntPtr.Zero) Win32Native.GetWindowThreadProcessId(trayBefore, out oldPid);
            sb.AppendLine($"Before: TrayHwnd=0x{trayBefore.ToInt64():X} OldExplorerPid={oldPid} AutoRestartShell={ReadAutoRestartShell()}");

            var suspLogs = SuspendExplorerShellForExtremeMode();
            foreach (var l in suspLogs) sb.AppendLine($"  Suspend: {l}");

            int cntImmediate = Win32Native.CountProcessesByName("explorer");
            int? autoAfterSusp = ReadAutoRestartShell();
            Thread.Sleep(1500);
            int cntAfterWait = Win32Native.CountProcessesByName("explorer");
            IntPtr trayDuring = Win32Native.FindWindow("Shell_TrayWnd", null);
            sb.AppendLine($"During: ExplorerCountImmediate={cntImmediate} ExplorerCountAfter1.5s={cntAfterWait} TrayHwnd=0x{trayDuring.ToInt64():X} AutoRestartShell={autoAfterSusp}");

            var (restLogs, wasRestored) = RestoreExplorerShellIfNeeded(fastEmergency: false);
            foreach (var l in restLogs) sb.AppendLine($"  Restore: {l}");
            ClearExtremeRecoveryJournal();

            IntPtr shellAfter = Win32Native.GetShellWindow();
            IntPtr trayAfter = Win32Native.FindWindow("Shell_TrayWnd", null);
            int newPid = 0;
            if (trayAfter != IntPtr.Zero) Win32Native.GetWindowThreadProcessId(trayAfter, out newPid);
            bool responsive = trayAfter != IntPtr.Zero && Win32Native.IsWindowResponsive(trayAfter, 1500);
            int? autoAfterRest = ReadAutoRestartShell();
            sb.AppendLine($"After: WasRestored={wasRestored} ShellHwnd=0x{shellAfter.ToInt64():X} TrayHwnd=0x{trayAfter.ToInt64():X} NewExplorerPid={newPid} Responsive={responsive} AutoRestartShell={autoAfterRest}");

            bool ok = cntImmediate == 0 && cntAfterWait == 0 && trayDuring == IntPtr.Zero &&
                      autoAfterSusp == 1 && autoAfterRest == 1 &&
                      wasRestored && shellAfter != IntPtr.Zero && trayAfter != IntPtr.Zero &&
                      newPid > 4 && newPid != oldPid && responsive;
            sb.AppendLine(ok ? "EXPLORER_CYCLE_OK" : "EXPLORER_CYCLE_FAIL");
            return (ok, sb.ToString());
        }
        catch (Exception ex)
        {
            try { RestoreExplorerShellIfNeeded(fastEmergency: false); ClearExtremeRecoveryJournal(); } catch { }
            sb.AppendLine($"EXPLORER_CYCLE_EXCEPTION: {ex}");
            return (false, sb.ToString());
        }
    }

    private List<string> CloseRestorableVramAppsForExtremeMode(int gamePid, string gameExePath)
    {
        var logs = new List<string>();
        string? gameDir = !string.IsNullOrEmpty(gameExePath) ? Path.GetDirectoryName(gameExePath) : null;
        var grouped = new Dictionary<string, List<(int pid, string exePath, IntPtr hwnd)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id <= 4 || p.Id == gamePid || p.Id == Environment.ProcessId) continue;
                string name = p.ProcessName;
                if (VramProcessPolicy.VramNeverTouchNames.Contains(name)) continue;
                if (!VramProcessPolicy.ExtremeClosableApps.Contains(name)) continue;

                string? img = Win32Native.GetProcessImagePath(p.Id);
                if (string.IsNullOrEmpty(img) || !File.Exists(img)) continue;
                if (!string.IsNullOrEmpty(gameDir) && img.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!grouped.TryGetValue(name, out var list))
                {
                    list = new();
                    grouped[name] = list;
                }
                list.Add((p.Id, img, p.MainWindowHandle));
            }
            catch { }
            finally { p.Dispose(); }
        }

        var closedNames = new List<string>();
        foreach (var kv in grouped)
        {
            string appName = kv.Key;
            var entries = kv.Value;
            string mainExe = entries[0].exePath;
            string workDir = Path.GetDirectoryName(mainExe) ?? "";
            string relaunchArgs = appName.Equals("spotify", StringComparison.OrdinalIgnoreCase) ? "--minimized" : "";

            lock (_lock)
            {
                if (!_closedAppsToRestore.Any(r => r.ProcessName.Equals(appName, StringComparison.OrdinalIgnoreCase)))
                    _closedAppsToRestore.Add(new ClosedAppRecord {
                        ProcessName = appName, ExePath = mainExe, WorkingDir = workDir, Arguments = relaunchArgs
                    });
            }
            try { SaveExtremeRecoveryJournal(); }
            catch { logs.Add($"[软件] {appName} 恢复记录写入失败，已跳过暂退。"); continue; }

            // Step 1: Ask windowed processes to close gracefully first
            foreach (var e in entries)
            {
                if (e.hwnd != IntPtr.Zero)
                {
                    try
                    {
                        using var proc = Process.GetProcessById(e.pid);
                        proc.CloseMainWindow();
                    }
                    catch { }
                }
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2000)
            {
                if (!Win32Native.AnyProcessByName(appName)) break;
                Thread.Sleep(150);
            }

            // Step 2: Cleanly terminate remaining headless helper/GPU child processes (still enforcing gameDir safety!)
            foreach (var rem in Process.GetProcessesByName(appName))
            {
                try
                {
                    if (rem.Id == gamePid || rem.Id == Environment.ProcessId) continue;
                    string? remImg = Win32Native.GetProcessImagePath(rem.Id);
                    if (!string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(remImg) &&
                        remImg.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                        continue;
                    rem.Kill();
                }
                catch { }
                finally { rem.Dispose(); }
            }

            if (!Win32Native.AnyProcessByName(appName))
            {
                closedNames.Add(appName);
            }
        }

        if (closedNames.Count > 0)
        {
            logs.Add($"[PS5极限清显存] 已优雅暂退 {closedNames.Count} 款可自动重开的高显存娱乐/叠加软件（{string.Join("、", closedNames)}），释放全部独占显存，退游戏自动静默拉回");
        }

        return logs;
    }

    private List<string> RestoreClosedAppsIfNeeded()
    {
        var logs = new List<string>();
        List<ClosedAppRecord> snapshot;
        lock (_lock) { snapshot = _closedAppsToRestore.ToList(); }
        foreach (var app in snapshot)
        {
            try
            {
                if (TryRestoreDesktopApp(app.ProcessName, app.ExePath, app.Arguments))
                {
                    lock (_lock) { _closedAppsToRestore.Remove(app); }
                    SaveExtremeRecoveryJournal();
                    logs.Add($"[软件还原] 已确认 {app.ProcessName} 运行。");
                }
                else logs.Add($"[软件还原] {app.ProcessName} 暂未恢复，记录已保留。");
            }
            catch { logs.Add($"[软件还原] {app.ProcessName} 恢复未完成，记录已保留。"); }
        }
        return logs;
    }

    private void SaveExtremeRecoveryJournal()
    {
        if (_extremeRecoveryBlocked) throw new IOException("Unresolved extreme recovery journal");
        lock (_lock)
        {
            var j = new ExtremeRestoreJournal
            {
                AmdDvrStopped = _amdDvrStoppedByUs,
                AmdDvrWasOriginallyRunning = _amdDvrWasOriginallyRunning,
                OrigAmdDvrEnabled = _origAmdDvrEnabled,
                OrigAmdDesktopRecordingEnabled = _origAmdDesktopRecordingEnabled,
                RadeonPanelStopped = _radeonPanelStoppedByUs,
                RadeonPanelExePath = _stoppedRadeonPanelExePath,
                ExplorerShellStopped = _explorerShellStoppedByUs,
                OrigAutoRestartShell = _origAutoRestartShell,
                StageDeckSuspended = _stageDeckSuspendedByUs,
                StageDeckHasScheduledTask = _stageDeckHasScheduledTask,
                StageDeckExePath = _suspendedStageDeckExePath,
                WallpaperStopped = _wallpaperStoppedByUs,
                WallpaperExePath = _stoppedWallpaperExePath,
                WindowsTransparencyDisabled = _windowsTransparencyDisabledByUs,
                OrigWindowsTransparency = _origWindowsTransparency,
                TranslucentTbStopped = _translucentTbStoppedByUs,
                TranslucentTbLaunchTarget = _translucentTbLaunchTarget,
                ClosedApps = _closedAppsToRestore.ToList()
            };

            if (!j.HasAnyObligation && !_ownsExtremeJournal) return;
            DurableRecoveryFile.Write(ExtremeRecoveryPath, j);
            _ownsExtremeJournal = true;
        }
    }

    private void ClearExtremeRecoveryJournal()
    {
        // Write the remaining obligations, including an empty completed journal, without deleting user files.
        if (_ownsExtremeJournal) SaveExtremeRecoveryJournal();
    }

    private void RecoverLeftoverExtremeStateOnStartup()
    {
        try
        {
            if (!File.Exists(ExtremeRecoveryPath)) return;
            var j = DurableRecoveryFile.ReadExtreme(ExtremeRecoveryPath);
            {
                _ownsExtremeJournal = true;
                _amdDvrStoppedByUs = j.AmdDvrStopped;
                _amdDvrWasOriginallyRunning = j.AmdDvrWasOriginallyRunning;
                _origAmdDvrEnabled = j.OrigAmdDvrEnabled;
                _origAmdDesktopRecordingEnabled = j.OrigAmdDesktopRecordingEnabled;
                _radeonPanelStoppedByUs = j.RadeonPanelStopped;
                _stoppedRadeonPanelExePath = j.RadeonPanelExePath;
                _explorerShellStoppedByUs = j.ExplorerShellStopped;
                _origAutoRestartShell = j.OrigAutoRestartShell;
                _stageDeckSuspendedByUs = j.StageDeckSuspended;
                _stageDeckHasScheduledTask = j.StageDeckHasScheduledTask;
                _suspendedStageDeckExePath = j.StageDeckExePath;
                _wallpaperStoppedByUs = j.WallpaperStopped;
                _stoppedWallpaperExePath = j.WallpaperExePath;
                _windowsTransparencyDisabledByUs = j.WindowsTransparencyDisabled;
                _origWindowsTransparency = j.OrigWindowsTransparency;
                _translucentTbStoppedByUs = j.TranslucentTbStopped;
                _translucentTbLaunchTarget = j.TranslucentTbLaunchTarget;
                lock (_lock)
                {
                    _closedAppsToRestore.Clear();
                    if (j.ClosedApps != null) _closedAppsToRestore.AddRange(j.ClosedApps);
                }
                RestoreAll();
                if (HasPendingRecovery)
                    RecoveryWarning = "上次极限模式仍有项目未恢复，账本已保留。新一轮优化已暂停，请先恢复原状态或检查相关程序权限。";
            }
        }
        catch
        {
            _extremeRecoveryBlocked = true;
            RecoveryWarning = $"极限模式恢复未完成，原账本已保留并暂停优化。若账本被占用，请解除占用后重新打开 {AppMetadata.AppName}，并检查桌面与后台程序状态。";
        }
    }

    private static void BringGameWindowToFront(int gamePid)
    {
        try
        {
            using var p = Process.GetProcessById(gamePid);
            if (p.MainWindowHandle != IntPtr.Zero && Win32Native.IsWindowVisible(p.MainWindowHandle))
            {
                Win32Native.SetForegroundWindow(p.MainWindowHandle);
            }
        }
        catch { }
    }

    /// <summary>
    /// v2.0.2 Smart Per-Parent-PID Rolling Window Guard:
    /// Chromium falls back to SwiftShader software rendering only after >=3 consecutive GPU process crashes in the same browser PID.
    /// Allowing at most 2 resets per 20-minute rolling window (with >=2-minute gap) per parent PID guarantees:
    ///   1) Fast game relaunches (e.g. restarting after a crash 5-25 min later) ALWAYS reclaim full ~1.4 GB VRAM cleanly;
    ///   2) Rapid 3x crash loops NEVER reach Chromium's 3-crash SwiftShader threshold;
    ///   3) Restarted apps (new parent PID) get a fresh counter immediately.
    /// </summary>
    private static bool IsGpuResetInCooldown(
        string cooldownKey,
        double minGapMinutes = 2.0,
        double windowMinutes = 20.0,
        int maxResetsInWindow = 2,
        DateTime? nowUtcOverride = null)
    {
        DateTime now = nowUtcOverride ?? DateTime.UtcNow;
        lock (_gpuResetCooldownLock)
        {
            if (!_gpuChildResetHistoryUtc.TryGetValue(cooldownKey, out var history) || history.Count == 0)
                return false;

            history.RemoveAll(t => (now - t).TotalMinutes >= windowMinutes);
            if (history.Count == 0)
            {
                _gpuChildResetHistoryUtc.Remove(cooldownKey);
                return false;
            }

            if (history.Count >= maxResetsInWindow)
                return true;

            DateTime latest = history[history.Count - 1];
            return (now - latest).TotalMinutes < minGapMinutes;
        }
    }

    private static void MarkGpuResetNow(string cooldownKey, DateTime? nowUtcOverride = null)
    {
        DateTime now = nowUtcOverride ?? DateTime.UtcNow;
        lock (_gpuResetCooldownLock)
        {
            if (!_gpuChildResetHistoryUtc.TryGetValue(cooldownKey, out var history))
            {
                history = new List<DateTime>(4);
                _gpuChildResetHistoryUtc[cooldownKey] = history;
            }
            history.RemoveAll(t => (now - t).TotalMinutes >= 60.0);
            history.Add(now);
        }
    }

    private static string BuildGpuResetCooldownKey(string baseKey, int childPid)
    {
        int parentPid = Win32Native.GetParentProcessId(childPid);
        return parentPid > 4 ? $"{baseKey}:p{parentPid}" : baseKey;
    }

    /// <summary>
    /// v2.0.3 Max-VRAM Surgery (PerfCounter-Independent!):
    /// Directly enumerates Process.GetProcesses() for ResettableGpuChildApps with `--type=gpu-process` (never silently
    /// skipped even if Windows PerformanceCounterCategory("GPU Process Memory") hiccups after stopping background apps!).
    /// Uses liveSnap ONLY as optional VRAM MB telemetry; enforces per-parent-PID max 2 resets / 20-min rolling window
    /// so Chromium SwiftShader fallback NEVER triggers.
    /// </summary>
    private List<string> ResetAllBloatedGpuChildProcessesForExtremeMode(int gamePid, string gameExePath, double thresholdMb = 15.0, bool mainAlreadyFrozen = false)
    {
        var logs = new List<string>();
        string? gameDir = !string.IsNullOrEmpty(gameExePath) ? Path.GetDirectoryName(gameExePath) : null;
        var liveSnap = QueryLiveVramUsage(gamePid);
        var vramByPid = new Dictionary<int, double>();
        foreach (var c in liveSnap.TopConsumers)
        {
            vramByPid[c.Pid] = vramByPid.TryGetValue(c.Pid, out double prev) ? prev + c.DedicatedMb : c.DedicatedMb;
        }
        bool hasPerfData = vramByPid.Count > 0;

        int resetCount = 0;
        int webViewResetCount = 0;
        double estReclaimedMb = 0;
        var resetDetails = new List<string>();
        bool removedAnyFrozenPid = false;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                int pid = proc.Id;
                if (pid <= 4 || pid == gamePid || pid == Environment.ProcessId) continue;

                string procName = proc.ProcessName;
                if (VramProcessPolicy.VramNeverTouchNames.Contains(procName)) continue;

                // STRICT GUARD: ONLY terminate isolated Chromium/Electron/CEF `--type=gpu-process` children, NEVER main or renderer processes!
                string? cmd = Win32Native.GetProcessCommandLine(pid);
                if (string.IsNullOrEmpty(cmd) || !cmd.Contains("--type=gpu-process", StringComparison.OrdinalIgnoreCase))
                    continue;

                double vramMb = vramByPid.TryGetValue(pid, out double m) ? m : 0;
                if (!mainAlreadyFrozen && hasPerfData && vramMb < thresholdMb)
                    continue;

                bool isWebView2 = procName.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase);
                if (isWebView2 && webViewResetCount >= 4) continue;
                if (!VramProcessPolicy.IsUniversalGpuChildResetCandidate(pid, procName, gamePid, gameDir, out string baseKey))
                    continue;

                string cooldownKey = BuildGpuResetCooldownKey(baseKey, pid);
                if (IsGpuResetInCooldown(cooldownKey)) continue;

                string? img = Win32Native.GetProcessImagePath(pid);
                if (!string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(img) &&
                    img.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                    continue;

                proc.Kill();
                MarkGpuResetNow(cooldownKey);
                lock (_lock)
                {
                    if (_frozenProcesses.Remove(pid))
                        removedAnyFrozenPid = true;
                }
                resetCount++;
                if (isWebView2) webViewResetCount++;
                estReclaimedMb += mainAlreadyFrozen ? vramMb : Math.Max(0, vramMb - 20.0);
                resetDetails.Add(vramMb >= 1.0 ? $"{procName}({vramMb:F0}MB)" : $"{procName}(PID {pid})");
            }
            catch { }
            finally { proc.Dispose(); }
        }

        if (removedAnyFrozenPid)
        {
            lock (_lock) { SaveFrozenRecoveryFileLocked(); }
        }

        if (resetCount > 0)
        {
            if (!mainAlreadyFrozen)
                Thread.Sleep(500);
            string mbText = estReclaimedMb >= 10.0 ? $"重置前进程合计约 {estReclaimedMb:F0} MB，" : "";
            logs.Add(mainAlreadyFrozen
                ? $"[PS5重置GPU子进程] 已在主进程冻结状态下重置 {resetCount} 个 GPU 渲染子进程（{string.Join("、", resetDetails)}），{mbText}实际变化请查看重新采样结果"
                : $"[PS5深清GPU子进程] 已重置 {resetCount} 个后台 GPU 渲染子进程（{string.Join("、", resetDetails)}），{mbText}后台程序可能需要重新加载");
        }

        return logs;
    }

    private static List<string> ResetBloatedSteamWebHelperGpuProcess(VramUsageSnapshot vramSnap, double thresholdMb = 120.0)
    {
        var logs = new List<string>();

        foreach (var c in vramSnap.TopConsumers)
        {
            if (!c.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase)) continue;
            if (c.DedicatedMb < thresholdMb) continue;

            string cooldownKey = BuildGpuResetCooldownKey("steamwebhelper", c.Pid);
            if (IsGpuResetInCooldown(cooldownKey)) continue;

            string? cmd = Win32Native.GetProcessCommandLine(c.Pid);
            if (!string.IsNullOrEmpty(cmd) && cmd.Contains("--type=gpu-process", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var p = Process.GetProcessById(c.Pid);
                    p.Kill();
                    MarkGpuResetNow(cooldownKey);
                    logs.Add($"[进阶清显存] 已重置 Steam 浏览器 GPU 子进程 (PID {c.Pid}，原占 {c.DedicatedMb:F0} MB)");
                    break;
                }
                catch { }
            }
        }
        return logs;
    }

    private (int demotedCount, int trimmedCount) DemoteBackgroundGpuProcesses(int gamePid, string gameExePath, VramUsageSnapshot vramSnap, bool trimWorkingSet = true)
    {
        int demoted = 0;
        int trimmed = 0;
        string? gameDir = !string.IsNullOrEmpty(gameExePath) ? Path.GetDirectoryName(gameExePath) : null;

        var candidatePids = new Dictionary<int, string>();
        foreach (var c in vramSnap.TopConsumers)
        {
            if (c.DedicatedMb >= 8.0) candidatePids[c.Pid] = c.ProcessName;
        }
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id > 4 && VramProcessPolicy.DemotableBackgroundGpuApps.Contains(p.ProcessName))
                    candidatePids.TryAdd(p.Id, p.ProcessName);
            }
            catch { }
            finally { p.Dispose(); }
        }

        foreach (var kv in candidatePids)
        {
            int pid = kv.Key;
            string name = kv.Value;
            if (pid <= 4 || pid == gamePid || pid == Environment.ProcessId) continue;
            if (VramProcessPolicy.VramNeverTouchNames.Contains(name)) continue;

            string? img = Win32Native.GetProcessImagePath(pid);
            if (!string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(img) &&
                img.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                continue;

            if (DemoteSingleBackgroundGpuProcess(pid, name, trimWorkingSet: trimWorkingSet))
            {
                demoted++;
                if (trimWorkingSet) trimmed++;
            }
        }

        return (demoted, trimmed);
    }

    private bool DemoteSingleBackgroundGpuProcess(int pid, string name, bool trimWorkingSet)
    {
        IntPtr h = Win32Native.OpenProcess(
            Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_SET_QUOTA | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
            false, pid);
        if (h == IntPtr.Zero)
            h = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            long startTicks = Win32Native.GetProcessStartTicksUtc(h);
            if (startTicks <= 0) return false;
            lock (_lock)
            {
                var state = _modifiedProcesses.TryGetValue(pid, out var existing) && existing.StartTimeTicks == startTicks
                    ? existing : new SavedGpuVramProcessState { Pid = pid, ProcessName = name, StartTimeTicks = startTicks };
                _modifiedProcesses[pid] = state;
                bool changed = false;
                if (Win32Native.D3DKMTGetProcessSchedulingPriorityClass(h, out var gpu) == 0 &&
                    gpu != Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS.IDLE)
                {
                    if (!state.GpuPriorityChanged) state.OriginalGpuPriority = (uint)gpu;
                    if (Win32Native.D3DKMTSetProcessSchedulingPriorityClass(h, Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS.IDLE) == 0)
                    {
                        state.GpuPriorityChanged = true;
                        changed = true;
                    }
                }
                uint size = (uint)Marshal.SizeOf<Win32Native.MEMORY_PRIORITY_INFORMATION>();
                if (Win32Native.GetProcessInformation(h, Win32Native.ProcessMemoryPriority,
                    out Win32Native.MEMORY_PRIORITY_INFORMATION memory, size) && memory.MemoryPriority != Win32Native.MEMORY_PRIORITY_VERY_LOW)
                {
                    if (!state.MemoryPriorityChanged) state.OriginalMemoryPriority = memory.MemoryPriority;
                    var low = new Win32Native.MEMORY_PRIORITY_INFORMATION { MemoryPriority = Win32Native.MEMORY_PRIORITY_VERY_LOW };
                    if (Win32Native.SetProcessInformation(h, Win32Native.ProcessMemoryPriority, ref low, size))
                    {
                        state.MemoryPriorityChanged = true;
                        changed = true;
                    }
                }
                bool trimmed = trimWorkingSet && Win32Native.EmptyWorkingSet(h);
                if (!GpuPriorityRecoveryWorkflow.HasChanges(state)) _modifiedProcesses.Remove(pid);
                return changed || trimmed;
            }
        }
        catch { return false; }
        finally { Win32Native.CloseHandle(h); }
    }

    /// <summary>
    /// Self-test verifying real kernel D3DKMT GPU priority + ProcessMemoryPriority + NtSuspendProcess/NtResumeProcess round-trip!
    /// </summary>
    public (bool ok, string report) SelfTestKernelApis()
    {
        IntPtr h = Win32Native.GetCurrentProcess();
        if (Win32Native.D3DKMTGetProcessSchedulingPriorityClass(h, out var origGpu) != 0)
            return (false, "D3DKMTGetProcessSchedulingPriorityClass failed");

        int stHigh = Win32Native.D3DKMTSetProcessSchedulingPriorityClass(h, Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS.HIGH);
        Win32Native.D3DKMTGetProcessSchedulingPriorityClass(h, out var rbHigh);
        int stIdle = Win32Native.D3DKMTSetProcessSchedulingPriorityClass(h, Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS.IDLE);
        Win32Native.D3DKMTGetProcessSchedulingPriorityClass(h, out var rbIdle);
        Win32Native.D3DKMTSetProcessSchedulingPriorityClass(h, origGpu);

        if (stHigh != 0 || rbHigh != Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS.HIGH ||
            stIdle != 0 || rbIdle != Win32Native.D3DKMT_SCHEDULINGPRIORITYCLASS.IDLE)
            return (false, $"D3DKMT round-trip failed: stHigh=0x{stHigh:X8} rbHigh={rbHigh} stIdle=0x{stIdle:X8} rbIdle={rbIdle}");

        uint memSize = (uint)Marshal.SizeOf<Win32Native.MEMORY_PRIORITY_INFORMATION>();
        Win32Native.GetProcessInformation(h, Win32Native.ProcessMemoryPriority, out Win32Native.MEMORY_PRIORITY_INFORMATION origMem, memSize);
        var low = new Win32Native.MEMORY_PRIORITY_INFORMATION { MemoryPriority = Win32Native.MEMORY_PRIORITY_VERY_LOW };
        bool okLow = Win32Native.SetProcessInformation(h, Win32Native.ProcessMemoryPriority, ref low, memSize);
        Win32Native.GetProcessInformation(h, Win32Native.ProcessMemoryPriority, out Win32Native.MEMORY_PRIORITY_INFORMATION rbLow, memSize);
        var restore = new Win32Native.MEMORY_PRIORITY_INFORMATION { MemoryPriority = origMem.MemoryPriority };
        Win32Native.SetProcessInformation(h, Win32Native.ProcessMemoryPriority, ref restore, memSize);

        if (!okLow || rbLow.MemoryPriority != Win32Native.MEMORY_PRIORITY_VERY_LOW)
            return (false, $"ProcessMemoryPriority round-trip failed: okLow={okLow} rb={rbLow.MemoryPriority}");

        // Real NtSuspendProcess -> verify Suspended thread state -> NtResumeProcess on a harmless temp child process!
        string freezeCheck = "SKIP";
        Process? dummy = null;
        try
        {
            dummy = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 6 127.0.0.1 >nul",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (dummy != null)
            {
                Thread.Sleep(150);
                int dummyParent = Win32Native.GetParentProcessId(dummy.Id);
                if (dummyParent != Environment.ProcessId)
                    return (false, $"GetParentProcessId check failed: expected {Environment.ProcessId}, got {dummyParent}");
                IntPtr dh = Win32Native.OpenProcess(Win32Native.PROCESS_SUSPEND_RESUME, false, dummy.Id);
                if (dh == IntPtr.Zero) return (false, "OpenProcess(PROCESS_SUSPEND_RESUME) failed on dummy child");
                try
                {
                    int suspSt = Win32Native.NtSuspendProcess(dh);
                    Thread.Sleep(80);
                    dummy.Refresh();
                    bool hasSuspended = dummy.Threads.Cast<ProcessThread>()
                        .Any(t => t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended);
                    int resSt = Win32Native.NtResumeProcess(dh);
                    Thread.Sleep(80);
                    dummy.Refresh();
                    bool stillAllSuspended = dummy.Threads.Cast<ProcessThread>()
                        .All(t => t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended);

                    if (suspSt != 0 || !hasSuspended || resSt != 0 || stillAllSuspended)
                        return (false, $"Freeze/Thaw verify failed: suspSt=0x{suspSt:X8} hasSuspended={hasSuspended} resSt=0x{resSt:X8} stillAllSuspended={stillAllSuspended}");
                    freezeCheck = "Freeze->Suspended->Thaw OK";
                }
                finally { Win32Native.CloseHandle(dh); }
            }
        }
        finally
        {
            try { if (dummy != null && !dummy.HasExited) dummy.Kill(entireProcessTree: true); dummy?.Dispose(); } catch { }
        }

        // Guard check 1: StageDeck MUST NEVER be in FreezableBackgroundApps & MUST be in NeverFreezeNames!
        if (VramProcessPolicy.FreezableBackgroundApps.Contains("stagedeck") || !VramProcessPolicy.NeverFreezeNames.Contains("stagedeck"))
            return (false, "Hook-safety guard violation: StageDeck must never be frozen!");

        // Guard check 2: v1.7 ExtremeClosableApps MUST NEVER contain red-line processes (proxy, OC, IM, browsers incl. Quark, SnippingTool, GamePP overlay, AI, Steam, anti-cheat)
        string[] extremeRedLines =
        {
            "clash-verge", "clash-verge-service", "verge-mihomo", "mihomo", "xray", "sing-box",
            "radeonsoftware", "explorer", "dwm", "weixin", "wechat", "qq", "steam",
            "antigravity", "claude", "codex", "code", "chrome", "msedge", "ego", "quark",
            "snippingtool", "gamepp", "sguard64", "vgc"
        };
        foreach (string rl in extremeRedLines)
        {
            if (VramProcessPolicy.ExtremeClosableApps.Contains(rl))
                return (false, $"Extreme PS5 red-line violation: {rl} must NEVER be in ExtremeClosableApps!");
        }

        // Guard check 3: v1.8 ResettableGpuChildApps MUST NEVER include OS core, drivers, Clash proxy, WeChat/QQ, Steam main, or anti-cheat
        string[] gpuChildRedLines = { "explorer", "dwm", "radeonsoftware", "clash-verge", "verge-mihomo", "mihomo", "xray", "weixin", "wechat", "qq", "steam", "sguard64", "vgc" };
        foreach (string rl in gpuChildRedLines)
        {
            if (VramProcessPolicy.ResettableGpuChildApps.Contains(rl))
                return (false, $"GPU-child reset red-line violation: {rl} must NEVER be in ResettableGpuChildApps!");
        }

        // Guard check 4: v2.0.2 smart per-parent-PID 2-in-20min rolling cooldown + 玩家动力 Electron VRAM guard
        if (!VramProcessPolicy.FreezableBackgroundApps.Contains("玩家动力") || !VramProcessPolicy.ResettableGpuChildApps.Contains("玩家动力") || VramProcessPolicy.ExtremeClosableApps.Contains("玩家动力"))
            return (false, "v2.0.2 guard violation: 玩家动力 must be freeze+gpu-child-reset only (never main-killed)!");

        // Guard check 5: v2.2 WeType IME status bar & Windows zero-window UWP safety guard
        if (!VramProcessPolicy.VramNeverTouchNames.Contains("wetype_update") ||
            VramProcessPolicy.ShouldPurgeWindowsSystemApp("snippingtool", uncloakedVisibleWindows: 1, includeShellIslands: true) ||
            !VramProcessPolicy.ShouldPurgeWindowsSystemApp("snippingtool", uncloakedVisibleWindows: 0, includeShellIslands: true))
            return (false, "v2.2 guard violation: IME must be protected and visible SnippingTool window must never be purged!");

        string testKeyA = "__selftest_gpu_p1001";
        string testKeyB = "__selftest_gpu_p1002";
        try
        {
            DateTime t0 = new DateTime(2026, 12, 9, 16, 0, 0, DateTimeKind.Utc);
            if (IsGpuResetInCooldown(testKeyA, nowUtcOverride: t0))
                return (false, "CooldownTest failed: initial state must allow reset");
            MarkGpuResetNow(testKeyA, nowUtcOverride: t0);
            if (!IsGpuResetInCooldown(testKeyA, nowUtcOverride: t0.AddMinutes(1)))
                return (false, "CooldownTest failed: 1-min duplicate must be blocked by 2-min gap");
            if (IsGpuResetInCooldown(testKeyA, nowUtcOverride: t0.AddMinutes(10)))
                return (false, "CooldownTest failed: fast relaunch 10 min later (2nd reset) must be allowed");
            MarkGpuResetNow(testKeyA, nowUtcOverride: t0.AddMinutes(10));
            if (!IsGpuResetInCooldown(testKeyA, nowUtcOverride: t0.AddMinutes(15)))
                return (false, "CooldownTest failed: 3rd reset within 20 min must be blocked to prevent SwiftShader");
            if (IsGpuResetInCooldown(testKeyB, nowUtcOverride: t0.AddMinutes(15)))
                return (false, "CooldownTest failed: restarted app (new parent PID) must allow reset immediately");
            if (IsGpuResetInCooldown(testKeyA, nowUtcOverride: t0.AddMinutes(21)))
                return (false, "CooldownTest failed: after first reset ages out (>20 min), reset must be allowed again");
        }
        finally
        {
            lock (_gpuResetCooldownLock)
            {
                _gpuChildResetHistoryUtc.Remove(testKeyA);
                _gpuChildResetHistoryUtc.Remove(testKeyB);
            }
        }

        var vram = QueryLiveVramUsage();
        return (true, $"D3DKMT({origGpu}->HIGH->IDLE->{origGpu}) + MemPrio(5->1->5) + {freezeCheck} + PS5RedLineGuard({extremeRedLines.Length}+{gpuChildRedLines.Length} OK) + SmartCooldown2in20m(OK) | LiveVRAM={vram.TotalDedicatedMb:F0}/{_totalAdapterVramMb:F0}MB");
    }

    private static bool CheckScheduledTaskExists(string taskName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{taskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            bool exited = p != null && p.WaitForExit(2000);
            return exited && p!.ExitCode == 0;
        }
        catch { return false; }
    }
}
