using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode.Core;

public sealed class GameDetectorAndOrchestrator : IDisposable
{
    public AppConfig Config { get; }
    public CpuTopologyAndPowerEngine PowerEngine { get; }
    public TimerAndMemoryEngine TimerMemEngine { get; }
    public ProcessIsolationAndServiceEngine IsolationEngine { get; }
    public GpuVramPriorityEngine GpuVramEngine { get; }
    public AmdAdlxGpuTuningEngine GpuTuningEngine { get; }
    public TelemetryAndHealthEngine TelemetryEngine { get; }
    public SystemTuningAndStartupEngine SystemTuner { get; }
    public RtssOverlayBridgeEngine RtssBridge { get; }
    public SessionReportEngine SessionReports { get; }

    public bool IsBoostActive { get; private set; }
    public bool IsManualOverride { get; private set; }
    public BoostMode ActiveBoostMode { get; private set; } = BoostMode.Normal;
    public string ActiveGameName { get; private set; } = string.Empty;
    public int ActiveGamePid { get; private set; }
    public string ActiveGameExePath { get; private set; } = string.Empty;
    public DateTime? BoostActivatedAt { get; private set; }
    public int SessionBoostCount { get; private set; }
    public double PeakSessionReclaimedMb { get; private set; }
    public bool IsAdmin { get; }

    public event Action<string>? OnLog;
    public event Action<TelemetrySnapshot>? OnTelemetry;
    public event Action? OnStateChanged;
    public event Action<BoostTransitionEventArgs>? OnBoostTransition;

    private readonly EngineLifecycle _lifecycle = new();
    private object _boostGate => _lifecycle.SyncRoot;
    private readonly bool _persistState;
    private bool _activeDryRun;
    private bool _restorePending;
    private long _retryAfterTick;
    private int _automaticRetriesLeft;
    public string RecoveryWarning
    {
        get
        {
            string detail = GpuVramEngine.RecoveryWarning;
            if (!string.IsNullOrWhiteSpace(detail)) return detail;
            return !IsBoostActive && _restorePending
                ? "部分后台状态尚未恢复。已暂停新的加速，请查看实时日志中的失败项。"
                : string.Empty;
        }
    }
    private long _activeGameStartTicks;
    private CancellationTokenSource? _cts;
    private int _detectedStreak;
    private int _missingStreak;
    private int _candidatePid;
    private string _candidateName = string.Empty;
    private string _candidateExe = string.Empty;
    private GameEntry? _candidateEntry;
    private DateTime _lastPeriodicSweep = DateTime.MinValue;
    private DateTime _lastVramGuard = DateTime.MinValue;
    private DateTime _lastMemCheck = DateTime.MinValue;
    private readonly bool _migratedFromLegacyConfig;

    // Known popular game executable -> friendly display name mapping
    private static readonly Dictionary<string, string> KnownGameMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Client-Win64-Shipping"] = "鸣潮 (Wuthering Waves)",
        ["Cyberpunk2077"] = "赛博朋克 2077",
        ["PBZ"] = "影之刃零 (Phantom Blade Zero)",
        ["VALORANT-Win64-Shipping"] = "无畏契约 (VALORANT)",
        ["DeltaForceClient-Win64-Shipping"] = "三角洲行动",
        ["b1-Win64-Shipping"] = "黑神话：悟空",
        ["MonsterHunterWilds"] = "怪物猎人：荒野",
        ["MonsterHunterWorld"] = "怪物猎人：世界",
        ["NarakaBladepoint"] = "永劫无间",
        ["r5apex"] = "Apex 英雄",
        ["cs2"] = "反恐精英 2 (CS2)",
        ["GTA5_Enhanced"] = "GTA V 增强版",
        ["GTA5"] = "GTA V",
        ["ForzaHorizon5"] = "极限竞速：地平线 5",
        ["ForzaHorizon4"] = "极限竞速：地平线 4",
        ["hoi4"] = "钢铁雄心 IV",
        ["bfv"] = "战地 V",
        ["cod"] = "使命召唤 (Call of Duty)",
        ["TslGame"] = "绝地求生 (PUBG)",
        ["Overwatch"] = "守望先锋",
        ["Warframe.x64"] = "星际战甲 (Warframe)",
        ["Hades2"] = "黑帝斯 II",
        ["GenshinImpact"] = "原神",
        ["YuanShen"] = "原神",
        ["StarRail"] = "崩坏：星穹铁道",
        ["ZenlessZoneZero"] = "绝区零",
        ["DevilMayCry5"] = "鬼泣 5",
        ["DyingLightGame"] = "消逝的光芒",
        ["destiny2"] = "命运 2",
        ["M1-Win64-Shipping"] = "第一后裔 (The First Descendant)",
        ["SB-Win64-Shipping"] = "剑星 (Stellar Blade)",
        ["guigubahuang"] = "鬼谷八荒",
        ["3DMark"] = "3DMark 跑分"
    };

    private static readonly string[] SkipExeKeywords =
    {
        "uninst", "crash", "updater", "redist", "dxsetup", "vcredist", "vc_redist", "launcher",
        "browser", "cef", "helper", "webview", "easyanticheat", "beservice", "battleye",
        "wallpaper", "report", "setup", "install", "config", "tool", "editor", "server",
        "dedicated", "unitycrashhandler", "ue4prereq", "prereq", "dotnet", "benchmark_launcher",
        "登录器", "卸载", "启动器", "修复", "更新", "检测", "安装", "bugreport", "tenio", "rail"
    };

    public GameDetectorAndOrchestrator(bool runStartupRecovery = true)
    {
        _persistState = runStartupRecovery;
        IsAdmin = SystemTuningAndStartupEngine.IsRunningAsAdministrator();
        Config = AppConfig.Load();

        if (Config.ConfigSchemaVersion < 5)
        {
            if (Config.ConfigSchemaVersion < 2)
            {
                Config.StandbyThresholdMb = 8192;
                Config.FreeRamThresholdMb = 512;
                Config.ShowMiniHudOverlay = false;
                Config.BoostGameProcessPrioritySafe = false;
                Config.PauseMaintenanceServices = false;
            }

            Config.AutoDetectUnknownFullscreenGames = false;
            Config.BoostGameGpuVramPriority = true;
            Config.ReclaimBackgroundVramOnGameStart = true;
            Config.FreezeBackgroundAppsOnGameStart = true;
            Config.AutoThawOnWindowFocus = true;
            Config.UnloadWallpaperForVram = true;
            Config.CloseWallpaperBrowseUi = true;
            Config.ResetBloatedSteamWebHelperGpu = true;
            Config.PauseWallpaperEngine = true;
            Config.SuspendStageDeckForVram = false;
            Config.MinimizeBackgroundGpuWindows = false;

            Config.Games.RemoveAll(g => !string.IsNullOrWhiteSpace(g.ExecutablePath) && !File.Exists(g.ExecutablePath));

            Config.ConfigSchemaVersion = 5;
            SaveConfig();
            _migratedFromLegacyConfig = true;
        }

        if (Config.ConfigSchemaVersion < 6)
        {
            Config.DefaultBoostMode = BoostMode.Normal;
            Config.ExtremeDisableAmdDvr = true;
            Config.ExtremeSuspendStageDeck = true;
            Config.ExtremeCloseEntertainmentVramApps = true;
            Config.ExtremeMinimizeAllBackgroundWindows = true;
            Config.ExtremePauseMaintenanceServices = true;

            foreach (var g in Config.Games)
            {
                if (DefaultGameMode(g.ProcessName) == GameModeOverride.ExtremePs5)
                {
                    g.ModeOverride = GameModeOverride.ExtremePs5;
                }
            }

            Config.ConfigSchemaVersion = 6;
            SaveConfig();
            _migratedFromLegacyConfig = true;
        }

        if (Config.ConfigSchemaVersion < 7)
        {
            Config.ExtremeResetAllGpuChildProcesses = true;
            Config.ConfigSchemaVersion = 7;
            SaveConfig();
            _migratedFromLegacyConfig = true;
        }

        if (Config.ConfigSchemaVersion < 8)
        {
            Config.ExtremeCloseRadeonPanel = true;
            Config.ExtremeCloseWeixin = true;
            Config.ExtremeSuspendExplorerShell = true;
            Config.ConfigSchemaVersion = 8;
            SaveConfig();
            _migratedFromLegacyConfig = true;
        }

        // v2.1 Schema v9: Enable Dynamic Island Mode Transition Banner + Clean Light Workbench Default (H04)
        if (Config.ConfigSchemaVersion < 9)
        {
            Config.ShowModeTransitionBanner = true;
            Config.UseDarkTheme = false;
            Config.ConfigSchemaVersion = 9;
            SaveConfig();
            _migratedFromLegacyConfig = true;
        }

        // v2.2 Schema v10: Enable Windows 11 OS & DWM Deep VRAM Purge (Transparency/TranslucentTB/Headless UWP)
        if (Config.ConfigSchemaVersion < 10)
        {
            Config.ExtremePurgeWindowsVram = true;
            Config.ConfigSchemaVersion = 10;
            SaveConfig();
            _migratedFromLegacyConfig = true;
        }

        // v2.3 Schema v11-12: Initialize neutral GPU tuning profile containers (opt-in only for universal hardware safety)
        if (Config.ConfigSchemaVersion < 12)
        {
            Config.GpuOcProfile ??= GpuOverclockProfile.CreateNeutralDefault();
            Config.GpuDesktopProfile ??= GpuOverclockProfile.CreateNeutralDefault();
            Config.ConfigSchemaVersion = 12;
            SaveConfig();
            _migratedFromLegacyConfig = true;
        }
        // v2.4 Schema v13: Auto-enable top-left RTSS + PresentMon OSD with live VRAM ratio & SMBIOS RAM clock
        if (Config.ConfigSchemaVersion < 13)
        {
            Config.AutoShowRtssOsdInPs5Mode = true;
            Config.ConfigSchemaVersion = 13;
            SaveConfig();
            _migratedFromLegacyConfig = true;
        }
        Config.GpuOcProfile ??= GpuOverclockProfile.CreateNeutralDefault();
        Config.GpuDesktopProfile ??= GpuOverclockProfile.CreateNeutralDefault();

        PowerEngine = new CpuTopologyAndPowerEngine(Config);
        TimerMemEngine = new TimerAndMemoryEngine();
        IsolationEngine = new ProcessIsolationAndServiceEngine(PowerEngine.Topology);
        GpuVramEngine = new GpuVramPriorityEngine(runStartupRecovery);
        GpuTuningEngine = new AmdAdlxGpuTuningEngine(runStartupRecovery, Config.GpuDesktopProfile, Config.UseCustomDesktopGpuProfile);
        TelemetryEngine = new TelemetryAndHealthEngine(PowerEngine.Topology);
        SystemTuner = new SystemTuningAndStartupEngine();
        RtssBridge = new RtssOverlayBridgeEngine(
            runStartupRecovery,
            mappingName: runStartupRecovery
                ? RtssOverlayBridgeEngine.DefaultSharedMemoryName
                : $"FullThrottle_Diag_{Environment.ProcessId}");
        SessionReports = new SessionReportEngine(persistState: runStartupRecovery);
        _restorePending = GpuVramEngine.HasPendingRecovery || GpuTuningEngine.HasPendingRecovery;
        if (_restorePending)
        {
            _automaticRetriesLeft = 2;
            _retryAfterTick = Environment.TickCount64 + 30_000;
        }
    }

    public void Start()
    {
        _lifecycle.Restart(() =>
        {
            if (_cts != null) return;
            var source = new CancellationTokenSource();
            _cts = source;
            // Capture the token now. Stop may replace _cts before this worker starts.
            var token = source.Token;
            string mode = Config.DefaultBoostMode == BoostMode.ExtremePs5 ? "PS5 极限主机模式" : "普通游戏模式";
            Log($"{AppMetadata.AppName} v{AppMetadata.Version} 引擎已就绪 | 默认档位: {mode} | {PowerEngine.Topology.Summary}");
            if (_migratedFromLegacyConfig) Log("游戏模式配置已完成版本迁移。");
            if (!string.IsNullOrWhiteSpace(GpuVramEngine.RecoveryWarning)) Log(GpuVramEngine.RecoveryWarning);
            if (!string.IsNullOrWhiteSpace(GpuTuningEngine.StartupRecoveryMessage)) Log(GpuTuningEngine.StartupRecoveryMessage);
            if (!string.IsNullOrWhiteSpace(RtssBridge.StartupRecoveryMessage)) Log(RtssBridge.StartupRecoveryMessage);
            if (RtssBridge.IsSharedMemoryActive)
            {
                string ramTag = RtssBridge.HardwareRamSpeedMhz > 0 ? $" | 内存 {RtssBridge.HardwareRamSpeedMhz} MHz" : string.Empty;
                Log($"[RTSS 浮层] 硬件数据桥已就绪（AIDA64_SensorValues{ramTag}）");
            }
            if (_persistState && Config.AutoGpuOverclockOnGameStart && GpuTuningEngine.IsAvailable)
            {
                var runningNow = DetectRunningGame();
                if (runningNow.pid == 0)
                {
                    foreach (string line in GpuTuningEngine.EnsureIdleDesktopProfileIfNeeded(Config.GpuDesktopProfile, Config.UseCustomDesktopGpuProfile))
                        Log(line);
                }
            }
            Task.Run(() => MonitorLoopAsync(token));
        });
    }

    public void Stop()
    {
        _lifecycle.Stop(() =>
        {
            var source = _cts;
            _cts = null;
            source?.Cancel();
            source?.Dispose();
            DeactivateBoost("程序退出自动还原");
        });
    }

    private void SaveConfig()
    {
        if (_persistState) Config.Save();
    }

    public List<string> RunQuickCleanup()
    {
        var logs = new List<string>();
        _lifecycle.Run(() => logs.AddRange(GpuVramEngine.RunQuickVramAndRamCleanup(Config, TimerMemEngine, ActiveGamePid)));
        return logs;
    }

    public void EditGameLibrary(Action<List<GameEntry>> edit)
    {
        _lifecycle.Run(() =>
        {
            edit(Config.Games);
            SaveConfig();
        });
        Publish(OnStateChanged);
    }

    public GameEntry[] GetGamesSnapshot() => SnapshotGames();

    private GameEntry[] SnapshotGames()
    {
        // The UI currently edits List<T> directly. A failed concurrent snapshot must
        // skip this detection pass, never leave a partially enumerated game list.
        lock (_boostGate)
        {
            for (int i = 0; i < 3; i++)
            {
                try { return Config.Games.ToArray(); }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            return Array.Empty<GameEntry>();
        }
    }

    public List<(string displayName, string processName, string exePath)> GetRunningCandidatePrograms()
    {
        var existing = new HashSet<string>(SnapshotGames().Select(g => g.ProcessName), StringComparer.OrdinalIgnoreCase);
        var results = new Dictionary<string, (string displayName, string processName, string exePath, long ws)>(StringComparer.OrdinalIgnoreCase);
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id <= 4 || p.Id == Environment.ProcessId) continue;
                string name = p.ProcessName;
                if (existing.Contains(name)) continue;
                if (ProcessIsolationAndServiceEngine.IsNeverTouch(name)) continue;
                if (Config.IgnoredProcesses.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                if (p.MainWindowHandle == IntPtr.Zero && !KnownGameMap.ContainsKey(name)) continue;

                string? img = Win32Native.GetProcessImagePath(p.Id);
                if (string.IsNullOrEmpty(img) || !File.Exists(img)) continue;
                if (img.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) continue;

                long ws = 0;
                try { ws = p.WorkingSet64; } catch { }
                if (ws < 60L * 1024 * 1024 && !KnownGameMap.ContainsKey(name)) continue;

                string title = KnownGameMap.TryGetValue(name, out var friendly)
                    ? friendly
                    : (!string.IsNullOrWhiteSpace(p.MainWindowTitle) ? p.MainWindowTitle.Trim() : name);

                if (!results.TryGetValue(name, out var prev) || ws > prev.ws)
                    results[name] = (title, name, img, ws);
            }
            catch { }
            finally { p.Dispose(); }
        }

        return results.Values
            .OrderByDescending(x => KnownGameMap.ContainsKey(x.processName))
            .ThenByDescending(x => x.ws)
            .Select(x => (x.displayName, x.processName, x.exePath))
            .ToList();
    }

    public int ScanLocalInstalledGames()
    {
        int added = 0;
        var existingSet = new HashSet<string>(SnapshotGames().Select(g => g.ProcessName), StringComparer.OrdinalIgnoreCase);

        void AddIfNew(string displayName, string exePath, string source)
        {
            string procName = Path.GetFileNameWithoutExtension(exePath);
            if (string.IsNullOrWhiteSpace(procName) || existingSet.Contains(procName)) return;
            var mode = DefaultGameMode(procName);
            EditGameLibrary(games => games.Add(new GameEntry
            {
                Name = displayName,
                ProcessName = procName,
                ExecutablePath = exePath,
                Source = source,
                Enabled = true,
                ModeOverride = mode
            }));
            existingSet.Add(procName);
            added++;
        }

        // 1. Wuthering Waves (Kuro official / Steam, dynamically scanned across fixed drives)
        var fixedDrives = DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
            .Select(d => d.RootDirectory.FullName)
            .ToArray();

        bool foundWuthering = false;
        foreach (string root in fixedDrives)
        {
            foreach (string rel in new[]
            {
                @"Program Files\Wuthering Waves\Wuthering Waves Game\Client\Binaries\Win64\Client-Win64-Shipping.exe",
                @"Wuthering Waves\Wuthering Waves Game\Client\Binaries\Win64\Client-Win64-Shipping.exe",
                @"Games\Wuthering Waves\Wuthering Waves Game\Client\Binaries\Win64\Client-Win64-Shipping.exe"
            })
            {
                string candidate = Path.Combine(root, rel);
                if (File.Exists(candidate))
                {
                    AddIfNew("鸣潮 (Wuthering Waves)", candidate, "库洛官方");
                    foundWuthering = true;
                    break;
                }
            }
            if (foundWuthering) break;
        }

        // 2. Scan Steam libraries via Registry + all fixed drives
        var steamCommonDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steamVdfPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryRegisterSteamRoot(string? rootPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath)) return;
            string normalized = rootPath.Replace('/', '\\').Trim();
            string commonDir = Path.Combine(normalized, "steamapps", "common");
            if (Directory.Exists(commonDir)) steamCommonDirs.Add(commonDir);
            string vdfPath = Path.Combine(normalized, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath)) steamVdfPaths.Add(vdfPath);
        }

        try
        {
            TryRegisterSteamRoot(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string);
            TryRegisterSteamRoot(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string);
            TryRegisterSteamRoot(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath", null) as string);
        }
        catch { }

        foreach (string root in fixedDrives)
        {
            foreach (string sub in new[] { @"Steam", @"SteamLibrary", @"Program Files (x86)\Steam", @"Program Files\Steam", @"Games\Steam" })
            {
                TryRegisterSteamRoot(Path.Combine(root, sub));
            }
        }

        foreach (string vdf in steamVdfPaths)
        {
            try
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), @"""path""\s+""([^""]+)"""))
                {
                    string lib = Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), "steamapps", "common");
                    if (Directory.Exists(lib)) steamCommonDirs.Add(lib);
                }
            }
            catch { }
        }

        foreach (string common in steamCommonDirs)
        {
            try
            {
                foreach (string gameDir in Directory.GetDirectories(common))
                {
                    string folderName = Path.GetFileName(gameDir);
                    if (folderName.Contains("wallpaper", StringComparison.OrdinalIgnoreCase) ||
                        folderName.Contains("Steamworks", StringComparison.OrdinalIgnoreCase) ||
                        folderName.Contains("Controller", StringComparison.OrdinalIgnoreCase) ||
                        folderName.Contains("MyDockFinder", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string? bestExe = FindBestGameExe(gameDir);
                    if (bestExe != null)
                    {
                        string proc = Path.GetFileNameWithoutExtension(bestExe);
                        string friendly = KnownGameMap.TryGetValue(proc, out var mapped) ? mapped : folderName;
                        AddIfNew(friendly, bestExe, "Steam");
                    }
                }
            }
            catch { }
        }

        // 3. Scan WeGameApps\rail_apps
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
        {
            string wg = Path.Combine(drive.RootDirectory.FullName, @"WeGameApps\rail_apps");
            if (!Directory.Exists(wg)) continue;
            try
            {
                foreach (string gameDir in Directory.GetDirectories(wg))
                {
                    string? bestExe = FindBestGameExe(gameDir);
                    if (bestExe != null)
                    {
                        string proc = Path.GetFileNameWithoutExtension(bestExe);
                        string friendly = KnownGameMap.TryGetValue(proc, out var mapped) ? mapped : Path.GetFileName(gameDir);
                        AddIfNew(friendly, bestExe, "WeGame");
                    }
                }
            }
            catch { }
        }

        if (added > 0) SaveConfig();
        return added;
    }

    private static string? FindBestGameExe(string gameDir)
    {
        var candidates = new List<(string path, long size, int score)>();
        try
        {
            void Scan(string dir, int depth)
            {
                if (depth > 5) return;
                foreach (string file in Directory.GetFiles(dir, "*.exe"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (SkipExeKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    long sz = new FileInfo(file).Length;
                    if (sz < 250 * 1024) continue;

                    int score = 0;
                    if (KnownGameMap.ContainsKey(name)) score += 100;
                    if (name.EndsWith("-Win64-Shipping", StringComparison.OrdinalIgnoreCase)) score += 60;
                    if (sz > 5 * 1024 * 1024) score += 20;
                    if (depth == 0) score += 10;
                    candidates.Add((file, sz, score));
                }
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string sn = Path.GetFileName(sub);
                    if (sn.Equals("_CommonRedist", StringComparison.OrdinalIgnoreCase) ||
                        sn.Equals("Redist", StringComparison.OrdinalIgnoreCase) ||
                        sn.Equals("EasyAntiCheat", StringComparison.OrdinalIgnoreCase) ||
                        sn.Equals("BattlEye", StringComparison.OrdinalIgnoreCase) ||
                        sn.Equals("WeGameLauncher", StringComparison.OrdinalIgnoreCase))
                        continue;
                    Scan(sub, depth + 1);
                }
            }
            Scan(gameDir, 0);
        }
        catch { }

        return candidates.OrderByDescending(c => c.score).ThenByDescending(c => c.size).FirstOrDefault().path;
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool ran = _lifecycle.Run(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    // Retry unfinished restoration even if no other game is launched.
                    if (!IsBoostActive && _restorePending && _automaticRetriesLeft > 0 &&
                        Environment.TickCount64 >= _retryAfterTick)
                    {
                        _automaticRetriesLeft--;
                        DeactivateBoost("重试未完成的恢复项目");
                    }
                    // 1. Capture live telemetry (with live VRAM breakdown & sparkline buffers)
                    var snap = TelemetryEngine.Capture(
                        TimerMemEngine,
                        PowerEngine,
                        GpuVramEngine,
                        ActiveGamePid,
                        SnapshotGames().ToList(),
                        IsolationEngine.IsolatedCount,
                        GpuTuningEngine,
                        Config);
                    RtssBridge.PublishTelemetry(snap, IsBoostActive && ActiveBoostMode == BoostMode.ExtremePs5, ActiveGamePid);
                    if (IsBoostActive)
                        SessionReports.RecordSample(snap);
                    Publish(OnTelemetry, snap);
                    if (ct.IsCancellationRequested) return;

                    // 2. Game detection state machine
                    if (Config.AutoBoostEnabled && !IsManualOverride)
                    {
                        EvaluateAutoDetection();
                    }
                    else if (IsBoostActive && IsManualOverride)
                    {
                        if (ActiveGamePid == 0)
                        {
                            var running = DetectRunningGame();
                            if (running.pid > 0)
                            {
                                ActiveGamePid = running.pid;
                                _activeGameStartTicks = ReadProcessStartTicks(running.pid);
                                ActiveGameName = running.name;
                                ActiveGameExePath = running.exePath;
                                _missingStreak = 0;
                                Log($"已自动关联运行中的游戏：【{running.name}】(PID {running.pid})");
                                SessionReports.UpdateAttachedGame(running.name, running.pid, running.exePath);
                                foreach (string line in GpuVramEngine.AttachGameToActiveBoost(ActiveGamePid, ActiveGameExePath, Config, IsAdmin, ActiveBoostMode))
                                    Log(line);
                                Publish(OnStateChanged);
                            }
                        }
                        else if (!IsProcessAlive(ActiveGamePid, ActiveGameExePath, _activeGameStartTicks))
                        {
                            _missingStreak++;
                            if (_missingStreak >= 3)
                            {
                                DeactivateBoost($"手动加速的《{ActiveGameName}》已退出，自动无痕还原系统");
                                _missingStreak = 0;
                            }
                        }
                        else
                        {
                            _missingStreak = 0;
                        }
                    }

                    // 3. Maintenance while boost is active
                    if (IsBoostActive)
                    {
                        if ((DateTime.Now - _lastPeriodicSweep).TotalSeconds >= 5)
                        {
                            _lastPeriodicSweep = DateTime.Now;
                            foreach (string line in IsolationEngine.SurgicalSweepActiveCpuHogs(ActiveGamePid, ActiveGameExePath, Config))
                                Log(line);
                            if (ActiveBoostMode == BoostMode.ExtremePs5)
                            {
                                foreach (string line in GpuVramEngine.RestoreExplorerIfGameCrashReporterDetected(ActiveGamePid, ActiveGameExePath))
                                    Log(line);
                            }
                        }

                        if ((DateTime.Now - _lastVramGuard).TotalSeconds >= 15)
                        {
                            _lastVramGuard = DateTime.Now;
                            foreach (string line in GpuVramEngine.PeriodicVramGuard(ActiveGamePid, ActiveGameExePath, Config))
                                Log(line);
                        }

                        if (Config.AutoCleanStandbyRam && (DateTime.Now - _lastMemCheck).TotalSeconds >= 10)
                        {
                            _lastMemCheck = DateTime.Now;
                            var purge = TimerMemEngine.CheckAndAutoPurgeIfNeeded(Config.StandbyThresholdMb, Config.FreeRamThresholdMb);
                            if (purge.triggered && !string.IsNullOrEmpty(purge.message))
                                Log(purge.message);
                        }
                    }
                });
                if (!ran || ct.IsCancellationRequested) break;
            }
            catch (Exception ex) { Log($"监控本轮失败，稍后重试：{ex.Message}"); }

            try
            {
                if (IsBoostActive && Config.AutoThawOnWindowFocus)
                {
                    for (int slice = 0; slice < 3; slice++)
                    {
                        if (ct.IsCancellationRequested) break;
                        bool ran = _lifecycle.Run(() =>
                        {
                            if (ct.IsCancellationRequested || !IsBoostActive) return;
                            string? thawedMsg = GpuVramEngine.CheckAndThawFocusedApp(ActiveGamePid);
                            if (!string.IsNullOrEmpty(thawedMsg)) Log(thawedMsg);
                        });
                        if (!ran) break;
                        await Task.Delay(500, ct);
                    }
                }
                else
                {
                    await Task.Delay(900, ct);
                }
            }
            catch (TaskCanceledException) { break; }
        }
    }

    private void EvaluateAutoDetection()
    {
        if (!IsBoostActive)
        {
            var found = DetectRunningGame();
            if (found.pid > 0)
            {
                if (found.pid == _candidatePid)
                    _detectedStreak++;
                else
                {
                    _candidatePid = found.pid;
                    _candidateName = found.name;
                    _candidateExe = found.exePath;
                    _candidateEntry = found.entry;
                    _detectedStreak = 1;
                }

                bool isExactConfiguredGame = _candidateEntry != null &&
                    !string.IsNullOrWhiteSpace(_candidateEntry.ExecutablePath) &&
                    !string.IsNullOrWhiteSpace(found.exePath) &&
                    found.exePath.Equals(_candidateEntry.ExecutablePath, StringComparison.OrdinalIgnoreCase);

                if (isExactConfiguredGame || _detectedStreak >= 2)
                {
                    BoostMode effectiveMode = ResolveEffectiveMode(_candidateEntry);
                    ActivateBoost(found.name, found.pid, found.exePath, manual: false, explicitMode: effectiveMode);
                    _detectedStreak = 0;
                    _missingStreak = 0;
                }
            }
            else
            {
                _candidatePid = 0;
                _candidateEntry = null;
                _detectedStreak = 0;
            }
        }
        else
        {
            bool alive = IsProcessAlive(ActiveGamePid, ActiveGameExePath, _activeGameStartTicks);
            if (!alive)
            {
                var another = DetectRunningGame();
                if (another.pid > 0)
                {
                    // Guard against anti-cheat handle stripping (e.g. Wuthering Waves ACE): if the detected PID is
                    // identical to ActiveGamePid, the same game instance is still running — never cycle boost!
                    if (another.pid == ActiveGamePid)
                    {
                        _missingStreak = 0;
                        return;
                    }
                    BoostMode targetMode = ResolveEffectiveMode(another.entry);
                    DeactivateBoost($"切换至《{another.name}》，重新应用游戏档位");
                    ActivateBoost(another.name, another.pid, another.exePath, manual: false, explicitMode: targetMode);
                    _missingStreak = 0;
                    return;
                }

                _missingStreak++;
                if (_missingStreak >= 3)
                {
                    DeactivateBoost($"检测到《{ActiveGameName}》已退出，自动无痕还原系统");
                    _missingStreak = 0;
                }
            }
            else
            {
                _missingStreak = 0;
            }
        }
    }

    internal static GameModeOverride DefaultGameMode(string processName) =>
        string.Equals(processName, "Cyberpunk2077", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(processName, "PBZ", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(processName, "GTA5_Enhanced", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(processName, "GTA5", StringComparison.OrdinalIgnoreCase)
            ? GameModeOverride.ExtremePs5 : GameModeOverride.FollowGlobal;

    public BoostMode ResolveEffectiveMode(GameEntry? entry)
    {
        if (entry != null)
        {
            if (entry.ModeOverride == GameModeOverride.Normal) return BoostMode.Normal;
            if (entry.ModeOverride == GameModeOverride.ExtremePs5) return BoostMode.ExtremePs5;
        }
        return Config.DefaultBoostMode;
    }

    public void SetDefaultBoostMode(BoostMode mode)
    {
        _lifecycle.Run(() =>
        {
            if (Config.DefaultBoostMode == mode) return;
            Config.DefaultBoostMode = mode;
            SaveConfig();
            string label = mode == BoostMode.ExtremePs5 ? "PS5 极限主机模式" : "普通游戏模式（保桌面与软件）";
            Log($"全局默认档位已切换为：{label}");
            Publish(OnStateChanged);
        });
    }

    private (int pid, string name, string exePath, GameEntry? entry) DetectRunningGame()
    {
        var allGames = SnapshotGames();
        var enabledGames = allGames.Where(g => g.Enabled && !string.IsNullOrWhiteSpace(g.ProcessName)).ToList();
        var enabledByProc = enabledGames
            .GroupBy(g => g.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var runningProcNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (int pid, string name, string exePath, GameEntry? entry, int score, long workingSet) bestMatch = (0, string.Empty, string.Empty, null, -1, -1);

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                string procName = p.ProcessName;
                runningProcNames.Add(procName);
                if (!enabledByProc.TryGetValue(procName, out var entries)) continue;
                string? realPath = Win32Native.GetProcessImagePath(p.Id);
                long ws = 0;
                try { ws = p.WorkingSet64; } catch { }

                foreach (var entry in entries)
                {
                    bool hasConfiguredPath = !string.IsNullOrWhiteSpace(entry.ExecutablePath) && File.Exists(entry.ExecutablePath);
                    int score;
                    if (hasConfiguredPath && !string.IsNullOrEmpty(realPath))
                    {
                        if (!realPath.Equals(entry.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                            continue;
                        score = 2;
                    }
                    else
                    {
                        score = 1;
                    }

                    if (score > bestMatch.score || (score == bestMatch.score && ws > bestMatch.workingSet))
                    {
                        bestMatch = (p.Id, entry.Name, realPath ?? entry.ExecutablePath, entry, score, ws);
                    }
                }
            }
            catch { }
            finally { p.Dispose(); }
        }

        // Update live running indicator on GameEntry items
        foreach (var g in allGames)
        {
            g.IsCurrentlyRunning = !string.IsNullOrWhiteSpace(g.ProcessName) && runningProcNames.Contains(g.ProcessName);
        }

        if (bestMatch.pid > 0)
            return (bestMatch.pid, bestMatch.name, bestMatch.exePath, bestMatch.entry);

        if (Config.AutoDetectUnknownFullscreenGames)
        {
            try
            {
                IntPtr hwnd = Win32Native.GetForegroundWindow();
                if (hwnd != IntPtr.Zero && Win32Native.IsWindowVisible(hwnd))
                {
                    Win32Native.GetWindowThreadProcessId(hwnd, out int fgPid);
                    if (fgPid > 4 && fgPid != Environment.ProcessId)
                    {
                        Win32Native.GetWindowRect(hwnd, out var rect);
                        IntPtr hMon = Win32Native.MonitorFromWindow(hwnd, Win32Native.MONITOR_DEFAULTTONEAREST);
                        var mi = new Win32Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.MONITORINFO>() };
                        if (Win32Native.GetMonitorInfo(hMon, ref mi))
                        {
                            double wRatio = (double)rect.Width / Math.Max(1, mi.rcMonitor.Width);
                            double hRatio = (double)rect.Height / Math.Max(1, mi.rcMonitor.Height);
                            if (wRatio >= 0.96 && hRatio >= 0.96)
                            {
                                using var p = Process.GetProcessById(fgPid);
                                string pname = p.ProcessName;
                                if (!Config.IgnoredProcesses.Contains(pname, StringComparer.OrdinalIgnoreCase) &&
                                    p.WorkingSet64 > 350L * 1024 * 1024)
                                {
                                    string? path = Win32Native.GetProcessImagePath(fgPid);
                                    if (!string.IsNullOrEmpty(path) &&
                                        !path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase))
                                    {
                                        string friendly = KnownGameMap.TryGetValue(pname, out var m) ? m : $"{pname} (自动识别全屏游戏)";
                                        return (fgPid, friendly, path, null);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        return (0, string.Empty, string.Empty, null);
    }

    private static long ReadProcessStartTicks(int pid)
    {
        if (pid <= 4) return 0;
        IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h != IntPtr.Zero)
        {
            try { return Win32Native.GetProcessStartTicksUtc(h); }
            finally { Win32Native.CloseHandle(h); }
        }
        try { using var p = Process.GetProcessById(pid); return p.StartTime.ToUniversalTime().Ticks; }
        catch { return 0; }
    }

    private static bool IsProcessAlive(int pid, string? expectedPath = null, long expectedStartTicks = 0)
    {
        if (pid <= 0) return false;
        IntPtr h = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h != IntPtr.Zero)
        {
            try
            {
                if (Win32Native.GetProcessTimes(h, out long creation, out long exitTime, out _, out _))
                {
                    if (exitTime != 0) return false;
                    if (expectedStartTicks > 0 && creation > 0 && DateTime.FromFileTimeUtc(creation).Ticks != expectedStartTicks)
                        return false;
                }
                if (!string.IsNullOrWhiteSpace(expectedPath))
                {
                    string? actualPath = Win32Native.GetProcessImagePath(pid);
                    if (!string.IsNullOrWhiteSpace(actualPath) && !actualPath.Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
            finally { Win32Native.CloseHandle(h); }
        }

        // Kernel anti-cheat (ACE/Vanguard) may even strip OpenProcess; check if PID still exists with matching ProcessName
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!string.IsNullOrWhiteSpace(expectedPath))
            {
                string expectedName = Path.GetFileNameWithoutExtension(expectedPath);
                if (!string.IsNullOrWhiteSpace(expectedName) &&
                    !p.ProcessName.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }
        catch { return false; }
    }

    public void ActivateBoost(string gameName, int gamePid, string gameExePath, bool manual, bool dryRunExternalApps = false, BoostMode? explicitMode = null)
    {
        BoostTransitionEventArgs? transition = null;
        lock (_boostGate)
        {
            if (_lifecycle.IsStopped || IsBoostActive) return;
            if (_restorePending)
            {
                // Always attempt one synchronous completion pass first (even on auto-detect!) so transient
                // service/window completion (e.g. BITS demand-start settle) never silently abandons a newly launched game.
                DeactivateBoost("新游戏启动前补齐上次未完成的系统还原");
                if (GpuVramEngine.HasBlockingSafetyRecovery || ( !manual && _restorePending && IsolationEngine.HasProcessIsolationPending ))
                {
                    Log("检测到关键进程冻结或桌面恢复账本仍未解除，为保障安全暂缓进入新游戏模式。");
                    return;
                }
            }

            BoostMode mode = explicitMode ?? Config.DefaultBoostMode;
            IsBoostActive = true;
            _restorePending = true;
            _activeDryRun = dryRunExternalApps;
            IsManualOverride = manual;
            ActiveBoostMode = mode;
            ActiveGameName = gameName;
            ActiveGamePid = gamePid;
            _activeGameStartTicks = ReadProcessStartTicks(gamePid);
            ActiveGameExePath = gameExePath;
            BoostActivatedAt = DateTime.Now;


            string modeLabel = mode == BoostMode.ExtremePs5 ? "PS5 极限主机模式" : "普通游戏模式";
            Log($"══════════ 启动{modeLabel}：【{gameName}】{(manual ? "(手动开启)" : "(自动识别)")} ══════════");

            try
            {
                if (Config.SwitchPowerPlan || mode == BoostMode.ExtremePs5)
                {
                    var pr = PowerEngine.EnsureAndActivateFullThrottlePowerPlan(Config);
                    Log(pr.message);
                }

                if (Config.LockTimer05Ms || mode == BoostMode.ExtremePs5)
                {
                    var tr = TimerMemEngine.LockHighPrecisionTimer();
                    Log(tr.message);
                }

                foreach (string line in GpuVramEngine.ActivateForGame(gamePid, gameExePath, Config, IsAdmin, TimerMemEngine, dryRunExternalApps, mode))
                    Log(line);

                string gpuOcBannerNote = string.Empty;
                if (Config.AutoGpuOverclockOnGameStart && GpuTuningEngine.IsAvailable)
                {
                    foreach (string line in GpuTuningEngine.ApplyGameOverclock(Config.GpuOcProfile, gameName, dryRunExternalApps))
                        Log(line);
                    if (!dryRunExternalApps && GpuTuningEngine.IsOcAppliedByUs)
                        gpuOcBannerNote = "显卡已自动超频";
                }

                if (GpuVramEngine.LastVramReclaimedMb > PeakSessionReclaimedMb)
                    PeakSessionReclaimedMb = GpuVramEngine.LastVramReclaimedMb;

                if (Config.AutoCleanStandbyRam)
                {
                    var check = TimerMemEngine.CheckAndAutoPurgeIfNeeded(Config.StandbyThresholdMb, Config.FreeRamThresholdMb);
                    if (check.triggered && !string.IsNullOrEmpty(check.message))
                        Log(check.message);
                    else
                        Log($"Standby 备用内存守卫已就绪（仅在空闲 ≤ {Config.FreeRamThresholdMb} MB 且 Standby ≥ {Config.StandbyThresholdMb} MB 时温和清理，5 分钟冷却防重读卡顿）");
                }

                foreach (string line in IsolationEngine.ActivateForGame(gamePid, gameExePath, Config, IsAdmin, mode, dryRunExternalApps))
                    Log(line);

                if (Config.AutoShowRtssOsdInPs5Mode)
                {
                    foreach (string line in RtssBridge.ActivateForGame(Config.AutoShowRtssOsdInPs5Mode, mode, dryRunExternalApps))
                        Log(line);
                }

                SessionReports.StartSession(gameName, gamePid, gameExePath, mode, dryRunExternalApps);

                if (!dryRunExternalApps)
                {
                    var vramNow = GpuVramEngine.QueryLiveVramUsage(gamePid);
                    double nonGameMb = Math.Max(0, vramNow.TotalDedicatedMb - vramNow.GameDedicatedMb);
                    double availGb = vramNow.IsFresh() && vramNow.AdapterUsageMeasured && vramNow.TotalAdapterMb > 0
                        ? Math.Clamp(vramNow.TotalAdapterMb - nonGameMb, 0, vramNow.TotalAdapterMb) / 1024.0 : 0;
                    var trNow = TimerMemEngine.QueryTimerResolution();
                    transition = new BoostTransitionEventArgs
                    {
                        IsActivated = true,
                        Mode = mode,
                        GameName = gameName,
                        ReclaimedVramMb = GpuVramEngine.LastVramReclaimedMb,
                        AvailableForGameGb = availGb,
                        TimerResolutionMs = trNow.currentMs,
                        GpuOcNote = gpuOcBannerNote,
                        Reason = manual ? "手动激活" : "自动触发"
                    };
                }
                if (!dryRunExternalApps) SessionBoostCount++;
            }
            catch (Exception ex)
            {
                Log($"激活未完成，开始还原已修改状态：{ex.Message}");
                DeactivateBoost("激活中断，回滚系统状态");
                return;
            }
        }

        Publish(OnStateChanged);
        if (transition != null) Publish(OnBoostTransition, transition);
    }

    public void DeactivateBoost(string reason)
    {
        BoostTransitionEventArgs? transition = null;
        lock (_boostGate)
        {
            if (!IsBoostActive && !_restorePending) return;
            bool wasActive = IsBoostActive;

            BoostMode prevMode = ActiveBoostMode;
            string prevGame = ActiveGameName;
            bool wasDryRun = _activeDryRun;

            string modeLabel = prevMode == BoostMode.ExtremePs5 ? "PS5 极限主机模式" : "普通游戏模式";
            Log($"────────── 退出{modeLabel}：{reason} ──────────");
            IsBoostActive = false;
            IsManualOverride = false;
            ActiveBoostMode = Config.DefaultBoostMode;
            ActiveGameName = string.Empty;
            ActiveGamePid = 0;
            _activeGameStartTicks = 0;
            ActiveGameExePath = string.Empty;
            BoostActivatedAt = null;

            _restorePending = false;
            bool gpuResetPerformed = false;
            LifecycleSafety.RunAll(new Action[]
            {
                () => Log(TimerMemEngine.ReleaseHighPrecisionTimer()),
                () => Log(PowerEngine.RestoreOriginalPowerPlan()),
                () => { foreach (string line in GpuVramEngine.RestoreAll()) Log(line); },
                () =>
                {
                    if (!wasDryRun && (GpuTuningEngine.HasPendingRecovery || Config.AutoGpuOverclockOnGameStart))
                    {
                        var resetLogs = GpuTuningEngine.ApplyDesktopNormalProfile(
                            Config.GpuDesktopProfile,
                            Config.UseCustomDesktopGpuProfile,
                            dryRun: false,
                            forceEvenIfNotAppliedByUs: Config.AutoGpuOverclockOnGameStart);
                        foreach (string line in resetLogs) Log(line);
                        gpuResetPerformed = resetLogs.Any(l => l.Contains("校验通过"));
                    }
                },
                () =>
                {
                    var savedReport = SessionReports.CompleteSession();
                    if (savedReport != null)
                        Log($"[游玩报告] 已自动归档《{savedReport.GameName}》({savedReport.DurationDisplay})：{savedReport.ListQuickSummary}");
                },
                () => { foreach (string line in IsolationEngine.RestoreAll()) Log(line); },
                () => { foreach (string line in RtssBridge.RestoreAfterPs5Mode()) Log(line); }
            }, ex =>
            {
                _restorePending = true;
                Log($"部分还原未完成，其他项目继续还原：{ex.Message}");
            });
            _restorePending |= GpuVramEngine.HasPendingRecovery || GpuTuningEngine.HasPendingRecovery ||
                               IsolationEngine.HasPendingRecovery ||
                               TimerMemEngine.HasPendingRecovery || PowerEngine.HasPendingRecovery;
            if (!_restorePending) _automaticRetriesLeft = 0;
            else if (wasActive) _automaticRetriesLeft = 2;
            _retryAfterTick = _restorePending ? Environment.TickCount64 + 30_000 : 0;
            if (!string.IsNullOrWhiteSpace(RecoveryWarning)) Log(RecoveryWarning);

            if (wasActive && !wasDryRun)
            {
                transition = new BoostTransitionEventArgs
                {
                    IsActivated = false,
                    Mode = prevMode,
                    GameName = prevGame,
                    GpuOcNote = gpuResetPerformed
                        ? (Config.UseCustomDesktopGpuProfile ? "显卡已切回正常静音节能档" : "显卡已恢复出厂默频与默认功耗")
                        : string.Empty,
                    Reason = reason
                };
            }
        }

        Publish(OnStateChanged);
        if (transition != null) Publish(OnBoostTransition, transition);
    }

    public void ToggleManualBoost(BoostMode? requestedMode = null)
    {
        lock (_boostGate)
        {
            if (_lifecycle.IsStopped) return;
            if (IsBoostActive)
            {
                if (requestedMode.HasValue && requestedMode.Value != ActiveBoostMode)
                {
                    // Seamless direct mode switch when user clicks the OTHER mode button!
                    string game = ActiveGameName;
                    int pid = ActiveGamePid;
                    string exe = ActiveGameExePath;
                    long startTicks = _activeGameStartTicks;
                    DeactivateBoost($"切换档位至 {(requestedMode.Value == BoostMode.ExtremePs5 ? "PS5 极限模式" : "普通模式")}");
                    var detected = pid > 0 && IsProcessAlive(pid, exe, startTicks) ? (pid, name: game, exePath: exe, entry: (GameEntry?)null) : DetectRunningGame();
                    if (detected.pid > 0)
                        ActivateBoost(detected.name, detected.pid, detected.exePath, manual: true, explicitMode: requestedMode.Value);
                    else
                        ActivateBoost(requestedMode.Value == BoostMode.ExtremePs5 ? "全局手动 PS5 极限模式" : "全局手动普通模式", 0, string.Empty, manual: true, explicitMode: requestedMode.Value);
                }
                else
                {
                    DeactivateBoost("用户手动退出并还原");
                }
            }
            else
            {
                var detected = DetectRunningGame();
                BoostMode mode = requestedMode ?? ResolveEffectiveMode(detected.entry);
                if (detected.pid > 0)
                    ActivateBoost(detected.name, detected.pid, detected.exePath, manual: true, explicitMode: mode);
                else
                    ActivateBoost(mode == BoostMode.ExtremePs5 ? "全局手动 PS5 极限模式" : "全局手动普通模式", 0, string.Empty, manual: true, explicitMode: mode);
            }
        }
    }

    private static readonly object _runtimeLogFileLock = new();
    private static readonly string RuntimeLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FullThrottleGameMode",
        "runtime.log");

    public (bool ok, string message) SyncGpuOcProfileFromHardware()
    {
        var cap = GpuTuningEngine.CaptureProfileFromCurrentHardware();
        if (!cap.ok || cap.profile == null)
        {
            Log($"[显卡游戏档同步] {cap.message}");
            return (false, cap.message);
        }

        _lifecycle.Run(() =>
        {
            Config.GpuOcProfile = cap.profile;
            SaveConfig();
        });
        string msg = $"已同步为游戏超频档：{cap.profile.FormatShortSummary()}";
        Log($"[显卡游戏档同步] {msg}");
        return (true, msg);
    }

    public (bool ok, string message) SyncDesktopGpuProfileFromHardware()
    {
        var cap = GpuTuningEngine.CaptureProfileFromCurrentHardware();
        if (cap.wasAtFactory && cap.profile != null)
        {
            _lifecycle.Run(() =>
            {
                Config.UseCustomDesktopGpuProfile = false;
                SaveConfig();
            });
            string fMsg = "已将正常使用档设为出厂默认频率与功耗";
            Log($"[显卡日常档同步] {fMsg}");
            return (true, fMsg);
        }
        if (!cap.ok || cap.profile == null)
        {
            Log($"[显卡日常档同步] {cap.message}");
            return (false, cap.message);
        }

        _lifecycle.Run(() =>
        {
            Config.GpuDesktopProfile = cap.profile;
            Config.UseCustomDesktopGpuProfile = true;
            SaveConfig();
        });
        string msg = $"已同步为正常使用档：{cap.profile.FormatShortSummary()}";
        Log($"[显卡日常档同步] {msg}");
        return (true, msg);
    }

    public (bool ok, string message) ManualApplyDesktopGpuProfile()
    {
        if (!GpuTuningEngine.IsAvailable)
            return (false, "当前系统未检测到可用的 AMD ADLX 调优接口。");
        var logs = GpuTuningEngine.ApplyDesktopNormalProfile(
            Config.GpuDesktopProfile,
            Config.UseCustomDesktopGpuProfile,
            dryRun: false,
            forceEvenIfNotAppliedByUs: true);
        foreach (string line in logs) Log(line);
        string msg = logs.LastOrDefault() ?? "已尝试切换至正常使用档位。";
        var snap = GpuTuningEngine.GetSnapshot(forceRefresh: true);
        bool ok = Config.UseCustomDesktopGpuProfile
            ? Config.GpuDesktopProfile.MatchesSnapshot(snap)
            : snap.IsAtFactory;
        return (ok, msg);
    }

    public static string GetRuntimeLogPath() => RuntimeLogPath;

    public void Log(string msg)
    {
        string uiLine = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        Publish(OnLog, uiLine);
        if (!_persistState) return;
        try
        {
            lock (_runtimeLogFileLock)
            {
                string? dir = Path.GetDirectoryName(RuntimeLogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(RuntimeLogPath) && new FileInfo(RuntimeLogPath).Length > 512 * 1024)
                {
                    string prev = RuntimeLogPath + ".prev";
                    File.Copy(RuntimeLogPath, prev, overwrite: true);
                    File.WriteAllText(RuntimeLogPath, "", System.Text.Encoding.UTF8);
                }
                File.AppendAllText(RuntimeLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}", System.Text.Encoding.UTF8);
            }
        }
        catch { }
    }

    // A UI subscriber failing during shutdown must not interrupt rollback.
    private static void Publish(Action? handlers)
    {
        if (handlers == null) return;
        foreach (Action handler in handlers.GetInvocationList())
            try { handler(); } catch { }
    }

    private static void Publish<T>(Action<T>? handlers, T value)
    {
        if (handlers == null) return;
        foreach (Action<T> handler in handlers.GetInvocationList())
            try { handler(value); } catch { }
    }

    public void Dispose()
    {
        _lifecycle.Dispose(() =>
        {
            Stop();
            LifecycleSafety.RunAll(new Action[] { TimerMemEngine.Dispose, TelemetryEngine.Dispose, RtssBridge.Dispose },
                ex => Log($"释放监控资源失败：{ex.Message}"));
        });
    }
}
