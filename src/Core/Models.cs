using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FullThrottleGameMode.Core;

public static class AppMetadata
{
    public const string AppName = "Game--";
    public const string Version = "3.0.0";
    public const string DisplayVersion = "v3.0";
    public const string WakeUpEventName = @"Local\FullThrottleGameMode_WakeUp_v300";

#if EDITION_AMD
    public const string GpuEdition = "AMD";
    public const string EditionBadge = "AMD 专版";
    public static bool SupportsAmdAdl => true;
    public static bool SupportsAmdAdlx => true;
    public static bool SupportsNvidiaNvml => false;
#elif EDITION_NVIDIA
    public const string GpuEdition = "NVIDIA";
    public const string EditionBadge = "NVIDIA 专版";
    public static bool SupportsAmdAdl => false;
    public static bool SupportsAmdAdlx => false;
    public static bool SupportsNvidiaNvml => true;
#else
    public const string GpuEdition = "Universal";
    public const string EditionBadge = "";
    public static bool SupportsAmdAdl => true;
    public static bool SupportsAmdAdlx => true;
    public static bool SupportsNvidiaNvml => true;
#endif

    public static string DisplayTitle => string.IsNullOrEmpty(EditionBadge)
        ? $"{AppName} {DisplayVersion}"
        : $"{AppName} {DisplayVersion} · {EditionBadge}";
}

public sealed class GpuFanPoint
{
    public int TemperatureC { get; set; }
    public int SpeedPct { get; set; }
}

public sealed class GpuOverclockProfile
{
    public string GpuName { get; set; } = "当前独立显卡";
    public int GfxMaxFreqOffsetMhz { get; set; } = 0;
    public int GfxVoltageOffsetMv { get; set; } = 0;
    public int VramMaxFreqMhz { get; set; } = 0;
    public int VramMemoryTiming { get; set; } = 0; // 0 = Default timing
    public int PowerLimitPct { get; set; } = 0;
    public bool ApplyCustomFanCurve { get; set; } = false;
    public bool FanZeroRpm { get; set; } = true;
    public List<GpuFanPoint> FanCurvePoints { get; set; } = new();

    public static GpuOverclockProfile CreateNeutralDefault() => new();

    public bool MatchesSnapshot(AdlxGpuTuningSnapshot? snap)
    {
        if (snap == null || !snap.Available) return false;
        if (snap.GfxMaxFreqOffsetMhz != GfxMaxFreqOffsetMhz ||
            snap.GfxVoltageOffsetMv != GfxVoltageOffsetMv ||
            Math.Abs(snap.VramMaxFreqMhz - VramMaxFreqMhz) > 2 ||
            snap.PowerLimitPct != PowerLimitPct)
            return false;

        if (ApplyCustomFanCurve && FanCurvePoints is { Count: >= 2 } && snap.SupportsFan)
        {
            if (snap.FanZeroRpm != FanZeroRpm) return false;
            if (snap.FanCurvePoints == null || snap.FanCurvePoints.Count < FanCurvePoints.Count) return false;
            for (int i = 0; i < FanCurvePoints.Count; i++)
            {
                if (Math.Abs(snap.FanCurvePoints[i].TemperatureC - FanCurvePoints[i].TemperatureC) > 1 ||
                    Math.Abs(snap.FanCurvePoints[i].SpeedPct - FanCurvePoints[i].SpeedPct) > 1)
                    return false;
            }
        }
        return true;
    }

    public string FormatCompactOverview()
    {
        string coreSign = GfxMaxFreqOffsetMhz >= 0 ? "+" : "";
        string plSign = PowerLimitPct >= 0 ? "+" : "";
        return $"核心 {coreSign}{GfxMaxFreqOffsetMhz} MHz · {GfxVoltageOffsetMv} mV · 显存 {VramMaxFreqMhz} MHz · 功耗 {plSign}{PowerLimitPct}%";
    }

    public string FormatShortSummary()
    {
        string coreSign = GfxMaxFreqOffsetMhz >= 0 ? "+" : "";
        string plSign = PowerLimitPct >= 0 ? "+" : "";
        string fanTag = ApplyCustomFanCurve && FanCurvePoints is { Count: >= 2 }
            ? $" · 静音{FanCurvePoints.Count}点"
            : "";
        return $"核心 {coreSign}{GfxMaxFreqOffsetMhz} MHz · 电压 {GfxVoltageOffsetMv} mV · 显存 {VramMaxFreqMhz} MHz · 功耗 {plSign}{PowerLimitPct}%{fanTag}";
    }
}

public enum BoostMode
{
    Normal = 0,
    ExtremePs5 = 1
}

public enum GameModeOverride
{
    FollowGlobal = 0,
    Normal = 1,
    ExtremePs5 = 2
}

public class GameEntry : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _processName = string.Empty;
    private string _executablePath = string.Empty;
    private bool _enabled = true;
    private string _source = "手动";
    private GameModeOverride _modeOverride = GameModeOverride.FollowGlobal;
    private bool _isCurrentlyRunning;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; Notify(); } }
    }

    public string ProcessName
    {
        get => _processName;
        set { if (_processName != value) { _processName = value; Notify(); } }
    }

    public string ExecutablePath
    {
        get => _executablePath;
        set
        {
            if (_executablePath != value)
            {
                _executablePath = value;
                Notify();
                Notify(nameof(ExistsOnDisk));
            }
        }
    }

    public bool Enabled
    {
        get => _enabled;
        set { if (_enabled != value) { _enabled = value; Notify(); } }
    }

    public string Source
    {
        get => _source;
        set { if (_source != value) { _source = value; Notify(); } }
    }

    public GameModeOverride ModeOverride
    {
        get => _modeOverride;
        set
        {
            if (_modeOverride != value)
            {
                _modeOverride = value;
                Notify();
                Notify(nameof(ModeDisplay));
                Notify(nameof(IsFollowGlobal));
                Notify(nameof(IsNormalOverride));
                Notify(nameof(IsExtremeOverride));
                Notify(nameof(ModeSegmentIndex));
            }
        }
    }

    [JsonIgnore]
    public bool IsCurrentlyRunning
    {
        get => _isCurrentlyRunning;
        set
        {
            if (_isCurrentlyRunning != value)
            {
                _isCurrentlyRunning = value;
                Notify();
            }
        }
    }

    [JsonIgnore]
    public bool ExistsOnDisk => !string.IsNullOrWhiteSpace(ExecutablePath) && File.Exists(ExecutablePath);

    [JsonIgnore]
    public bool IsFollowGlobal => ModeOverride == GameModeOverride.FollowGlobal;

    [JsonIgnore]
    public bool IsNormalOverride => ModeOverride == GameModeOverride.Normal;

    [JsonIgnore]
    public bool IsExtremeOverride => ModeOverride == GameModeOverride.ExtremePs5;

    [JsonIgnore]
    public int ModeSegmentIndex => (int)ModeOverride;

    [JsonIgnore]
    public string ModeDisplay
    {
        get => ModeOverride switch
        {
            GameModeOverride.Normal => "普通模式",
            GameModeOverride.ExtremePs5 => "PS5 极限",
            _ => "跟随全局"
        };
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                ModeOverride = GameModeOverride.FollowGlobal;
                return;
            }
            if (value.Contains("极限", StringComparison.OrdinalIgnoreCase) || value.Contains("PS5", StringComparison.OrdinalIgnoreCase))
                ModeOverride = GameModeOverride.ExtremePs5;
            else if (value.Contains("普通", StringComparison.OrdinalIgnoreCase))
                ModeOverride = GameModeOverride.Normal;
            else
                ModeOverride = GameModeOverride.FollowGlobal;
        }
    }

    private void Notify([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public class AppConfig
{
    public bool AutoBoostEnabled { get; set; } = true;
    public bool AutoDetectUnknownFullscreenGames { get; set; } = false;
    public bool SwitchPowerPlan { get; set; } = true;
    public bool LockTimer05Ms { get; set; } = true;
    public bool IsolateBackgroundToECores { get; set; } = true;
    public bool EnableBackgroundEcoQoS { get; set; } = true;
    public bool PauseWallpaperEngine { get; set; } = true;
    public bool CloseWallpaperBrowseUi { get; set; } = true;
    public bool AutoCleanStandbyRam { get; set; } = true;
    public int StandbyThresholdMb { get; set; } = 8192;
    public int FreeRamThresholdMb { get; set; } = 512;
    public bool ShowMiniHudOverlay { get; set; } = false;
    public bool ShowModeTransitionBanner { get; set; } = true; // v2.1: macOS Dynamic-Island style activation/restore pill
    public bool UseDarkTheme { get; set; } = false;            // v3.0: Apple iOS 27 Light Grouped Glass default (H04), optional OLED Dark
    public bool UseTintedGlass { get; set; } = false;          // v3.0: WWDC26 iOS 27 Glass Clarity toggle (false = Ultra-Clear Optical Glass, true = Higher-Contrast Tinted Glass)
    public bool BoostGameProcessPrioritySafe { get; set; } = false;
    public bool BindGameToHighPerfGpu { get; set; } = true;
    public bool PauseMaintenanceServices { get; set; } = false;

    // Hybrid Normal Mode switches
    public bool FreezeBackgroundAppsOnGameStart { get; set; } = true;
    public bool AutoThawOnWindowFocus { get; set; } = true;
    public bool BoostGameGpuVramPriority { get; set; } = true;
    public bool ReclaimBackgroundVramOnGameStart { get; set; } = true;
    public bool UnloadWallpaperForVram { get; set; } = true;
    public bool ResetBloatedSteamWebHelperGpu { get; set; } = true;
    public bool SuspendStageDeckForVram { get; set; } = false;
    public bool MinimizeBackgroundGpuWindows { get; set; } = false;

    // PS5 Extreme Console Mode switches (~15GB+ VRAM)
    public BoostMode DefaultBoostMode { get; set; } = BoostMode.Normal;
    public bool ExtremePurgeWindowsVram { get; set; } = true;
    public bool ExtremeDisableAmdDvr { get; set; } = true;
    public bool ExtremeCloseRadeonPanel { get; set; } = true;
    public bool ExtremeCloseWeixin { get; set; } = true;
    public bool ExtremeSuspendExplorerShell { get; set; } = true;
    public bool ExtremeSuspendStageDeck { get; set; } = true;
    public bool ExtremeCloseEntertainmentVramApps { get; set; } = true;
    public bool ExtremeResetAllGpuChildProcesses { get; set; } = true;
    public bool ExtremeMinimizeAllBackgroundWindows { get; set; } = true;
    public bool ExtremePauseMaintenanceServices { get; set; } = true;
    public bool AutoShowRtssOsdInPs5Mode { get; set; } = true; // v2.4: Auto-launch top-left RTSS + PresentMon HUD with PS5 VRAM ratio

    // Automatic AMD GPU Dual-Profile Tuning (via ADLX): opt-in only for universal safety across different GPUs
    public bool AutoGpuOverclockOnGameStart { get; set; } = false;
    public bool UseCustomDesktopGpuProfile { get; set; } = false;
    public GpuOverclockProfile GpuOcProfile { get; set; } = GpuOverclockProfile.CreateNeutralDefault();
    public GpuOverclockProfile GpuDesktopProfile { get; set; } = GpuOverclockProfile.CreateNeutralDefault();

    public int ConfigSchemaVersion { get; set; } = 0; // 0 ensures legacy configs auto-migrate to v13
    public bool StartMinimizedToTray { get; set; } = false;
    public string? CustomPowerSchemeGuid { get; set; }
    public List<GameEntry> Games { get; set; } = new();
    public List<string> IgnoredProcesses { get; set; } = new()
    {
        "explorer", "dwm", "searchhost", "shellexperiencehost", "startmenuexperiencehost",
        "chrome", "msedge", "firefox", "brave", "opera", "code", "devenv", "antigravity",
        "weixin", "wechat", "qq", "tim", "dingtalk", "feishu", "telegram", "discord",
        "potplayer64", "vlc", "mpv", "obs64", "radeonsoftware", "taskmgr", "perfmon",
        "todesk", "clash-verge", "powershell", "pwsh", "windowsterminal", "cmd",
        "game--", "fullthrottlegamemode", "steam", "steamwebhelper", "epicgameslauncher", "launcher_main"
    };

    private static readonly string ConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FullThrottleGameMode");

    public static string ConfigPath => Path.Combine(ConfigDir, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg != null) return cfg;
            }
        }
        catch { }
        return new AppConfig { ConfigSchemaVersion = 13 };
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            string tmpPath = ConfigPath + ".tmp";
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(json);
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(utf8, 0, utf8.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, ConfigPath, overwrite: true);
        }
        catch { }
    }
}

public class SavedProcessState
{
    public int Pid { get; set; }
    public long CreationFileTime { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public uint OriginalPriority { get; set; }
    public ulong OriginalAffinity { get; set; }
    public bool PriorityChanged { get; set; }
    public bool AffinityChanged { get; set; }
    public uint OriginalEcoControlMask { get; set; }
    public uint OriginalEcoStateMask { get; set; }
    public bool EcoQoSApplied { get; set; }
}

public class SavedGpuVramProcessState
{
    public int Pid { get; set; }
    public long StartTimeTicks { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public bool IsTargetGame { get; set; }
    public uint OriginalGpuPriority { get; set; }
    public bool GpuPriorityChanged { get; set; }
    public uint OriginalMemoryPriority { get; set; }
    public bool MemoryPriorityChanged { get; set; }
    public uint OriginalCpuPriority { get; set; }
    public bool CpuPriorityChanged { get; set; }
}

public class FrozenProcessRecord
{
    public int Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public long StartTimeTicks { get; set; }
}

public class ClosedAppRecord
{
    public string ProcessName { get; set; } = string.Empty;
    public string ExePath { get; set; } = string.Empty;
    public string WorkingDir { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
}

public class ExtremeRestoreJournal
{
    public bool AmdDvrStopped { get; set; }
    public bool AmdDvrWasOriginallyRunning { get; set; }
    public int? OrigAmdDvrEnabled { get; set; }
    public int? OrigAmdDesktopRecordingEnabled { get; set; }
    public bool RadeonPanelStopped { get; set; }
    public string? RadeonPanelExePath { get; set; }
    public bool ExplorerShellStopped { get; set; }
    public int? OrigAutoRestartShell { get; set; }
    public bool StageDeckSuspended { get; set; }
    public bool StageDeckHasScheduledTask { get; set; }
    public string? StageDeckExePath { get; set; }
    public bool WallpaperStopped { get; set; }
    public string? WallpaperExePath { get; set; }
    public bool WindowsTransparencyDisabled { get; set; }
    public int? OrigWindowsTransparency { get; set; }
    public bool TranslucentTbStopped { get; set; }
    public string? TranslucentTbLaunchTarget { get; set; }
    public List<ClosedAppRecord> ClosedApps { get; set; } = new();

    public bool HasAnyObligation =>
        AmdDvrStopped || RadeonPanelStopped || ExplorerShellStopped ||
        OrigAutoRestartShell.HasValue || StageDeckSuspended || WallpaperStopped ||
        WindowsTransparencyDisabled || OrigWindowsTransparency.HasValue ||
        TranslucentTbStopped || ClosedApps.Count > 0;
}

public class VramConsumerInfo
{
    public int Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public double DedicatedMb { get; set; }
    public bool IsReclaimableInPs5 { get; set; }
}

public class VramUsageSnapshot
{
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    // True only when adapter counters, process counters and DXGI capacity refer to the same adapter LUID.
    public bool HasData { get; set; }
    // Cached snapshots must never be used to calculate a before/after saving.
    public bool IsCached { get; set; }
    public int GamePid { get; set; }
    public bool AdapterUsageMeasured { get; set; }
    public string MeasurementStatus { get; set; } = "显存数据尚未采集";
    public bool IsFresh(double maxAgeSeconds = 15) => HasData && !IsCached &&
        (DateTime.UtcNow - CapturedAtUtc).TotalSeconds is var age && age >= 0 && age <= maxAgeSeconds;
    public double TotalDedicatedMb { get; set; }
    public double TotalAdapterMb { get; set; }
    public double GameDedicatedMb { get; set; }
    public double SystemDwmDedicatedMb { get; set; }
    public double DwmOnlyDedicatedMb { get; set; }
    public double ReclaimableBgDedicatedMb { get; set; }
    public double OtherBgDedicatedMb { get; set; }
    public double FreeDedicatedMb => HasData ? Math.Max(0, TotalAdapterMb - TotalDedicatedMb) : 0;
    public double EstimatedPs5AvailableMb { get; set; }
    public List<VramConsumerInfo> TopConsumers { get; set; } = new();
}

public class TelemetrySnapshot
{
    public DateTime Timestamp { get; set; } = DateTime.Now;

    // CPU
    public string CpuName { get; set; } = "检测中...";
    public double CpuTotalLoadPct { get; set; }
    public double CpuAvgClockMhz { get; set; }
    public double CpuPeakPCoreMhz { get; set; }
    public double CpuBaseClockMhz { get; set; } = 3700;
    public string TopBackgroundHog { get; set; } = "后台负载平稳";
    public bool HasActiveBackgroundHog { get; set; }

    // GPU
    public string GpuName { get; set; } = "检测中...";
    public bool IsAmdAdlActive { get; set; }
    public int GpuClockMhz { get; set; }
    public int GpuMemClockMhz { get; set; }
    public int GpuActivityPct { get; set; }
    public int GpuMemActivityPct { get; set; }
    public double GpuWin3DUtilPct { get; set; }
    public int GpuVoltageMv { get; set; }
    public int GpuEdgeTempC { get; set; }
    public int GpuHotspotTempC { get; set; }
    public int GpuMemTempC { get; set; }
    public int GpuFanRpm { get; set; }
    public int GpuPowerW { get; set; }
    public int GpuPeakPowerW { get; set; }
    public double GpuVramUsedMb { get; set; }
    public double GpuVramTotalMb { get; set; }
    public string GpuVramTopHog { get; set; } = string.Empty;
    public double LastVramReclaimedMb { get; set; }
    public string GameGpuPriorityLabel { get; set; } = string.Empty;
    public string AmdOcSummary { get; set; } = "未读取";
    public bool AmdOcResetWarning { get; set; }
    public VramUsageSnapshot? LiveVramBreakdown { get; set; }

    // Memory & Timer
    public double RamTotalGb { get; set; }
    public double RamUsedGb { get; set; }
    public double RamFreeGb { get; set; }
    public double RamStandbyGb { get; set; }
    public bool StandbyExactAvailable { get; set; }
    public double TimerResolutionMs { get; set; }
    public double TimerMaxPrecisionMs { get; set; }

    // Health & Live Counters
    public int WheaRuntimeErrorCount { get; set; }
    public string ActivePowerPlanName { get; set; } = "未知";
    public string WuWaHealthHint { get; set; } = string.Empty;
    public int FrozenAppCount { get; set; }
    public int IsolatedCpuCount { get; set; }
    public int DemotedGpuCount { get; set; }

    // Real-time rolling sparkline series (0..40 live hardware samples)
    public double[] CpuLoadHistory { get; set; } = Array.Empty<double>();
    public double[] GpuPowerHistory { get; set; } = Array.Empty<double>();
    public double[] VramUsedGbHistory { get; set; } = Array.Empty<double>();
}

public class SystemAuditItem
{
    public string Key { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string CurrentValue { get; set; } = string.Empty;
    public string TargetValue { get; set; } = string.Empty;
    public bool IsOptimal { get; set; }
    public string StatusDisplay => IsOptimal ? "已达标" : "待优化";
    public bool RequiresReboot { get; set; }
    public bool RequiresAdmin { get; set; }
    public string Description { get; set; } = string.Empty;
}

public sealed class BoostTransitionEventArgs
{
    public bool IsActivated { get; init; }
    public BoostMode Mode { get; init; }
    public string GameName { get; init; } = string.Empty;
    public double ReclaimedVramMb { get; init; }
    public double AvailableForGameGb { get; init; }
    public double TimerResolutionMs { get; init; }
    public string GpuOcNote { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
}
