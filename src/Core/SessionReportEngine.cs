using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FullThrottleGameMode.Core;

public sealed class GameSessionReport
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string GameName { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public BoostMode Mode { get; set; } = BoostMode.Normal;
    public DateTime StartedAt { get; set; }
    public DateTime EndedAt { get; set; }
    public int DurationSeconds { get; set; }

    // 1. FPS (PresentMon Displayed primary, RTSS fallback)
    public bool HasFpsData { get; set; }
    public string FpsSource { get; set; } = "未采到帧率";
    public long ValidFrameCount { get; set; }
    public double AvgFps { get; set; }
    public double OnePercentLowFps { get; set; }
    public double PointOnePercentLowFps { get; set; }

    // 2. GPU Power (RX 9070 XT ADL2 Sensor 73) & Peak Thermal/VRAM context
    public bool HasGpuPowerData { get; set; }
    public int GpuPowerSamples { get; set; }
    public double GpuPowerAvgW { get; set; }
    public double GpuPowerMaxW { get; set; }
    public double GpuPowerMinW { get; set; }
    public int GpuTempMaxC { get; set; }
    public int GpuHotspotMaxC { get; set; }
    public double PeakVramGameGb { get; set; }
    public double PeakVramAvailGb { get; set; }

    // 3. CPU Power & CPU Temp (14700KF LHM Package sensors) & Clock/Load context
    public bool HasCpuPowerData { get; set; }
    public int CpuPowerSamples { get; set; }
    public double CpuPowerAvgW { get; set; }
    public double CpuPowerMaxW { get; set; }
    public double CpuPowerMinW { get; set; }

    public bool HasCpuTempData { get; set; }
    public int CpuTempSamples { get; set; }
    public double CpuTempMaxC { get; set; }
    public double CpuTempMinC { get; set; }
    public double CpuTempAvgC { get; set; }

    public double CpuPeakClockMhz { get; set; }
    public double CpuAvgLoadPct { get; set; }

    [JsonIgnore] public bool IsPs5Mode => Mode == BoostMode.ExtremePs5;
    [JsonIgnore] public string ModeLabel => IsPs5Mode ? "PS5 极限" : "普通模式";

    [JsonIgnore]
    public string DurationDisplay
    {
        get
        {
            var ts = TimeSpan.FromSeconds(Math.Max(0, DurationSeconds));
            if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours} 小时 {ts.Minutes} 分";
            if (ts.TotalMinutes >= 1) return $"{ts.Minutes} 分 {ts.Seconds} 秒";
            return $"{ts.Seconds} 秒";
        }
    }

    [JsonIgnore]
    public string DateTimeDisplay => $"{StartedAt:MM-dd HH:mm} · {DurationDisplay}";

    [JsonIgnore]
    public string TimeRangeDisplay => $"{StartedAt:yyyy-MM-dd HH:mm:ss} ~ {EndedAt:HH:mm:ss}（共 {DurationDisplay}）";

    [JsonIgnore]
    public string ListQuickSummary
    {
        get
        {
            string fps = HasFpsData ? $"{AvgFps:F0}/{OnePercentLowFps:F0} FPS" : "无帧率";
            string gpu = HasGpuPowerData ? $"GPU {GpuPowerAvgW:F0}W" : "GPU --";
            string cpu = HasCpuTempData ? $"CPU {CpuTempMaxC:F0}°C" : (HasCpuPowerData ? $"CPU {CpuPowerAvgW:F0}W" : "CPU --");
            return $"{fps} · {gpu} · {cpu}";
        }
    }

    public string FormatPlainTextReport()
    {
        var sb = new StringBuilder(640);
        sb.AppendLine($"================ {AppMetadata.AppName} 游戏性能报告 ================");
        sb.AppendLine($"游戏名称：{GameName}");
        sb.AppendLine($"运行档位：{ModeLabel}");
        sb.AppendLine($"游玩时段：{TimeRangeDisplay}");
        sb.AppendLine();
        sb.AppendLine("1. 帧率表现 (FPS)");
        if (HasFpsData)
        {
            sb.AppendLine($"   平均帧 (AVG)   ：{AvgFps:F1} FPS");
            sb.AppendLine($"   1% Low 帧      ：{OnePercentLowFps:F1} FPS");
            if (PointOnePercentLowFps > 0)
                sb.AppendLine($"   0.1% Low 帧    ：{PointOnePercentLowFps:F1} FPS");
            sb.AppendLine($"   数据来源与样本 ：{FpsSource}（有效 {ValidFrameCount:N0} 帧）");
        }
        else
        {
            sb.AppendLine("   本次未采到有效 3D 帧率（可能未挂载 RTSS/PresentMon 或游玩时间过短）");
        }
        sb.AppendLine();
        sb.AppendLine("2. 显卡功耗 (GPU)");
        if (HasGpuPowerData)
        {
            sb.AppendLine($"   平均功耗       ：{GpuPowerAvgW:F1} W");
            sb.AppendLine($"   最高功耗       ：{GpuPowerMaxW:F0} W");
            sb.AppendLine($"   最低功耗       ：{GpuPowerMinW:F0} W");
            if (GpuTempMaxC > 0 || GpuHotspotMaxC > 0)
                sb.AppendLine($"   最高温度       ：核心 {GpuTempMaxC}°C / 热点 {GpuHotspotMaxC}°C");
            if (PeakVramAvailGb > 0.1)
                sb.AppendLine($"   峰值显存占用   ：{PeakVramGameGb:F1} / {PeakVramAvailGb:F1} G");
        }
        else
        {
            sb.AppendLine("   本次未采到有效显卡功耗样本");
        }
        sb.AppendLine();
        sb.AppendLine("3. CPU 功耗与温度");
        if (HasCpuPowerData)
        {
            sb.AppendLine($"   CPU 平均功耗   ：{CpuPowerAvgW:F1} W（最高 {CpuPowerMaxW:F1} W / 最低 {CpuPowerMinW:F1} W）");
        }
        else
        {
            sb.AppendLine("   CPU 功耗       ：本次未采到封装功耗样本");
        }
        if (HasCpuTempData)
        {
            sb.AppendLine($"   CPU 温度       ：最高 {CpuTempMaxC:F1}°C / 最低 {CpuTempMinC:F1}°C（平均 {CpuTempAvgC:F1}°C）");
        }
        else
        {
            sb.AppendLine("   CPU 温度       ：本次未采到封装温度样本");
        }
        if (CpuPeakClockMhz > 0)
            sb.AppendLine($"   P 核峰值频率   ：{CpuPeakClockMhz:F0} MHz（平均总负载 {CpuAvgLoadPct:F0}%）");
        sb.AppendLine("==========================================================");
        return sb.ToString();
    }
}

/// <summary>
/// Fixed-memory (40 KB) 0.1 ms frametime histogram supporting multi-hour sessions with zero GC pressure.
/// Computes exact harmonic average FPS and exact 99th / 99.9th percentile low FPS.
/// </summary>
internal sealed class FrametimeHistogram
{
    private const int MinBucket = 10;     // 1.0 ms (1000 FPS)
    private const int MaxBucket = 10000;  // 1000.0 ms (1 FPS)
    private readonly uint[] _buckets = new uint[MaxBucket + 1];
    private long _count;
    private double _sumMs;

    public long Count => _count;

    public void Reset()
    {
        Array.Clear(_buckets, 0, _buckets.Length);
        _count = 0;
        _sumMs = 0;
    }

    public void AddFrame(double frametimeMs)
    {
        if (!double.IsFinite(frametimeMs) || frametimeMs < 1.0 || frametimeMs > 1000.0) return;
        int idx = (int)Math.Clamp(Math.Round(frametimeMs * 10.0), MinBucket, MaxBucket);
        _buckets[idx]++;
        _count++;
        _sumMs += frametimeMs;
    }

    public void AddWeightedInterval(double avgFrametimeMs, int frameWeight)
    {
        if (frameWeight <= 0 || !double.IsFinite(avgFrametimeMs) || avgFrametimeMs < 1.0 || avgFrametimeMs > 1000.0) return;
        int idx = (int)Math.Clamp(Math.Round(avgFrametimeMs * 10.0), MinBucket, MaxBucket);
        uint w = (uint)Math.Min(frameWeight, 1000);
        _buckets[idx] += w;
        _count += w;
        _sumMs += avgFrametimeMs * w;
    }

    public double ComputeAvgFps() => _count > 0 && _sumMs > 0 ? (1000.0 * _count) / _sumMs : 0;

    public double ComputePercentileLowFps(double percentile, long minFrames = 30)
    {
        if (_count < minFrames) return 0;
        long targetRank = (long)Math.Ceiling(_count * (percentile / 100.0));
        if (targetRank < 1) targetRank = 1;
        if (targetRank > _count) targetRank = _count;

        long seen = 0;
        for (int b = MinBucket; b <= MaxBucket; b++)
        {
            uint c = _buckets[b];
            if (c == 0) continue;
            seen += c;
            if (seen >= targetRank)
            {
                double ftMs = b / 10.0;
                return ftMs > 0 ? 1000.0 / ftMs : 0;
            }
        }
        return 0;
    }
}

internal struct MetricAccumulator
{
    public int Count;
    public double Sum;
    public double Min;
    public double Max;

    public void Add(double value)
    {
        if (!double.IsFinite(value)) return;
        if (Count == 0)
        {
            Min = value;
            Max = value;
        }
        else
        {
            if (value < Min) Min = value;
            if (value > Max) Max = value;
        }
        Sum += value;
        Count++;
    }

    public readonly double Avg => Count > 0 ? Sum / Count : 0;

    public void Reset()
    {
        Count = 0;
        Sum = 0;
        Min = 0;
        Max = 0;
    }
}

/// <summary>
/// Records per-session FPS (PresentMon PMDPSharedMemory primary + RTSS fallback),
/// GPU board power (AMD ADL2), and CPU package power/temperature (LHMDPSharedMemory)
/// silently during gameplay and persists reports for on-demand viewing inside FullThrottleGameMode.
/// </summary>
public sealed class SessionReportEngine
{
    private const uint FileMapRead = 0x0004;
    private const uint PmdpSignature = 0x504D4450; // 'PMDP'
    private const int MaxStoredReports = 50;
    private const double WarmupSeconds = 5.0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMappingW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint high, uint low, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    // Byte-verified against live RTSS PresentMonDataProvider (entrySize = 488, V1 = 384, V2 = 104)
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private unsafe struct PmFrameDataV1
    {
        public fixed byte Application[260];
        public uint ProcessID;
        public ulong SwapChainAddress;
        public uint Runtime;
        public int SyncInterval;
        public uint PresentFlags;
        public uint Dropped;
        public double TimeInSeconds;
        public double msInPresentAPI;
        public double msBetweenPresents;
        public uint AllowsTearing;
        public uint PresentMode;
        public double msUntilRenderComplete;
        public double msUntilDisplayed;
        public double msBetweenDisplayChange;
        public double msUntilRenderStart;
        public ulong qpcTime;
        public double msSinceInput;
        public double msGpuActive;
        public double msGpuVideoActive;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct PmFrameDataV2
    {
        public ulong CPUStart;
        public double Frametime;
        public double CPUBusy;
        public double CPUWait;
        public double GPULatency;
        public double GPUTime;
        public double GPUBusy;
        public double VideoBusy;
        public double GPUWait;
        public double DisplayLatency;
        public double DisplayedTime;
        public double AnimationError;
        public double ClickToPhotonLatency;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct PmdpFrameData
    {
        public PmFrameDataV1 data1;
        public PmFrameDataV2 data2;
    }

    private readonly object _sync = new();
    private readonly bool _persistState;
    private readonly string _storagePath;
    private readonly string _exportDir;
    private readonly List<GameSessionReport> _reports = new();

    // Active recording state
    private bool _isRecording;
    private bool _isDryRun;
    private string _gameName = string.Empty;
    private string _processName = string.Empty;
    private int _gamePid;
    private BoostMode _mode;
    private DateTime _startedAt;

    private readonly FrametimeHistogram _pmHistogram = new();
    private readonly FrametimeHistogram _rtssHistogram = new();
    private bool _pmdpCursorInitialized;
    private uint _pmdpLastFrameCount;
    private uint _rtssLastTime1;

    // Separate warmup (<5s) vs steady (>=5s) so 1-second launch desktop idle doesn't distort Min Power/Temp
    private MetricAccumulator _gpuPwrWarmup, _gpuPwrSteady;
    private MetricAccumulator _cpuPwrWarmup, _cpuPwrSteady;
    private MetricAccumulator _cpuTempWarmup, _cpuTempSteady;
    private MetricAccumulator _cpuLoadAll;
    private int _gpuTempMaxC;
    private int _gpuHotspotMaxC;
    private double _peakVramGameGb;
    private double _peakVramAvailGb;
    private double _cpuPeakClockMhz;

    public event Action<GameSessionReport>? OnReportSaved;

    public string StoragePath => _storagePath;
    public string ExportDirectory => _exportDir;
    public bool IsRecording { get { lock (_sync) return _isRecording; } }

    public SessionReportEngine(bool persistState = true, string? customStoragePath = null)
    {
        _persistState = persistState;
        string appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FullThrottleGameMode");
        _storagePath = customStoragePath ?? Path.Combine(appDir, "session_reports.json");
        _exportDir = Path.Combine(Path.GetDirectoryName(_storagePath) ?? appDir, "reports");
        LoadFromDisk();
    }

    public List<GameSessionReport> GetReportsSnapshot()
    {
        lock (_sync)
            return _reports.ToList();
    }

    public GameSessionReport? GetLiveSessionPreview()
    {
        lock (_sync)
        {
            if (!_isRecording) return null;
            return BuildReportLocked(DateTime.Now);
        }
    }

    public void StartSession(string gameName, int gamePid, string gameExePath, BoostMode mode, bool dryRun = false)
    {
        lock (_sync)
        {
            _isRecording = true;
            _isDryRun = dryRun;
            _gameName = string.IsNullOrWhiteSpace(gameName) ? "未知游戏" : gameName;
            _processName = !string.IsNullOrWhiteSpace(gameExePath)
                ? Path.GetFileNameWithoutExtension(gameExePath)
                : string.Empty;
            _gamePid = gamePid;
            _mode = mode;
            _startedAt = DateTime.Now;

            _pmHistogram.Reset();
            _rtssHistogram.Reset();
            _pmdpCursorInitialized = false;
            _pmdpLastFrameCount = 0;
            _rtssLastTime1 = 0;

            _gpuPwrWarmup.Reset();
            _gpuPwrSteady.Reset();
            _cpuPwrWarmup.Reset();
            _cpuPwrSteady.Reset();
            _cpuTempWarmup.Reset();
            _cpuTempSteady.Reset();
            _cpuLoadAll.Reset();

            _gpuTempMaxC = 0;
            _gpuHotspotMaxC = 0;
            _peakVramGameGb = 0;
            _peakVramAvailGb = 0;
            _cpuPeakClockMhz = 0;

            if (!dryRun)
            {
                // Snap cursor to current PresentMon frame count so pre-session ring entries are skipped cleanly
                InitializePresentMonCursorLocked();
            }
        }
    }

    public void UpdateAttachedGame(string gameName, int gamePid, string gameExePath)
    {
        lock (_sync)
        {
            if (!_isRecording) return;
            if (!string.IsNullOrWhiteSpace(gameName)) _gameName = gameName;
            if (gamePid > 0) _gamePid = gamePid;
            if (!string.IsNullOrWhiteSpace(gameExePath))
                _processName = Path.GetFileNameWithoutExtension(gameExePath);
        }
    }

    public void RecordSample(TelemetrySnapshot snap)
    {
        if (snap == null) return;
        lock (_sync)
        {
            if (!_isRecording) return;
            double elapsedSec = (DateTime.Now - _startedAt).TotalSeconds;
            bool steady = elapsedSec >= WarmupSeconds;

            RecordHardwareTickLocked(snap, steady);

            if (!_isDryRun)
            {
                PollPresentMonFramesLocked();
                PollRtssFallbackLocked();
                if (TryReadLiveLhmCpuPackage(out double? cpuTempC, out double? cpuPowerW))
                {
                    RecordCpuSensorSampleLocked(cpuTempC, cpuPowerW, steady);
                }
            }
        }
    }

    // Exposed for deterministic unit testing without shared-memory IPC
    internal void RecordSyntheticSample(
        TelemetrySnapshot snap,
        double? cpuTempC,
        double? cpuPowerW,
        double[]? presentMonFrametimesMs,
        bool isSteady)
    {
        lock (_sync)
        {
            if (!_isRecording) return;
            RecordHardwareTickLocked(snap, isSteady);
            RecordCpuSensorSampleLocked(cpuTempC, cpuPowerW, isSteady);
            if (presentMonFrametimesMs != null)
            {
                foreach (double ft in presentMonFrametimesMs)
                    _pmHistogram.AddFrame(ft);
            }
        }
    }

    public GameSessionReport? CompleteSession()
    {
        GameSessionReport? saved = null;
        lock (_sync)
        {
            if (!_isRecording) return null;
            DateTime endedAt = DateTime.Now;
            var report = BuildReportLocked(endedAt);
            bool dryRun = _isDryRun;
            _isRecording = false;

            bool hasEnoughData = report.DurationSeconds >= 8 ||
                                 report.ValidFrameCount >= 30 ||
                                 report.GpuPowerSamples >= 3 ||
                                 report.CpuTempSamples >= 3;

            if (!dryRun && hasEnoughData)
            {
                _reports.Insert(0, report);
                if (_reports.Count > MaxStoredReports)
                    _reports.RemoveRange(MaxStoredReports, _reports.Count - MaxStoredReports);
                SaveToDiskLocked();
                saved = report;
            }
        }

        if (saved != null)
        {
            try { OnReportSaved?.Invoke(saved); } catch { }
        }
        return saved;
    }

    public string ExportReportToTextFile(GameSessionReport report)
    {
        Directory.CreateDirectory(_exportDir);
        string safeName = SanitizeFileName(report.GameName);
        string fileName = $"Game--_{report.StartedAt:yyyyMMdd_HHmmss}_{safeName}.txt";
        string fullPath = Path.Combine(_exportDir, fileName);
        File.WriteAllText(fullPath, report.FormatPlainTextReport(), new UTF8Encoding(false));
        return fullPath;
    }

    public bool DeleteReport(string reportId)
    {
        lock (_sync)
        {
            int removed = _reports.RemoveAll(r => r.Id == reportId);
            if (removed > 0)
            {
                SaveToDiskLocked();
                return true;
            }
            return false;
        }
    }

    private void RecordHardwareTickLocked(TelemetrySnapshot snap, bool steady)
    {
        if (snap.IsAmdAdlActive)
        {
            if (snap.GpuPowerW > 0)
            {
                if (steady) _gpuPwrSteady.Add(snap.GpuPowerW);
                else _gpuPwrWarmup.Add(snap.GpuPowerW);
            }
            if (snap.GpuEdgeTempC > _gpuTempMaxC) _gpuTempMaxC = snap.GpuEdgeTempC;
            if (snap.GpuHotspotTempC > _gpuHotspotMaxC) _gpuHotspotMaxC = snap.GpuHotspotTempC;
        }

        double cpuClk = snap.CpuPeakPCoreMhz > 0 ? snap.CpuPeakPCoreMhz : snap.CpuAvgClockMhz;
        if (cpuClk > _cpuPeakClockMhz) _cpuPeakClockMhz = cpuClk;
        if (!double.IsNaN(snap.CpuTotalLoadPct) && snap.CpuTotalLoadPct >= 0)
            _cpuLoadAll.Add(snap.CpuTotalLoadPct);

        var vm = RtssOverlayBridgeEngine.ComputeVramOsdMetrics(snap, _mode == BoostMode.ExtremePs5, _gamePid);
        if (vm.HasData && vm.GameGb > _peakVramGameGb)
        {
            _peakVramGameGb = vm.GameGb;
            _peakVramAvailGb = vm.AvailableForGameGb;
        }
    }

    private void RecordCpuSensorSampleLocked(double? cpuTempC, double? cpuPowerW, bool steady)
    {
        if (cpuTempC.HasValue && cpuTempC.Value is >= 10.0 and <= 125.0)
        {
            if (steady) _cpuTempSteady.Add(cpuTempC.Value);
            else _cpuTempWarmup.Add(cpuTempC.Value);
        }
        if (cpuPowerW.HasValue && cpuPowerW.Value is >= 1.0 and <= 450.0)
        {
            if (steady) _cpuPwrSteady.Add(cpuPowerW.Value);
            else _cpuPwrWarmup.Add(cpuPowerW.Value);
        }
    }

    private static MetricAccumulator PickBestAccumulator(MetricAccumulator steady, MetricAccumulator warmup)
    {
        if (steady.Count >= 3) return steady;
        if (steady.Count == 0) return warmup;
        if (warmup.Count == 0) return steady;
        return new MetricAccumulator
        {
            Count = steady.Count + warmup.Count,
            Sum = steady.Sum + warmup.Sum,
            Min = Math.Min(steady.Min, warmup.Min),
            Max = Math.Max(steady.Max, warmup.Max)
        };
    }

    private GameSessionReport BuildReportLocked(DateTime endedAt)
    {
        int durationSec = Math.Max(1, (int)Math.Round((endedAt - _startedAt).TotalSeconds));
        var gpuPwr = PickBestAccumulator(_gpuPwrSteady, _gpuPwrWarmup);
        var cpuPwr = PickBestAccumulator(_cpuPwrSteady, _cpuPwrWarmup);
        var cpuTemp = PickBestAccumulator(_cpuTempSteady, _cpuTempWarmup);

        bool usePm = _pmHistogram.Count >= 15;
        bool useRtss = !usePm && _rtssHistogram.Count >= 10;
        var activeHist = usePm ? _pmHistogram : _rtssHistogram;

        var report = new GameSessionReport
        {
            GameName = _gameName,
            ProcessName = _processName,
            Mode = _mode,
            StartedAt = _startedAt,
            EndedAt = endedAt,
            DurationSeconds = durationSec,

            HasFpsData = usePm || useRtss,
            FpsSource = usePm ? "PresentMon 实测" : (useRtss ? "RTSS 实测" : "未采到帧率"),
            ValidFrameCount = activeHist.Count,
            AvgFps = (usePm || useRtss) ? Math.Round(activeHist.ComputeAvgFps(), 1) : 0,
            OnePercentLowFps = (usePm || useRtss) ? Math.Round(activeHist.ComputePercentileLowFps(99.0, 20), 1) : 0,
            PointOnePercentLowFps = (usePm || useRtss) ? Math.Round(activeHist.ComputePercentileLowFps(99.9, 200), 1) : 0,

            HasGpuPowerData = gpuPwr.Count > 0,
            GpuPowerSamples = gpuPwr.Count,
            GpuPowerAvgW = Math.Round(gpuPwr.Avg, 1),
            GpuPowerMaxW = Math.Round(gpuPwr.Max, 1),
            GpuPowerMinW = Math.Round(gpuPwr.Min, 1),
            GpuTempMaxC = _gpuTempMaxC,
            GpuHotspotMaxC = _gpuHotspotMaxC,
            PeakVramGameGb = Math.Round(_peakVramGameGb, 2),
            PeakVramAvailGb = Math.Round(_peakVramAvailGb, 2),

            HasCpuPowerData = cpuPwr.Count > 0,
            CpuPowerSamples = cpuPwr.Count,
            CpuPowerAvgW = Math.Round(cpuPwr.Avg, 1),
            CpuPowerMaxW = Math.Round(cpuPwr.Max, 1),
            CpuPowerMinW = Math.Round(cpuPwr.Min, 1),

            HasCpuTempData = cpuTemp.Count > 0,
            CpuTempSamples = cpuTemp.Count,
            CpuTempMaxC = Math.Round(cpuTemp.Max, 1),
            CpuTempMinC = Math.Round(cpuTemp.Min, 1),
            CpuTempAvgC = Math.Round(cpuTemp.Avg, 1),

            CpuPeakClockMhz = Math.Round(_cpuPeakClockMhz, 0),
            CpuAvgLoadPct = Math.Round(_cpuLoadAll.Avg, 1)
        };
        return report;
    }

    private void InitializePresentMonCursorLocked()
    {
        IntPtr hMap = OpenFileMappingW(FileMapRead, false, "PMDPSharedMemory");
        if (hMap == IntPtr.Zero) return;
        try
        {
            IntPtr p = MapViewOfFile(hMap, FileMapRead, 0, 0, UIntPtr.Zero);
            if (p == IntPtr.Zero) return;
            try
            {
                uint sig = (uint)Marshal.ReadInt32(p, 0);
                if (sig != PmdpSignature) return;
                _pmdpLastFrameCount = (uint)Marshal.ReadInt32(p, 20);
                _pmdpCursorInitialized = true;
            }
            finally { UnmapViewOfFile(p); }
        }
        catch { }
        finally { CloseHandle(hMap); }
    }

    private unsafe void PollPresentMonFramesLocked()
    {
        IntPtr hMap = OpenFileMappingW(FileMapRead, false, "PMDPSharedMemory");
        if (hMap == IntPtr.Zero) return;
        try
        {
            IntPtr p = MapViewOfFile(hMap, FileMapRead, 0, 0, UIntPtr.Zero);
            if (p == IntPtr.Zero) return;
            try
            {
                uint sig = (uint)Marshal.ReadInt32(p, 0);
                if (sig != PmdpSignature) return;

                uint entrySize = (uint)Marshal.ReadInt32(p, 8);
                uint arrOff = (uint)Marshal.ReadInt32(p, 12);
                uint arrSize = (uint)Marshal.ReadInt32(p, 16);
                uint frameCount = (uint)Marshal.ReadInt32(p, 20);
                uint framePos = (uint)Marshal.ReadInt32(p, 24);

                if (entrySize < (uint)sizeof(PmdpFrameData) || arrSize == 0 || (arrSize & (arrSize - 1)) != 0)
                    return;

                if (!_pmdpCursorInitialized)
                {
                    _pmdpCursorInitialized = true;
                    // If PresentMon just started with this game, read its small initial burst; if it was already running with huge count, skip old frames
                    _pmdpLastFrameCount = frameCount > 600 ? frameCount : 0;
                }

                if (frameCount == _pmdpLastFrameCount) return;

                uint delta = frameCount >= _pmdpLastFrameCount
                    ? frameCount - _pmdpLastFrameCount
                    : frameCount; // Provider restarted
                uint toRead = Math.Min(delta, arrSize);
                uint startPos = (framePos - toRead) & (arrSize - 1);
                uint mask = arrSize - 1;

                for (uint i = 0; i < toRead; i++)
                {
                    uint idx = (startPos + i) & mask;
                    IntPtr entryPtr = IntPtr.Add(p, (int)(arrOff + idx * entrySize));
                    PmdpFrameData frame = *(PmdpFrameData*)entryPtr;

                    if (_gamePid > 0 && frame.data1.ProcessID != 0 && frame.data1.ProcessID != (uint)_gamePid)
                        continue;

                    double ftMs;
                    if (frame.data2.CPUStart == frame.data1.qpcTime)
                    {
                        ftMs = frame.data2.DisplayLatency > 0.0 ? frame.data2.DisplayedTime : 0.0;
                    }
                    else
                    {
                        ftMs = frame.data1.msUntilDisplayed > 0.0 ? frame.data1.msBetweenDisplayChange : 0.0;
                    }

                    if (ftMs >= 1.0 && ftMs <= 1000.0)
                        _pmHistogram.AddFrame(ftMs);
                }

                _pmdpLastFrameCount = frameCount;
            }
            finally { UnmapViewOfFile(p); }
        }
        catch { }
        finally { CloseHandle(hMap); }
    }

    private void PollRtssFallbackLocked()
    {
        if (_gamePid <= 0) return;
        IntPtr hMap = OpenFileMappingW(FileMapRead, false, "RTSSSharedMemoryV2");
        if (hMap == IntPtr.Zero) return;
        try
        {
            IntPtr p = MapViewOfFile(hMap, FileMapRead, 0, 0, UIntPtr.Zero);
            if (p == IntPtr.Zero) return;
            try
            {
                uint sig = (uint)Marshal.ReadInt32(p, 0);
                if (sig != 0x52545353) return; // 'RTSS'
                uint appEntrySize = (uint)Marshal.ReadInt32(p, 8);
                uint appArrOff = (uint)Marshal.ReadInt32(p, 12);
                uint appArrSize = (uint)Marshal.ReadInt32(p, 16);
                if (appEntrySize < 284 || appArrSize == 0 || appArrSize > 512) return;

                for (uint i = 0; i < appArrSize; i++)
                {
                    IntPtr entry = IntPtr.Add(p, (int)(appArrOff + i * appEntrySize));
                    uint pid = (uint)Marshal.ReadInt32(entry, 0);
                    if (pid != (uint)_gamePid) continue;

                    uint time0 = (uint)Marshal.ReadInt32(entry, 268);
                    uint time1 = (uint)Marshal.ReadInt32(entry, 272);
                    uint frames = (uint)Marshal.ReadInt32(entry, 276);
                    uint frameTimeUs = (uint)Marshal.ReadInt32(entry, 280);

                    if (time1 > time0 && time1 != _rtssLastTime1 && frames > 0)
                    {
                        _rtssLastTime1 = time1;
                        double avgFtMs = (double)(time1 - time0) / frames;
                        _rtssHistogram.AddWeightedInterval(avgFtMs, (int)frames);
                    }
                    else if (frameTimeUs >= 1000 && frameTimeUs <= 1_000_000)
                    {
                        _rtssHistogram.AddFrame(frameTimeUs / 1000.0);
                    }
                    break;
                }
            }
            finally { UnmapViewOfFile(p); }
        }
        catch { }
        finally { CloseHandle(hMap); }
    }

    internal static bool TryReadLiveLhmCpuPackage(out double? tempC, out double? powerW)
    {
        tempC = null;
        powerW = null;
        IntPtr hMap = OpenFileMappingW(FileMapRead, false, "LHMDPSharedMemory");
        if (hMap == IntPtr.Zero) return false;
        try
        {
            IntPtr p = MapViewOfFile(hMap, FileMapRead, 0, 0, UIntPtr.Zero);
            if (p == IntPtr.Zero) return false;
            try
            {
                string xml = Marshal.PtrToStringAnsi(p) ?? string.Empty;
                if (xml.Length < 40) return false;
                (tempC, powerW) = ParseLhmCpuPackageXml(xml);
                return tempC.HasValue || powerW.HasValue;
            }
            finally { UnmapViewOfFile(p); }
        }
        catch { return false; }
        finally { CloseHandle(hMap); }
    }

    /// <summary>
    /// Fast zero-regex parser for LHMDPSharedMemory XML extracting CPU Package Temp (°C) and CPU Package Power (W).
    /// </summary>
    internal static (double? tempC, double? powerW) ParseLhmCpuPackageXml(string xml)
    {
        if (string.IsNullOrEmpty(xml)) return (null, null);

        double? pkgTemp = null;
        double? maxCoreTemp = null;
        double? pkgPower = null;

        int pos = 0;
        while (pos < xml.Length)
        {
            int start = xml.IndexOf("<sensor>", pos, StringComparison.OrdinalIgnoreCase);
            if (start < 0) break;
            int end = xml.IndexOf("</sensor>", start + 8, StringComparison.OrdinalIgnoreCase);
            if (end < 0) break;
            pos = end + 9;

            ReadOnlySpan<char> block = xml.AsSpan(start + 8, end - (start + 8));
            string id = ExtractTag(block, "<id>", "</id>");
            if (id.Length == 0 || !id.StartsWith("/intelcpu/0/", StringComparison.OrdinalIgnoreCase) &&
                                   !id.StartsWith("/amdcpu/0/", StringComparison.OrdinalIgnoreCase))
                continue;

            bool isTemp = id.Contains("/temperature/", StringComparison.OrdinalIgnoreCase);
            bool isPwr = id.Contains("/power/", StringComparison.OrdinalIgnoreCase);
            if (!isTemp && !isPwr) continue;

            string name = ExtractTag(block, "<name>", "</name>");
            string valStr = ExtractTag(block, "<value>", "</value>");
            if (!double.TryParse(valStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                continue;

            if (isTemp && val is >= 10.0 and <= 125.0)
            {
                if (name.Equals("CPU Package", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase) ||
                    id.Equals("/intelcpu/0/temperature/22", StringComparison.OrdinalIgnoreCase))
                {
                    pkgTemp = val;
                }
                else if (name.Equals("Core Max", StringComparison.OrdinalIgnoreCase))
                {
                    maxCoreTemp = val;
                }
            }
            else if (isPwr && val is >= 1.0 and <= 450.0)
            {
                if (name.Equals("CPU Package", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Package", StringComparison.OrdinalIgnoreCase) ||
                    id.Equals("/intelcpu/0/power/0", StringComparison.OrdinalIgnoreCase))
                {
                    pkgPower = val;
                }
            }

            if (pkgTemp.HasValue && pkgPower.HasValue) break;
        }

        return (pkgTemp ?? maxCoreTemp, pkgPower);
    }

    private static string ExtractTag(ReadOnlySpan<char> block, string openTag, string closeTag)
    {
        int s = block.IndexOf(openTag.AsSpan(), StringComparison.OrdinalIgnoreCase);
        if (s < 0) return string.Empty;
        s += openTag.Length;
        int e = block[s..].IndexOf(closeTag.AsSpan(), StringComparison.OrdinalIgnoreCase);
        if (e < 0) return string.Empty;
        return block.Slice(s, e).Trim().ToString();
    }

    private void LoadFromDisk()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(_storagePath)) return;
                string json = File.ReadAllText(_storagePath, Encoding.UTF8);
                var list = JsonSerializer.Deserialize<List<GameSessionReport>>(json);
                if (list != null)
                {
                    _reports.Clear();
                    _reports.AddRange(list.OrderByDescending(r => r.StartedAt).Take(MaxStoredReports));
                }
            }
            catch { }
        }
    }

    private void SaveToDiskLocked()
    {
        if (!_persistState) return;
        try
        {
            string? dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_reports, new JsonSerializerOptions { WriteIndented = true });
            string tmp = _storagePath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _storagePath, overwrite: true);
        }
        catch { }
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Game";
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(invalid.Contains(c) ? '_' : c);
        string cleaned = sb.ToString().Trim();
        return cleaned.Length > 36 ? cleaned[..36] : (cleaned.Length == 0 ? "Game" : cleaned);
    }
}
