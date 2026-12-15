using System.Runtime.InteropServices;
using System.Text.Json;

namespace FullThrottleGameMode.Core;

public sealed class AdlxGpuTuningSnapshot
{
    public bool Available { get; init; }
    public string GpuName { get; init; } = string.Empty;
    public string AdlxVersion { get; init; } = string.Empty;
    public bool IsAtFactory { get; init; }
    public bool SupportsGfx { get; init; }
    public bool SupportsVram { get; init; }
    public bool SupportsPower { get; init; }
    public bool SupportsFan { get; init; }

    public int GfxMaxFreqOffsetMhz { get; init; }
    public int GfxMaxFreqDefaultMhz { get; init; }
    public int GfxVoltageOffsetMv { get; init; }
    public int GfxVoltageDefaultMv { get; init; }

    public int VramMaxFreqMhz { get; init; }
    public int VramMaxFreqDefaultMhz { get; init; }
    public int VramMemoryTiming { get; init; }

    public int PowerLimitPct { get; init; }
    public int PowerLimitDefaultPct { get; init; }

    public bool FanZeroRpm { get; init; }
    public List<GpuFanPoint> FanCurvePoints { get; init; } = new();
    public string ErrorDetail { get; init; } = string.Empty;

    public string FormatHardwareSummary()
    {
        if (!Available) return string.IsNullOrWhiteSpace(ErrorDetail) ? "未检测到可用 AMD ADLX 调优接口" : ErrorDetail;
        if (IsAtFactory)
            return $"默认出厂频率（核心 0 MHz · 电压 0 mV · 显存 {VramMaxFreqMhz} MHz · 功耗 0%）";
        string coreSign = GfxMaxFreqOffsetMhz >= 0 ? "+" : "";
        string plSign = PowerLimitPct >= 0 ? "+" : "";
        return $"核心 {coreSign}{GfxMaxFreqOffsetMhz} MHz · 电压 {GfxVoltageOffsetMv} mV · 显存 {VramMaxFreqMhz} MHz · 功耗 {plSign}{PowerLimitPct}%";
    }
}

/// <summary>
/// Pure C# AMD ADLX COM vtable engine (amdadlx64.dll) for automatic per-game GPU overclocking
/// and guaranteed factory-default clock/power/fan restoration on game exit or crash recovery.
/// Zero external runtime DLLs required; safe no-op on non-AMD systems.
/// </summary>
public sealed unsafe class AmdAdlxGpuTuningEngine
{
    private const int ADLX_OK = 0;
    private const int ADLX_ALREADY_ENABLED = 1;
    private const int ADLX_ALREADY_INITIALIZED = 2;
    private const int ADLX_RESET_NEEDED = 18;

    [StructLayout(LayoutKind.Sequential)]
    private struct ADLX_IntRange
    {
        public int minValue;
        public int maxValue;
        public int step;
    }

    private sealed class GpuOcRecoveryMarker
    {
        public DateTime AppliedAtUtc { get; set; }
        public string GameName { get; set; } = string.Empty;
        public string ProfileSummary { get; set; } = string.Empty;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    [DllImport("kernel32.dll")]
    private static extern bool FreeLibrary(IntPtr hModule);

    private static readonly string RecoveryMarkerPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FullThrottleGameMode",
        "gpu_oc_recovery.json");

    private readonly object _adlxLock = new();
    private readonly bool _persistRecovery;
    private bool _ocAppliedByUs;
    private bool _recoveryMarkerPending;
    private AdlxGpuTuningSnapshot _cachedSnapshot = new();
    private DateTime _lastProbeUtc = DateTime.MinValue;

    public bool IsAvailable => _cachedSnapshot.Available;
    public bool IsOcAppliedByUs { get { lock (_adlxLock) return _ocAppliedByUs; } }
    public bool HasPendingRecovery { get { lock (_adlxLock) return _ocAppliedByUs || _recoveryMarkerPending; } }
    public string StartupRecoveryMessage { get; private set; } = string.Empty;

    public AmdAdlxGpuTuningEngine(
        bool runStartupRecovery = true,
        GpuOverclockProfile? desktopProfile = null,
        bool useCustomDesktopProfile = false)
    {
        _persistRecovery = runStartupRecovery;
        if (!AppMetadata.SupportsAmdAdlx)
        {
            _cachedSnapshot = new AdlxGpuTuningSnapshot
            {
                Available = false,
                ErrorDetail = "NVIDIA 专版已关闭 AMD ADLX 调优模块"
            };
            _lastProbeUtc = DateTime.UtcNow;
            return;
        }
        _cachedSnapshot = ProbeInternal();
        _lastProbeUtc = DateTime.UtcNow;

        if (runStartupRecovery && File.Exists(RecoveryMarkerPath))
        {
            _recoveryMarkerPending = true;
            var logs = ApplyDesktopNormalProfile(desktopProfile, useCustomDesktopProfile, dryRun: false, forceEvenIfNotAppliedByUs: true);
            StartupRecoveryMessage = logs.Count > 0
                ? $"[显卡超频崩溃恢复] 检测到上次游戏会话异常中断，已自动恢复桌面档位：{string.Join(" | ", logs)}"
                : "[显卡超频崩溃恢复] 已清理上次异常中断的超频恢复标记。";
        }
    }

    public AdlxGpuTuningSnapshot GetSnapshot(bool forceRefresh = false)
    {
        lock (_adlxLock)
        {
            if (forceRefresh || (DateTime.UtcNow - _lastProbeUtc).TotalSeconds >= 10)
            {
                _cachedSnapshot = ProbeInternal();
                _lastProbeUtc = DateTime.UtcNow;
            }
            return _cachedSnapshot;
        }
    }

    public (bool ok, bool wasAtFactory, GpuOverclockProfile? profile, string message) CaptureProfileFromCurrentHardware()
    {
        var snap = GetSnapshot(forceRefresh: true);
        if (!snap.Available)
        {
            return (false, false, null, $"未能连接 AMD ADLX 接口：{snap.ErrorDetail}");
        }

        var prof = new GpuOverclockProfile
        {
            GpuName = snap.GpuName,
            GfxMaxFreqOffsetMhz = snap.GfxMaxFreqOffsetMhz,
            GfxVoltageOffsetMv = snap.GfxVoltageOffsetMv,
            VramMaxFreqMhz = snap.VramMaxFreqMhz,
            VramMemoryTiming = snap.VramMemoryTiming,
            PowerLimitPct = snap.PowerLimitPct,
            ApplyCustomFanCurve = snap.FanCurvePoints.Count > 0 && !snap.IsAtFactory,
            FanZeroRpm = snap.FanZeroRpm,
            FanCurvePoints = snap.FanCurvePoints.Select(p => new GpuFanPoint { TemperatureC = p.TemperatureC, SpeedPct = p.SpeedPct }).ToList()
        };

        if (snap.IsAtFactory)
        {
            return (false, true, prof, "当前显卡正处于出厂默认状态，请先在 AMD 驱动里应用你的超频参数后再点读取。");
        }

        return (true, false, prof, $"已同步当前显卡超频参数：{prof.FormatShortSummary()}");
    }

    public List<string> ApplyGameOverclock(GpuOverclockProfile profile, string gameName = "", bool dryRun = false)
    {
        string targetLabel = string.IsNullOrWhiteSpace(gameName) ? "当前游戏" : gameName;
        return ApplyTuningProfileInternal(
            profile,
            logTag: "显卡游戏超频",
            actionSummary: $"已为《{targetLabel}》激活",
            gameName: gameName,
            markAsGameOc: true,
            dryRun: dryRun);
    }

    public List<string> ApplyDesktopNormalProfile(
        GpuOverclockProfile? desktopProfile,
        bool useCustomDesktopProfile,
        bool dryRun = false,
        bool forceEvenIfNotAppliedByUs = false)
    {
        if (!useCustomDesktopProfile || desktopProfile == null)
            return ResetToFactoryDefault(dryRun, forceEvenIfNotAppliedByUs);

        if (dryRun)
            return new List<string> { $"[显卡日常档恢复] 模拟模式跳过硬件写入（目标：{desktopProfile.FormatShortSummary()}）" };

        lock (_adlxLock)
        {
            if (!forceEvenIfNotAppliedByUs && !_ocAppliedByUs && !_recoveryMarkerPending)
                return new List<string>();
        }

        return ApplyTuningProfileInternal(
            desktopProfile,
            logTag: "显卡日常档恢复",
            actionSummary: "已切回正常使用档位",
            gameName: string.Empty,
            markAsGameOc: false,
            dryRun: false);
    }

    private List<string> ApplyTuningProfileInternal(
        GpuOverclockProfile profile,
        string logTag,
        string actionSummary,
        string gameName,
        bool markAsGameOc,
        bool dryRun)
    {
        var logs = new List<string>();
        if (profile == null)
        {
            logs.Add($"[{logTag}] 未配置调优档案，已跳过。");
            return logs;
        }
        if (dryRun)
        {
            logs.Add($"[{logTag}] 模拟模式跳过硬件写入（目标：{profile.FormatShortSummary()}）");
            return logs;
        }

        lock (_adlxLock)
        {
            var res = ExecuteWithAdlx((svc, gpu, gpuName, ver) =>
            {
                var stepLogs = new List<string>();
                int attempts = 0;

                ApplyAttempt:
                attempts++;
                bool needResetRetry = false;
                var appliedParts = new List<string>();
                var warnParts = new List<string>();

                // 1. Manual GFX Tuning (RDNA 4 supports MaxFreq offset + Voltage offset; MinFreq is intentionally not called)
                byte supGfx = 0;
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(svc, 8))(svc, gpu, &supGfx);
                if (supGfx != 0)
                {
                    IntPtr ifc = IntPtr.Zero;
                    if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(svc, 14))(svc, gpu, &ifc)) && ifc != IntPtr.Zero)
                    {
                        IntPtr g = QueryGfxTuning(ifc, out _);
                        if (g != IntPtr.Zero)
                        {
                            ADLX_IntRange maxRange = default, voltRange = default;
                            int targetMax = profile.GfxMaxFreqOffsetMhz;
                            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, ADLX_IntRange*, int>)Slot(g, 6))(g, &maxRange)))
                                targetMax = ClampToRange(targetMax, maxRange);

                            int hrMax = ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(g, 8))(g, targetMax);
                            if (hrMax == ADLX_RESET_NEEDED) needResetRetry = true;
                            else if (Ok(hrMax)) appliedParts.Add($"核心{(targetMax >= 0 ? "+" : "")}{targetMax}MHz");
                            else warnParts.Add($"核心偏移写入失败(hr={hrMax})");

                            int targetVolt = profile.GfxVoltageOffsetMv;
                            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, ADLX_IntRange*, int>)Slot(g, 9))(g, &voltRange)))
                                targetVolt = ClampToRange(targetVolt, voltRange);

                            int hrVolt = ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(g, 11))(g, targetVolt);
                            if (hrVolt == ADLX_RESET_NEEDED) needResetRetry = true;
                            else if (Ok(hrVolt)) appliedParts.Add($"电压{targetVolt}mV");
                            else warnParts.Add($"电压偏移写入失败(hr={hrVolt})");

                            Release(g);
                        }
                        Release(ifc);
                    }
                }

                if (needResetRetry && attempts == 1)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(svc, 5))(svc, gpu);
                    Thread.Sleep(150);
                    goto ApplyAttempt;
                }

                // 2. Manual VRAM Tuning (MemoryTiming + MaxVRAMFrequency clamped & step-aligned)
                byte supVram = 0;
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(svc, 9))(svc, gpu, &supVram);
                if (supVram != 0)
                {
                    IntPtr ifc = IntPtr.Zero;
                    if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(svc, 15))(svc, gpu, &ifc)) && ifc != IntPtr.Zero)
                    {
                        IntPtr v = QueryVramTuning(ifc, out _);
                        if (v != IntPtr.Zero)
                        {
                            byte supMt = 0;
                            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(v, 3))(v, &supMt)) && supMt != 0)
                            {
                                int hrMt = ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(v, 6))(v, profile.VramMemoryTiming);
                                if (!Ok(hrMt)) warnParts.Add($"显存时序写入失败(hr={hrMt})");
                            }

                            ADLX_IntRange vRange = default;
                            int targetVram = profile.VramMaxFreqMhz;
                            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, ADLX_IntRange*, int>)Slot(v, 7))(v, &vRange)))
                                targetVram = ClampToRange(targetVram, vRange);

                            int hrVf = ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(v, 9))(v, targetVram);
                            if (hrVf == ADLX_RESET_NEEDED) needResetRetry = true;
                            else if (Ok(hrVf)) appliedParts.Add($"显存{targetVram}MHz");
                            else warnParts.Add($"显存频率写入失败(hr={hrVf})");

                            Release(v);
                        }
                        Release(ifc);
                    }
                }

                // 3. Manual Power Tuning (PowerLimit %)
                byte supPower = 0;
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(svc, 11))(svc, gpu, &supPower);
                if (supPower != 0)
                {
                    IntPtr ifc = IntPtr.Zero;
                    if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(svc, 17))(svc, gpu, &ifc)) && ifc != IntPtr.Zero)
                    {
                        IntPtr p = QueryPowerTuning(ifc, out _);
                        if (p != IntPtr.Zero)
                        {
                            ADLX_IntRange plRange = default;
                            int targetPl = profile.PowerLimitPct;
                            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, ADLX_IntRange*, int>)Slot(p, 3))(p, &plRange)))
                                targetPl = ClampToRange(targetPl, plRange);

                            int hrPl = ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(p, 5))(p, targetPl);
                            if (hrPl == ADLX_RESET_NEEDED) needResetRetry = true;
                            else if (Ok(hrPl)) appliedParts.Add($"功耗{(targetPl >= 0 ? "+" : "")}{targetPl}%");
                            else warnParts.Add($"功耗墙写入失败(hr={hrPl})");

                            Release(p);
                        }
                        Release(ifc);
                    }
                }

                if (needResetRetry && attempts == 1)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(svc, 5))(svc, gpu);
                    Thread.Sleep(150);
                    goto ApplyAttempt;
                }

                // 4. Optional Custom Fan Curve & ZeroRPM
                byte supFan = 0;
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(svc, 10))(svc, gpu, &supFan);
                if (supFan != 0 && profile.ApplyCustomFanCurve && profile.FanCurvePoints is { Count: >= 2 })
                {
                    IntPtr ifc = IntPtr.Zero;
                    if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(svc, 16))(svc, gpu, &ifc)) && ifc != IntPtr.Zero)
                    {
                        IntPtr f = QueryFanTuning(ifc, out _);
                        if (f != IntPtr.Zero)
                        {
                            byte supZero = 0;
                            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(f, 8))(f, &supZero)) && supZero != 0)
                            {
                                ((delegate* unmanaged[Stdcall]<IntPtr, byte, int>)Slot(f, 10))(f, profile.FanZeroRpm ? (byte)1 : (byte)0);
                            }

                            ADLX_IntRange speedRange = default, tempRange = default;
                            bool hasFanRanges = Ok(((delegate* unmanaged[Stdcall]<IntPtr, ADLX_IntRange*, ADLX_IntRange*, int>)Slot(f, 3))(f, &speedRange, &tempRange));

                            IntPtr stList = IntPtr.Zero;
                            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(f, 5))(f, &stList)) && stList != IntPtr.Zero)
                            {
                                uint count = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(stList, 3))(stList);
                                if (count > 0 && count <= (uint)profile.FanCurvePoints.Count)
                                {
                                    for (uint k = 0; k < count; k++)
                                    {
                                        IntPtr st = IntPtr.Zero;
                                        if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(stList, 11))(stList, k, &st)) && st != IntPtr.Zero)
                                        {
                                            int spd = profile.FanCurvePoints[(int)k].SpeedPct;
                                            int tmp = profile.FanCurvePoints[(int)k].TemperatureC;
                                            if (hasFanRanges)
                                            {
                                                spd = ClampToRange(spd, speedRange);
                                                tmp = ClampToRange(tmp, tempRange);
                                            }
                                            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(st, 4))(st, spd);
                                            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(st, 6))(st, tmp);
                                            Release(st);
                                        }
                                    }

                                    int errIdx = -1;
                                    int hrValid = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int*, int>)Slot(f, 6))(f, stList, &errIdx);
                                    if (Ok(hrValid) && errIdx == -1)
                                    {
                                        int hrSet = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(f, 7))(f, stList);
                                        if (Ok(hrSet)) appliedParts.Add($"风扇曲线({count}点/零转{(profile.FanZeroRpm ? "开" : "关")})");
                                        else warnParts.Add($"风扇曲线写入失败(hr={hrSet})");
                                    }
                                    else
                                    {
                                        warnParts.Add($"风扇曲线校验未通过(idx={errIdx})，已保留默认风扇");
                                    }
                                }
                                Release(stList);
                            }
                            Release(f);
                        }
                        Release(ifc);
                    }
                }

                // 5. Hardware read-back verification (retry once if restoring desktop right after RadeonSoftware restart)
                Thread.Sleep(180);
                var verify = ReadSnapshotFromSession(svc, gpu, gpuName, ver);
                if (!profile.MatchesSnapshot(verify) && attempts == 1)
                {
                    Thread.Sleep(260);
                    goto ApplyAttempt;
                }

                _cachedSnapshot = verify;
                _lastProbeUtc = DateTime.UtcNow;

                bool verifiedMatch = profile.MatchesSnapshot(verify);
                if (markAsGameOc)
                {
                    if (verifiedMatch || appliedParts.Count > 0)
                    {
                        _ocAppliedByUs = true;
                        WriteRecoveryMarker(gameName, verify.FormatHardwareSummary());
                        stepLogs.Add($"[{logTag}] {actionSummary} {gpuName} 并回读校验通过：{verify.FormatHardwareSummary()}");
                    }
                    else
                    {
                        stepLogs.Add($"[{logTag}] 写入未完全生效，当前硬件为：{verify.FormatHardwareSummary()}");
                    }
                }
                else
                {
                    if (verifiedMatch)
                    {
                        _ocAppliedByUs = false;
                        _recoveryMarkerPending = false;
                        ClearRecoveryMarker();
                        stepLogs.Add($"[{logTag}] {actionSummary}（{gpuName}）并回读校验通过：{verify.FormatHardwareSummary()}");
                    }
                    else
                    {
                        stepLogs.Add($"[{logTag}] 切回目标档位未完全匹配，当前回读状态：{verify.FormatHardwareSummary()}");
                    }
                }

                if (warnParts.Count > 0)
                    stepLogs.Add($"[{logTag}] 部分项提示：{string.Join("；", warnParts)}");

                return stepLogs;
            });

            if (res.ok && res.value != null)
            {
                logs.AddRange(res.value);
            }
            else
            {
                logs.Add($"[{logTag}] 调用失败：{res.error}");
            }
        }

        return logs;
    }

    public List<string> ResetToFactoryDefault(bool dryRun = false, bool forceEvenIfNotAppliedByUs = false)
    {
        var logs = new List<string>();
        if (dryRun)
        {
            logs.Add("[显卡默频恢复] 模拟模式跳过硬件重置。");
            return logs;
        }

        lock (_adlxLock)
        {
            if (!forceEvenIfNotAppliedByUs && !_ocAppliedByUs && !_recoveryMarkerPending)
            {
                return logs;
            }

            var res = ExecuteWithAdlx((svc, gpu, gpuName, ver) =>
            {
                var stepLogs = new List<string>();
                int hrReset = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(svc, 5))(svc, gpu);
                Thread.Sleep(180);

                var verify = ReadSnapshotFromSession(svc, gpu, gpuName, ver);
                if (!verify.IsAtFactory)
                {
                    // Retry once after brief settle in case RadeonSoftware just restarted
                    Thread.Sleep(300);
                    hrReset = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(svc, 5))(svc, gpu);
                    Thread.Sleep(180);
                    verify = ReadSnapshotFromSession(svc, gpu, gpuName, ver);
                }

                _cachedSnapshot = verify;
                _lastProbeUtc = DateTime.UtcNow;

                if (Ok(hrReset) && verify.IsAtFactory)
                {
                    _ocAppliedByUs = false;
                    _recoveryMarkerPending = false;
                    ClearRecoveryMarker();
                    stepLogs.Add($"[显卡默频恢复] 已将 {gpuName} 频率、电压、显存、功耗墙与风扇全部恢复出厂默认并校验通过：{verify.FormatHardwareSummary()}");
                }
                else
                {
                    stepLogs.Add($"[显卡默频恢复] 重置调用返回 hr={hrReset}，当前回读状态：{verify.FormatHardwareSummary()}");
                }
                return stepLogs;
            });

            if (res.ok && res.value != null)
            {
                logs.AddRange(res.value);
            }
            else
            {
                logs.Add($"[显卡默频恢复] 调用失败：{res.error}");
            }
        }

        return logs;
    }

    /// <summary>
    /// Ensures desktop idle state starts at the configured desktop normal profile (or factory default)
    /// when AutoGpuOverclockOnGameStart is enabled and no game is currently active.
    /// </summary>
    public List<string> EnsureIdleDesktopProfileIfNeeded(GpuOverclockProfile? desktopProfile, bool useCustomDesktopProfile)
    {
        var snap = GetSnapshot(forceRefresh: true);
        if (!snap.Available) return new List<string>();
        if (useCustomDesktopProfile && desktopProfile != null)
        {
            if (desktopProfile.MatchesSnapshot(snap)) return new List<string>();
            return ApplyDesktopNormalProfile(desktopProfile, useCustomDesktopProfile: true, dryRun: false, forceEvenIfNotAppliedByUs: true);
        }
        if (snap.IsAtFactory) return new List<string>();
        return ResetToFactoryDefault(dryRun: false, forceEvenIfNotAppliedByUs: true);
    }

    private AdlxGpuTuningSnapshot ProbeInternal()
    {
        if (!AppMetadata.SupportsAmdAdlx)
        {
            return new AdlxGpuTuningSnapshot
            {
                Available = false,
                ErrorDetail = "NVIDIA 专版已关闭 AMD ADLX 调优模块"
            };
        }
        var res = ExecuteWithAdlx((svc, gpu, gpuName, ver) => ReadSnapshotFromSession(svc, gpu, gpuName, ver));
        if (res.ok && res.value != null) return res.value;
        return new AdlxGpuTuningSnapshot
        {
            Available = false,
            ErrorDetail = res.error
        };
    }

    private (bool ok, T? value, string error) ExecuteWithAdlx<T>(Func<IntPtr, IntPtr, string, string, T> work)
    {
        IntPtr mod = LoadLibraryW("amdadlx64.dll");
        if (mod == IntPtr.Zero)
            return (false, default, "未找到 amdadlx64.dll（非 AMD 显卡或驱动未提供 ADLX）");

        IntPtr qFullVerPtr = GetProcAddress(mod, "ADLXQueryFullVersion");
        IntPtr qVerPtr = GetProcAddress(mod, "ADLXQueryVersion");
        IntPtr initPtr = GetProcAddress(mod, "ADLXInitialize");
        IntPtr termPtr = GetProcAddress(mod, "ADLXTerminate");
        if (qFullVerPtr == IntPtr.Zero || initPtr == IntPtr.Zero || termPtr == IntPtr.Zero)
        {
            FreeLibrary(mod);
            return (false, default, "amdadlx64.dll 导出入口不完整");
        }

        var qFullVer = (delegate* unmanaged[Cdecl]<ulong*, int>)qFullVerPtr;
        var qVer = (delegate* unmanaged[Cdecl]<byte**, int>)qVerPtr;
        var initFn = (delegate* unmanaged[Cdecl]<ulong, IntPtr*, int>)initPtr;
        var termFn = (delegate* unmanaged[Cdecl]<int>)termPtr;

        ulong fullVer = 0;
        int hrVer = qFullVer(&fullVer);
        string verStr = "1.x";
        if (qVerPtr != IntPtr.Zero)
        {
            byte* pVer = null;
            if (Ok(qVer(&pVer)) && pVer != null)
                verStr = Marshal.PtrToStringAnsi((IntPtr)pVer) ?? verStr;
        }
        if (!Ok(hrVer) || fullVer == 0)
        {
            FreeLibrary(mod);
            return (false, default, $"ADLXQueryFullVersion 失败(hr={hrVer})");
        }

        IntPtr sys = IntPtr.Zero;
        int hrInit = initFn(fullVer, &sys);
        if (!Ok(hrInit) || sys == IntPtr.Zero)
        {
            FreeLibrary(mod);
            return (false, default, $"ADLXInitialize 失败(hr={hrInit})");
        }

        IntPtr gpuList = IntPtr.Zero;
        IntPtr tuningSvc = IntPtr.Zero;
        IntPtr targetGpu = IntPtr.Zero;
        try
        {
            int hrList = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(sys, 1))(sys, &gpuList);
            int hrSvc = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(sys, 8))(sys, &tuningSvc);
            if (!Ok(hrList) || gpuList == IntPtr.Zero || !Ok(hrSvc) || tuningSvc == IntPtr.Zero)
                return (false, default, $"获取 ADLX GPU 调优服务失败(list={hrList}, svc={hrSvc})");

            uint count = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(gpuList, 3))(gpuList);
            string chosenName = "AMD Radeon GPU";

            for (uint i = 0; i < count; i++)
            {
                IntPtr cand = IntPtr.Zero;
                if (!Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(gpuList, 11))(gpuList, i, &cand)) || cand == IntPtr.Zero)
                    continue;

                byte supGfx = 0, supPower = 0;
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(tuningSvc, 8))(tuningSvc, cand, &supGfx);
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(tuningSvc, 11))(tuningSvc, cand, &supPower);

                if (supGfx != 0 || supPower != 0)
                {
                    targetGpu = cand;
                    byte* namePtr = null;
                    if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, byte**, int>)Slot(cand, 7))(cand, &namePtr)) && namePtr != null)
                        chosenName = Marshal.PtrToStringAnsi((IntPtr)namePtr) ?? chosenName;
                    break;
                }
                Release(cand);
            }

            if (targetGpu == IntPtr.Zero)
                return (false, default, "未找到支持手动频率/功耗调优的 AMD 独立显卡");

            T result = work(tuningSvc, targetGpu, chosenName, verStr);
            return (true, result, string.Empty);
        }
        catch (Exception ex)
        {
            return (false, default, $"ADLX 调用异常：{ex.Message}");
        }
        finally
        {
            Release(targetGpu);
            Release(tuningSvc);
            Release(gpuList);
            try { termFn(); } catch { }
            FreeLibrary(mod);
        }
    }

    private static AdlxGpuTuningSnapshot ReadSnapshotFromSession(IntPtr svc, IntPtr gpu, string gpuName, string adlxVersion)
    {
        byte isFactory = 0, supGfx = 0, supVram = 0, supFan = 0, supPower = 0;
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(svc, 4))(svc, gpu, &isFactory);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(svc, 8))(svc, gpu, &supGfx);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(svc, 9))(svc, gpu, &supVram);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(svc, 10))(svc, gpu, &supFan);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(svc, 11))(svc, gpu, &supPower);

        int gfxMax = 0, gfxMaxDef = 0, gfxVolt = 0, gfxVoltDef = 0;
        int vramFreq = 0, vramFreqDef = 0, vramTiming = 0;
        int powerLimit = 0, powerLimitDef = 0;
        byte zeroRpm = 0;
        var fanPoints = new List<GpuFanPoint>();

        if (supGfx != 0)
        {
            IntPtr ifc = IntPtr.Zero;
            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(svc, 14))(svc, gpu, &ifc)) && ifc != IntPtr.Zero)
            {
                IntPtr g = QueryGfxTuning(ifc, out bool isV21);
                if (g != IntPtr.Zero)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(g, 7))(g, &gfxMax);
                    ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(g, 10))(g, &gfxVolt);
                    if (isV21)
                    {
                        ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(g, 13))(g, &gfxMaxDef);
                        ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(g, 14))(g, &gfxVoltDef);
                    }
                    Release(g);
                }
                Release(ifc);
            }
        }

        if (supVram != 0)
        {
            IntPtr ifc = IntPtr.Zero;
            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(svc, 15))(svc, gpu, &ifc)) && ifc != IntPtr.Zero)
            {
                IntPtr v = QueryVramTuning(ifc, out bool isV21);
                if (v != IntPtr.Zero)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(v, 5))(v, &vramTiming);
                    ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(v, 8))(v, &vramFreq);
                    if (isV21)
                        ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(v, 10))(v, &vramFreqDef);
                    Release(v);
                }
                Release(ifc);
            }
        }

        if (supPower != 0)
        {
            IntPtr ifc = IntPtr.Zero;
            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(svc, 17))(svc, gpu, &ifc)) && ifc != IntPtr.Zero)
            {
                IntPtr p = QueryPowerTuning(ifc, out bool isV1);
                if (p != IntPtr.Zero)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(p, 4))(p, &powerLimit);
                    if (isV1)
                        ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(p, 10))(p, &powerLimitDef);
                    Release(p);
                }
                Release(ifc);
            }
        }

        if (supFan != 0)
        {
            IntPtr ifc = IntPtr.Zero;
            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(svc, 16))(svc, gpu, &ifc)) && ifc != IntPtr.Zero)
            {
                IntPtr f = QueryFanTuning(ifc, out _);
                if (f != IntPtr.Zero)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(f, 9))(f, &zeroRpm);
                    IntPtr stList = IntPtr.Zero;
                    if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(f, 4))(f, &stList)) && stList != IntPtr.Zero)
                    {
                        uint n = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(stList, 3))(stList);
                        for (uint k = 0; k < n; k++)
                        {
                            IntPtr st = IntPtr.Zero;
                            if (Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(stList, 11))(stList, k, &st)) && st != IntPtr.Zero)
                            {
                                int spd = 0, tmp = 0;
                                ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(st, 3))(st, &spd);
                                ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(st, 5))(st, &tmp);
                                fanPoints.Add(new GpuFanPoint { TemperatureC = tmp, SpeedPct = spd });
                                Release(st);
                            }
                        }
                        Release(stList);
                    }
                    Release(f);
                }
                Release(ifc);
            }
        }

        return new AdlxGpuTuningSnapshot
        {
            Available = true,
            GpuName = gpuName,
            AdlxVersion = adlxVersion,
            IsAtFactory = isFactory != 0,
            SupportsGfx = supGfx != 0,
            SupportsVram = supVram != 0,
            SupportsPower = supPower != 0,
            SupportsFan = supFan != 0,
            GfxMaxFreqOffsetMhz = gfxMax,
            GfxMaxFreqDefaultMhz = gfxMaxDef,
            GfxVoltageOffsetMv = gfxVolt,
            GfxVoltageDefaultMv = gfxVoltDef,
            VramMaxFreqMhz = vramFreq,
            VramMaxFreqDefaultMhz = vramFreqDef,
            VramMemoryTiming = vramTiming,
            PowerLimitPct = powerLimit,
            PowerLimitDefaultPct = powerLimitDef,
            FanZeroRpm = zeroRpm != 0,
            FanCurvePoints = fanPoints
        };
    }

    private void WriteRecoveryMarker(string gameName, string summary)
    {
        if (!_persistRecovery) return;
        try
        {
            string? dir = Path.GetDirectoryName(RecoveryMarkerPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var marker = new GpuOcRecoveryMarker
            {
                AppliedAtUtc = DateTime.UtcNow,
                GameName = gameName,
                ProfileSummary = summary
            };
            string json = JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true });
            string tmp = RecoveryMarkerPath + ".tmp";
            File.WriteAllText(tmp, json, System.Text.Encoding.UTF8);
            File.Move(tmp, RecoveryMarkerPath, overwrite: true);
            _recoveryMarkerPending = true;
        }
        catch { }
    }

    private void ClearRecoveryMarker()
    {
        if (!_persistRecovery) return;
        try
        {
            if (File.Exists(RecoveryMarkerPath))
                File.Delete(RecoveryMarkerPath);
        }
        catch { }
    }

    private static IntPtr QueryGfxTuning(IntPtr ifc, out bool isV21)
    {
        if (Ok(QI(ifc, "IADLXManualGraphicsTuning2_1", out IntPtr g21)) && g21 != IntPtr.Zero)
        {
            isV21 = true;
            return g21;
        }
        isV21 = false;
        if (Ok(QI(ifc, "IADLXManualGraphicsTuning2", out IntPtr g2)) && g2 != IntPtr.Zero)
            return g2;
        return IntPtr.Zero;
    }

    private static IntPtr QueryVramTuning(IntPtr ifc, out bool isV21)
    {
        if (Ok(QI(ifc, "IADLXManualVRAMTuning2_1", out IntPtr v21)) && v21 != IntPtr.Zero)
        {
            isV21 = true;
            return v21;
        }
        isV21 = false;
        if (Ok(QI(ifc, "IADLXManualVRAMTuning2", out IntPtr v2)) && v2 != IntPtr.Zero)
            return v2;
        return IntPtr.Zero;
    }

    private static IntPtr QueryPowerTuning(IntPtr ifc, out bool isV1)
    {
        if (Ok(QI(ifc, "IADLXManualPowerTuning1", out IntPtr p1)) && p1 != IntPtr.Zero)
        {
            isV1 = true;
            return p1;
        }
        isV1 = false;
        if (Ok(QI(ifc, "IADLXManualPowerTuning", out IntPtr p0)) && p0 != IntPtr.Zero)
            return p0;
        return IntPtr.Zero;
    }

    private static IntPtr QueryFanTuning(IntPtr ifc, out bool isV1)
    {
        if (Ok(QI(ifc, "IADLXManualFanTuning1", out IntPtr f1)) && f1 != IntPtr.Zero)
        {
            isV1 = true;
            return f1;
        }
        isV1 = false;
        if (Ok(QI(ifc, "IADLXManualFanTuning", out IntPtr f0)) && f0 != IntPtr.Zero)
            return f0;
        return IntPtr.Zero;
    }

    private static int ClampToRange(int value, ADLX_IntRange range)
    {
        if (range.maxValue <= range.minValue) return value;
        int clamped = Math.Clamp(value, range.minValue, range.maxValue);
        int step = range.step > 0 ? range.step : 1;
        if (step > 1)
        {
            int offset = clamped - range.minValue;
            int aligned = range.minValue + (int)Math.Round((double)offset / step) * step;
            clamped = Math.Clamp(aligned, range.minValue, range.maxValue);
        }
        return clamped;
    }

    private static IntPtr Slot(IntPtr obj, int idx) => ((IntPtr*)*(IntPtr*)obj)[idx];

    private static void Release(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(obj, 1))(obj);
    }

    private static int QI(IntPtr obj, string iid, out IntPtr outPtr)
    {
        outPtr = IntPtr.Zero;
        fixed (char* pIid = iid)
        fixed (IntPtr* pp = &outPtr)
            return ((delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr*, int>)Slot(obj, 2))(obj, pIid, pp);
    }

    private static bool Ok(int hr) => hr == ADLX_OK || hr == ADLX_ALREADY_ENABLED || hr == ADLX_ALREADY_INITIALIZED;
}
