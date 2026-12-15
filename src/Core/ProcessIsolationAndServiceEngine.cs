using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode.Core;

public sealed class ProcessIsolationAndServiceEngine
{
    private readonly CpuTopologyInfo _topology;
    private readonly Dictionary<int, SavedProcessState> _isolatedProcesses = new();
    private readonly List<string> _stoppedServices = new();
    private string? _pausedWallpaperExePath;
    private readonly object _lock = new();

    // CPU sampling state for surgical real-time hog detection (ONLY throttle active CPU thieves!)
    private Dictionary<int, TimeSpan> _prevCpuSample = new();
    private DateTime _prevCpuSampleTime = DateTime.MinValue;

    // STRICTLY HANDS-OFF WHITELIST:
    // 1. OS core, audio, input, security, GPU drivers
    // 2. ALL anti-cheat processes (0 ban risk)
    // 3. ALL GAME LAUNCHERS (CRITICAL: throttling any launcher causes spawned games to INHERIT E-cores + EcoQoS!)
    private static readonly HashSet<string> NeverTouchNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // OS & Shell & Input & Audio
        "system", "idle", "registry", "smss", "csrss", "wininit", "services", "lsass", "svchost",
        "winlogon", "dwm", "fontdrvhost", "sihost", "ctfmon", "explorer", "taskhostw", "runtimebroker",
        "audiodg", "conhost", "dllhost", "wmiprvse", "spoolsv", "securityhealthservice", "msmpeng",
        "textinputhost", "wetype_server", "wetype_renderer", "chsimetool", "hipsdaemon", "hipstray",
        // GPU & Hardware Drivers
        "radeonsoftware", "amdrsserv", "amdrssrcext", "amdow", "amddvr", "atiesrxx", "atieclxx",
        "nvcontainer", "nvdisplay.container", "nvidia share", "igfxem",
        // Anti-Cheat (STRICTLY HANDS OFF)
        "sguard64", "sguardsvc64", "ace-tray", "ace-base", "tenprotect", "taslogin",
        "vgc", "vgtray", "easyanticheat", "easyanticheat_eos", "beservice", "bedaisy",
        "faceitservice", "punkbuster", "pnkbstra", "pnkbstrb", "nprotect", "gameguard",
        // ALL Game Launchers & Platforms (NEVER touch — prevents child game E-core inheritance!)
        "launcher_main", "launcher", "krlauncher", "wuthering waves", "client-win64-shipping",
        "steam", "steamservice", "steamwebhelper", "gameoverlayui",
        "wegame", "rail", "tgp_daemon", "tgp_browser", "crossproxy",
        "epicgameslauncher", "epicwebhelper", "battle.net", "agent",
        "riotclientservices", "riotclientux", "riotclientuxrender",
        "eadesktop", "eabackgroundservice", "upc", "galaxyclient", "xboxpcapp",
        // Voice Chat (prevent mic stutter)
        "discord", "kook", "yy", "teamspeak", "ts3client_win64",
        // Self & RTSS PS5 OSD providers
        "game--", "fullthrottlegamemode",
        "rtss", "rtsshooksloader64", "rtssencoder", "msiafterburner",
        "presentmon", "presentmondataprovider", "presentmon-2.3.1-x64-dlss4", "presentmon-2.3.1-x64", "lhmdataprovider"
    };

    // Pure non-launcher background apps eligible for surgical E-core isolation ONLY when actually burning CPU
    private static readonly HashSet<string> EligibleBackgroundThieves = new(StringComparer.OrdinalIgnoreCase)
    {
        "wallpaperui", "chrome", "msedge", "firefox", "brave", "opera", "msedgewebview2", "360chrome", "qqbrowser",
        "mumunxmain", "mumunxservice", "mumuvmmheadless", "nemuheadless", "todesk", "sunloginclient",
        "wechat", "weixin", "qq", "tim", "dingtalk", "feishu", "telegram", "cloudmusic", "qqmusic",
        "onedrive", "searchindexer", "searchprotocolhost", "searchfilterhost", "tiworker",
        "gamepp", "stagedeck", "antigravity", "language_server", "code", "node", "python", "pythonw",
        "powershell", "pwsh", "ego", "spotify", "claude", "chatgpt"
    };

    private static readonly string[] SafeMaintenanceServices = { "WSearch", "SysMain", "BITS" };

    public bool HasPendingRecovery { get { lock (_lock) return _isolatedProcesses.Count > 0 || _stoppedServices.Count > 0 || _pausedWallpaperExePath != null; } }
    public bool HasProcessIsolationPending { get { lock (_lock) return _isolatedProcesses.Count > 0; } }

    public int IsolatedCount { get { lock (_lock) return _isolatedProcesses.Count; } }

    public static bool IsNeverTouch(string processName) => NeverTouchNames.Contains(processName);

    public ProcessIsolationAndServiceEngine(CpuTopologyInfo topology)
    {
        _topology = topology;
    }

    public List<string> ActivateForGame(int gamePid, string gameExePath, AppConfig config, bool isAdmin, BoostMode activeMode = BoostMode.Normal, bool dryRunExternalApps = false)
    {
        var logs = new List<string>();
        Win32Native.TryEnablePrivilege(Win32Native.SE_DEBUG_NAME);

        // 1. Bind game to High-Performance GPU in Windows DirectX Graphics Preferences (if not already handled by GpuVramEngine)
        if (config.BindGameToHighPerfGpu && !config.BoostGameGpuVramPriority && !string.IsNullOrWhiteSpace(gameExePath) && File.Exists(gameExePath))
        {
            if (BindExeToHighPerformanceGpu(gameExePath))
                logs.Add($"已绑定高性能独显: {Path.GetFileName(gameExePath)}");
        }

        // 2. Optional safe EcoQoS unlock on game process (handled by GpuVramEngine when BoostGameGpuVramPriority=true)
        if (config.BoostGameProcessPrioritySafe && !config.BoostGameGpuVramPriority && gamePid > 0)
        {
            logs.Add(TryBoostGameProcessSafely(gamePid));
        }

        // 3. Fallback Wallpaper Engine pause ONLY if deep VRAM unload (-control stop) is turned off
        bool isExtreme = activeMode == BoostMode.ExtremePs5;
        bool handledByVramUnload = (config.ReclaimBackgroundVramOnGameStart && config.UnloadWallpaperForVram) || isExtreme;
        if (!dryRunExternalApps && !handledByVramUnload && (config.PauseWallpaperEngine || config.CloseWallpaperBrowseUi))
        {
            logs.AddRange(HandleWallpaperEngine(config.PauseWallpaperEngine, config.CloseWallpaperBrowseUi));
        }

        // 4. Prime CPU baseline snapshot for surgical hog detection (never blindly dump 80 idle processes onto E-cores!)
        PrimeCpuBaseline();
        if (config.IsolateBackgroundToECores || config.EnableBackgroundEcoQoS)
        {
            logs.Add($"外科手术级偷核狙击已就绪（仅隔离实测 CPU ≥ 0.35 核的后台进程至 E 核 0x{_topology.ECoreMask:X}，所有游戏启动器绝对白名单保护）");
        }

        // 5. Maintenance services pause (skipped during dry-run selftest!)
        bool shouldPauseServices = !dryRunExternalApps && (config.PauseMaintenanceServices || (isExtreme && config.ExtremePauseMaintenanceServices));
        if (shouldPauseServices && isAdmin)
        {
            var paused = PauseMaintenanceServices();
            if (paused.Count > 0)
                logs.Add(isExtreme
                    ? $"[PS5极限] 已暂停后台维护服务 ({string.Join(", ", paused)})，退游戏自动恢复"
                    : $"已暂停系统后台维护服务: {string.Join(", ", paused)}");
        }

        return logs;
    }

    private void PrimeCpuBaseline()
    {
        _prevCpuSample.Clear();
        _prevCpuSampleTime = DateTime.Now;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id > 4) _prevCpuSample[p.Id] = p.TotalProcessorTime;
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    /// <summary>
    /// Surgical periodic sweep: ONLY isolates eligible background processes that are ACTUALLY burning >= 0.35 CPU cores!
    /// Never blindly pins dozens of idle processes or ANY game launcher.
    /// </summary>
    public List<string> SurgicalSweepActiveCpuHogs(int gamePid, string gameExePath, AppConfig config)
    {
        var logs = new List<string>();
        if (!config.IsolateBackgroundToECores && !config.EnableBackgroundEcoQoS) return logs;

        var now = DateTime.Now;
        double dt = (now - _prevCpuSampleTime).TotalSeconds;
        var nextSample = new Dictionary<int, TimeSpan>();
        var activeHogPids = new List<(int pid, string name, double cores, long creation)>();

        string? gameDir = !string.IsNullOrEmpty(gameExePath) ? Path.GetDirectoryName(gameExePath) : null;
        int fgPid = 0;
        IntPtr fgHwnd = Win32Native.GetForegroundWindow();
        if (fgHwnd != IntPtr.Zero)
        {
            Win32Native.GetWindowThreadProcessId(fgHwnd, out fgPid);
        }

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                int pid = p.Id;
                if (pid <= 4) continue;
                var curCpu = p.TotalProcessorTime;
                nextSample[pid] = curCpu;

                if (pid == gamePid || pid == fgPid || pid == Environment.ProcessId) continue;
                string name = p.ProcessName;
                if (NeverTouchNames.Contains(name)) continue;
                if (!EligibleBackgroundThieves.Contains(name)) continue;

                lock (_lock)
                {
                    if (_isolatedProcesses.ContainsKey(pid)) continue;
                }

                if (_prevCpuSampleTime != DateTime.MinValue && dt >= 1.0 && _prevCpuSample.TryGetValue(pid, out var prevCpu))
                {
                    double coresUsed = (curCpu - prevCpu).TotalSeconds / dt;
                    if (coresUsed >= 0.35) // Actually stealing >= 35% of a CPU core!
                    {
                        // Extra safety: never touch anything residing in the active game's install directory
                        string? imgPath = Win32Native.GetProcessImagePath(pid);
                        if (!string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(imgPath) &&
                            imgPath.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                            continue;

                        activeHogPids.Add((pid, name, coresUsed, p.StartTime.ToUniversalTime().ToFileTimeUtc()));
                    }
                }
            }
            catch { }
            finally { p.Dispose(); }
        }

        _prevCpuSample = nextSample;
        _prevCpuSampleTime = now;

        ulong eMask = _topology.ECoreMask;
        foreach (var hog in activeHogPids)
        {
            if (IsolateSingleProcess(hog.pid, hog.name, hog.creation, config.IsolateBackgroundToECores && eMask != 0, config.EnableBackgroundEcoQoS, eMask))
            {
                logs.Add($"[精准狙击] 发现后台偷核进程 {hog.name}.exe (占 {hog.cores:F2} 核) → 已隔离至 E 核 + 效能限流");
            }
        }

        return logs;
    }

    private bool IsolateSingleProcess(int pid, string name, long expectedCreation, bool moveToECores, bool applyEcoQoS, ulong eMask)
    {
        IntPtr h = Win32Native.OpenProcess(
            Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_QUERY_INFORMATION,
            false, pid);
        if (h == IntPtr.Zero) return false;

        try
        {
            long creation = IsolationRecovery.CreationTime(h);
            uint origPrio = Win32Native.GetPriorityClass(h);
            if (creation <= 0 || creation != expectedCreation || origPrio == 0 ||
                !Win32Native.GetProcessAffinityMask(h, out UIntPtr origAff, out UIntPtr sysAff)) return false;
            var state = new SavedProcessState
            {
                Pid = pid, ProcessName = name, CreationFileTime = creation,
                OriginalPriority = origPrio, OriginalAffinity = origAff.ToUInt64()
            };
            // Publish the obligation before the first native setter. The lifecycle gate
            // serializes this method with RestoreAll, while the same handle pins identity.
            lock (_lock) _isolatedProcesses[pid] = state;
            if (origPrio != Win32Native.IDLE_PRIORITY_CLASS && origPrio != Win32Native.BELOW_NORMAL_PRIORITY_CLASS)
                state.PriorityChanged = Win32Native.SetPriorityClass(h, Win32Native.BELOW_NORMAL_PRIORITY_CLASS);
            ulong targetMask = eMask & sysAff.ToUInt64();
            if (moveToECores && targetMask != 0 && origAff.ToUInt64() != targetMask)
                state.AffinityChanged = Win32Native.SetProcessAffinityMask(h, (UIntPtr)targetMask);
            var eco = new Win32Native.PROCESS_POWER_THROTTLING_STATE
            {
                Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION
            };
            if (applyEcoQoS && Win32Native.GetProcessInformation(h, Win32Native.ProcessPowerThrottling,
                ref eco, (uint)Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>()))
            {
                state.OriginalEcoControlMask = eco.ControlMask;
                state.OriginalEcoStateMask = eco.StateMask;
                bool alreadyEnabled = (eco.ControlMask & eco.StateMask & Win32Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED) != 0;
                if (!alreadyEnabled) state.EcoQoSApplied = SetEcoQoS(h, enable: true);
            }
            bool changed = state.PriorityChanged || state.AffinityChanged || state.EcoQoSApplied;
            if (!changed) lock (_lock) _isolatedProcesses.Remove(pid);
            return changed;
        }
        finally
        {
            Win32Native.CloseHandle(h);
        }
    }

    public List<string> RestoreAll()
    {
        var logs = new List<string>();

        int restoredCount = 0;
        lock (_lock)
        {
            foreach (var kv in _isolatedProcesses.ToArray())
            {
                var state = kv.Value;
                IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION |
                    Win32Native.PROCESS_QUERY_INFORMATION, false, state.Pid);
                if (h == IntPtr.Zero)
                {
                    // ERROR_INVALID_PARAMETER is returned for a PID that no longer exists.
                    if (Marshal.GetLastWin32Error() == 87) _isolatedProcesses.Remove(kv.Key);
                    else logs.Add($"后台 {state.ProcessName} 无法打开，保留调度恢复记录供重试。");
                    continue;
                }
                try
                {
                    var originalEco = new Win32Native.PROCESS_POWER_THROTTLING_STATE
                    {
                        Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                        ControlMask = state.OriginalEcoControlMask,
                        StateMask = state.OriginalEcoStateMask
                    };
                    long actualCreation = IsolationRecovery.CreationTime(h);
                    if (IsolationRecovery.Restore(state, actualCreation,
                        () => Win32Native.SetPriorityClass(h, state.OriginalPriority),
                        () => Win32Native.SetProcessAffinityMask(h, (UIntPtr)state.OriginalAffinity),
                        () => Win32Native.SetProcessInformation(h, Win32Native.ProcessPowerThrottling, ref originalEco,
                            (uint)Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>())))
                    {
                        _isolatedProcesses.Remove(kv.Key);
                        if (actualCreation == state.CreationFileTime) restoredCount++;
                    }
                    else logs.Add($"后台 {state.ProcessName} 部分调度项目尚未恢复，已保留记录。");
                }
                catch { logs.Add($"后台 {state.ProcessName} 恢复中断，已保留记录。"); }
                finally { Win32Native.CloseHandle(h); }
            }
            if (restoredCount > 0) logs.Add($"已还原 {restoredCount} 个后台进程的核心亲和性、优先级和原效能策略。");

            if (_pausedWallpaperExePath != null)
            {
                if (File.Exists(_pausedWallpaperExePath) && Win32Native.LaunchProcessNonElevated(
                    _pausedWallpaperExePath, "-control play", Path.GetDirectoryName(_pausedWallpaperExePath), showCmd: 0))
                {
                    _pausedWallpaperExePath = null;
                    logs.Add("已按普通用户权限发送壁纸恢复播放命令。");
                }
                else logs.Add("壁纸恢复命令未能启动，保留记录供重试。");
            }

            IntPtr scm = _stoppedServices.Count == 0 ? IntPtr.Zero : Win32Native.OpenSCManager(null, null, Win32Native.SC_MANAGER_CONNECT);
            try
            {
                foreach (string name in _stoppedServices.ToArray())
                {
                    bool restored = false;
                    IntPtr svc = scm == IntPtr.Zero ? IntPtr.Zero : Win32Native.OpenService(scm, name,
                        Win32Native.SERVICE_QUERY_STATUS | Win32Native.SERVICE_START);
                    if (svc != IntPtr.Zero)
                    {
                        try
                        {
                            if (Win32Native.QueryServiceStatus(svc, out var status))
                            {
                                if (status.dwCurrentState == Win32Native.SERVICE_RUNNING)
                                {
                                    restored = true;
                                }
                                else
                                {
                                    // Wait briefly if service is still finishing an asynchronous stop before starting
                                    for (int w = 0; w < 8 && status.dwCurrentState == Win32Native.SERVICE_STOP_PENDING; w++)
                                    {
                                        Thread.Sleep(100);
                                        if (!Win32Native.QueryServiceStatus(svc, out status)) break;
                                    }

                                    bool startAccepted = status.dwCurrentState == Win32Native.SERVICE_RUNNING ||
                                                         Win32Native.StartService(svc, 0, null) ||
                                                         Marshal.GetLastWin32Error() == Win32Native.ERROR_SERVICE_ALREADY_RUNNING;

                                    bool sawStartPendingOrRunning = status.dwCurrentState is Win32Native.SERVICE_RUNNING or Win32Native.SERVICE_START_PENDING;
                                    for (int attempt = 0; attempt < 25; attempt++)
                                    {
                                        if (!Win32Native.QueryServiceStatus(svc, out status)) break;
                                        if (status.dwCurrentState == Win32Native.SERVICE_RUNNING)
                                        {
                                            restored = true;
                                            break;
                                        }
                                        if (status.dwCurrentState == Win32Native.SERVICE_START_PENDING)
                                        {
                                            sawStartPendingOrRunning = true;
                                        }
                                        else if (status.dwCurrentState == Win32Native.SERVICE_STOPPED && attempt >= 3)
                                        {
                                            // Demand/trigger-start services like BITS exit cleanly back to STOPPED (exitCode==0)
                                            // right after starting when their transfer queue is empty.
                                            if (startAccepted && (sawStartPendingOrRunning || name.Equals("BITS", StringComparison.OrdinalIgnoreCase)) &&
                                                status.dwWin32ExitCode == 0)
                                            {
                                                restored = true;
                                            }
                                            break;
                                        }
                                        Thread.Sleep(100);
                                    }
                                }
                            }
                        }
                        catch { }
                        finally { Win32Native.CloseServiceHandle(svc); }
                    }
                    if (restored) { _stoppedServices.Remove(name); logs.Add($"已确认系统后台服务 {name} 恢复运行。"); }
                    else logs.Add($"系统后台服务 {name} 尚未恢复，已保留记录供重试。");
                }
            }
            finally { if (scm != IntPtr.Zero) Win32Native.CloseServiceHandle(scm); }
        }

        return logs;
    }

    private static bool BindExeToHighPerformanceGpu(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            if (key == null) return false;
            string? existing = key.GetValue(exePath) as string;
            if (existing != null && existing.Contains("GpuPreference=2;", StringComparison.OrdinalIgnoreCase))
                return false;
            key.SetValue(exePath, "GpuPreference=2;", RegistryValueKind.String);
            return true;
        }
        catch { return false; }
    }

    private static string TryBoostGameProcessSafely(int gamePid)
    {
        IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_SET_INFORMATION | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, gamePid);
        if (h == IntPtr.Zero)
            return "游戏受内核反作弊保护（正常现象），保持零侵入并由外部护航";
        try
        {
            bool ecoOff = SetEcoQoS(h, enable: false);
            return ecoOff ? "已确保游戏进程未被 EcoQoS 节流" : "游戏进程维持原生调度";
        }
        finally
        {
            Win32Native.CloseHandle(h);
        }
    }

    private List<string> HandleWallpaperEngine(bool pauseWallpaper, bool closeBrowseUi)
    {
        var logs = new List<string>();

        if (closeBrowseUi)
        {
            int closedUi = 0;
            foreach (var p in Process.GetProcessesByName("wallpaperui"))
            {
                try { p.Kill(); closedUi++; }
                catch { }
                finally { p.Dispose(); }
            }
            if (closedUi > 0)
                logs.Add($"已关闭遗留的 Wallpaper Engine 选壁纸浏览窗口（{closedUi} 个进程，立省 ~2 核 CPU）");
        }

        if (pauseWallpaper)
        {
            foreach (string wpName in new[] { "wallpaper64", "wallpaper32" })
            {
                var procs = Process.GetProcessesByName(wpName);
                foreach (var p in procs)
                {
                    try
                    {
                        string? path = Win32Native.GetProcessImagePath(p.Id);
                        if (!string.IsNullOrEmpty(path) && File.Exists(path))
                        {
                            if (Win32Native.LaunchProcessNonElevated(path, "-control pause", Path.GetDirectoryName(path), showCmd: 0))
                            {
                                _pausedWallpaperExePath = path;
                                logs.Add($"已按普通用户权限发送 Wallpaper Engine ({wpName}.exe) 暂停命令，退游戏恢复。");
                                break;
                            }
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                if (_pausedWallpaperExePath != null) break;
            }
        }

        return logs;
    }

    private static bool SetEcoQoS(IntPtr hProcess, bool enable)
    {
        var state = new Win32Native.PROCESS_POWER_THROTTLING_STATE
        {
            Version = Win32Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = Win32Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = enable ? Win32Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u
        };
        return Win32Native.SetProcessInformation(
            hProcess,
            Win32Native.ProcessPowerThrottling,
            ref state,
            (uint)Marshal.SizeOf<Win32Native.PROCESS_POWER_THROTTLING_STATE>());
    }

    private List<string> PauseMaintenanceServices()
    {
        var stoppedNow = new List<string>();
        IntPtr scm = Win32Native.OpenSCManager(null, null, Win32Native.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return stoppedNow;

        try
        {
            foreach (string svcName in SafeMaintenanceServices)
            {
                IntPtr svc = Win32Native.OpenService(scm, svcName, Win32Native.SERVICE_QUERY_STATUS | Win32Native.SERVICE_STOP);
                if (svc == IntPtr.Zero) continue;
                try
                {
                    if (Win32Native.QueryServiceStatus(svc, out var st) && st.dwCurrentState == Win32Native.SERVICE_RUNNING)
                    {
                        if (Win32Native.ControlService(svc, Win32Native.SERVICE_CONTROL_STOP, out _))
                        {
                            lock (_lock)
                            {
                                if (!_stoppedServices.Contains(svcName))
                                    _stoppedServices.Add(svcName);
                            }
                            stoppedNow.Add(svcName);
                        }
                    }
                }
                finally { Win32Native.CloseServiceHandle(svc); }
            }
        }
        finally { Win32Native.CloseServiceHandle(scm); }

        return stoppedNow;
    }
}
