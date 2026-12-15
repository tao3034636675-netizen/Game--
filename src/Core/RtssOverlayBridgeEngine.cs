using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace FullThrottleGameMode.Core;

public readonly record struct VramOsdMetrics(
    bool HasData,
    double GameGb,
    double AvailableForGameGb,
    double UsagePct,
    double FreeGb,
    double TotalUsedGb,
    double TotalCapacityGb);

/// <summary>
/// Publishes FullThrottle's live, hardware-accurate telemetry (including PS5-freed VRAM ratio,
/// RX 9070 XT ADL2 board power, P-Core peak clock, and SMBIOS RAM frequency) to RTSS OverlayEditor
/// via the standard AIDA64_SensorValues shared memory XML bridge, and manages RTSS lifecycle
/// automatically when entering/exiting PS5 Extreme Mode.
/// </summary>
public sealed class RtssOverlayBridgeEngine : IDisposable
{
    internal const string DefaultSharedMemoryName = "AIDA64_SensorValues";
    private const uint SharedMemoryCapacityBytes = 16384;
    private const uint PageReadWrite = 0x04;
    private const uint FileMapAllAccess = 0x000F001F;
    private const int ErrorAlreadyExists = 183;
    private const uint SddlRevision1 = 1;
    private const uint RsmbFirmwareSignature = 0x52534D42; // 'RSMB'

    // Unique non-overlapping sensor IDs (OverlayDataProviderAIDA uses substring matching!).
    internal static readonly string[] AllSensorIds =
    {
        "FT_PS5_MODE_V",
        "FT_VRAM_GAME_GB",
        "FT_VRAM_AVAIL_GB",
        "FT_VRAM_PCT_V",
        "FT_VRAM_FREE_GB",
        "FT_VRAM_USED_GB",
        "FT_VRAM_CLK_MHZ",
        "FT_GPU_TEMP_C",
        "FT_GPU_HOT_C",
        "FT_GPU_USE_PCT",
        "FT_GPU_CLK_MHZ",
        "FT_GPU_PWR_W",
        "FT_GPU_VOLT_V",
        "FT_GPU_FAN_RPM",
        "FT_CPU_CLK_MHZ",
        "FT_CPU_USE_PCT",
        "FT_RAM_CLK_MHZ",
        "FT_RAM_USED_GB",
        "FT_RAM_TOT_GB"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        IntPtr securityDescriptorSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileMappingW(
        IntPtr hFile,
        ref SECURITY_ATTRIBUTES lpFileMappingAttributes,
        uint flProtect,
        uint dwMaximumSizeHigh,
        uint dwMaximumSizeLow,
        string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileMappingW(
        IntPtr hFile,
        IntPtr lpFileMappingAttributes,
        uint flProtect,
        uint dwMaximumSizeHigh,
        uint dwMaximumSizeLow,
        string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(
        IntPtr hFileMappingObject,
        uint dwDesiredAccess,
        uint dwFileOffsetHigh,
        uint dwFileOffsetLow,
        UIntPtr dwNumberOfBytesToMap);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(
        uint firmwareTableProviderSignature,
        uint firmwareTableID,
        byte[]? pFirmwareTableBuffer,
        uint bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string? lpClassName, string lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint RtssSetFlagsDelegate(uint dwAnd, uint dwXor);

    private const uint RtssHooksFlagOsdVisible = 1u;
    private const uint WmRtssUpdateSettings = 0x8064u; // WM_APP + 100

    private sealed class RtssPs5StateRecord
    {
        public bool StartedByUs { get; set; }
        public int Pid { get; set; }
        public long StartTimeTicks { get; set; }
    }

    private readonly object _sync = new();
    private readonly string _mappingName;
    private readonly bool _persistState;
    private readonly string _stateFilePath;
    private IntPtr _hMap = IntPtr.Zero;
    private IntPtr _pView = IntPtr.Zero;
    private bool _disposed;
    private bool _externalAidaDetected;
    private bool _rtssStartedByUs;
    private int _rtssStartedPid;
    private long _rtssStartedTicks;

    public int HardwareRamSpeedMhz { get; }
    public bool IsSharedMemoryActive { get { lock (_sync) return _pView != IntPtr.Zero && !_externalAidaDetected; } }
    public bool IsRtssManagedByUs { get { lock (_sync) return _rtssStartedByUs; } }
    public string StartupRecoveryMessage { get; private set; } = string.Empty;

    public RtssOverlayBridgeEngine(
        bool runStartupRecovery = true,
        string mappingName = DefaultSharedMemoryName,
        string? customStateFilePath = null)
    {
        _mappingName = string.IsNullOrWhiteSpace(mappingName) ? DefaultSharedMemoryName : mappingName;
        _persistState = runStartupRecovery;
        _stateFilePath = customStateFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FullThrottleGameMode",
            "rtss_ps5_state.json");

        HardwareRamSpeedMhz = ReadHardwareRamSpeedMhz();
        TryInitializeSharedMemory();

        if (runStartupRecovery)
        {
            TryRecoverOrphanedRtssFromPreviousRun();
        }
    }

    /// <summary>
    /// Reads real hardware DDR configured speed (MT/s) directly from SMBIOS Type 17 tables.
    /// Zero WMI overhead, zero privilege requirement, never expires.
    /// </summary>
    internal static int ReadHardwareRamSpeedMhz()
    {
        try
        {
            uint size = GetSystemFirmwareTable(RsmbFirmwareSignature, 0, null, 0);
            if (size < 16 || size > 4 * 1024 * 1024) return 0;

            byte[] buf = new byte[size];
            if (GetSystemFirmwareTable(RsmbFirmwareSignature, 0, buf, size) == 0) return 0;

            return ParseSmbiosType17MaxRamSpeed(buf);
        }
        catch
        {
            return 0;
        }
    }

    internal static int ParseSmbiosType17MaxRamSpeed(byte[] buf)
    {
        if (buf == null || buf.Length < 12) return 0;

        int maxSpeed = 0;
        int pos = 8; // RawSMBIOSData header is 8 bytes
        while (pos + 4 <= buf.Length)
        {
            byte type = buf[pos];
            byte len = buf[pos + 1];
            if (len < 4 || pos + len > buf.Length) break;

            if (type == 17 && len >= 0x17)
            {
                ushort sizeField = BitConverter.ToUInt16(buf, pos + 0x0C);
                // sizeField == 0 means empty DIMM slot; 0xFFFF means unknown
                if (sizeField > 0 && sizeField != 0xFFFF)
                {
                    int dimmSpeed = 0;
                    if (len >= 0x22)
                    {
                        ushort cfgSpeed = BitConverter.ToUInt16(buf, pos + 0x20);
                        if (cfgSpeed == 0xFFFF && len >= 0x58)
                        {
                            uint extCfg = BitConverter.ToUInt32(buf, pos + 0x54);
                            if (extCfg is > 400 and < 30000) dimmSpeed = (int)extCfg;
                        }
                        else if (cfgSpeed is > 400 and < 30000)
                        {
                            dimmSpeed = cfgSpeed;
                        }
                    }

                    if (dimmSpeed == 0)
                    {
                        ushort ratedSpeed = BitConverter.ToUInt16(buf, pos + 0x15);
                        if (ratedSpeed is > 400 and < 30000) dimmSpeed = ratedSpeed;
                    }

                    if (dimmSpeed > maxSpeed) maxSpeed = dimmSpeed;
                }
            }

            pos += len;
            while (pos + 1 < buf.Length && !(buf[pos] == 0 && buf[pos + 1] == 0))
                pos++;
            pos += 2;
        }

        return maxSpeed;
    }

    /// <summary>
    /// Computes the exact VRAM ratio shown in the in-game OSD:
    /// - Active tracked game (e.g. PS5 mode frees 15.0G, game allocates 14.0G) -> 14.0 / 15.0G (93%)
    /// - Manual PS5 mode with untracked heavy 3D game (>=512MB) -> game / (free + game)
    /// - Idle desktop outside PS5 -> total used / total adapter capacity
    /// </summary>
    internal static VramOsdMetrics ComputeVramOsdMetrics(TelemetrySnapshot snap, bool isPs5Active, int activeGamePid)
    {
        var v = snap?.LiveVramBreakdown;
        if (v == null || !v.HasData || v.TotalAdapterMb <= 0)
            return new VramOsdMetrics(false, 0, 0, 0, 0, 0, 0);

        double totalCapMb = v.TotalAdapterMb;
        double totalUsedMb = Math.Clamp(v.TotalDedicatedMb, 0, totalCapMb);
        double freeMb = Math.Clamp(v.FreeDedicatedMb, 0, totalCapMb);

        double gameMb;
        double availMb;

        if (activeGamePid > 0)
        {
            gameMb = Math.Clamp(v.GameDedicatedMb, 0, totalUsedMb);
            availMb = Math.Clamp(freeMb + gameMb, Math.Max(gameMb, 1.0), totalCapMb);
        }
        else if (isPs5Active)
        {
            var topUntrackedGame = v.TopConsumers
                .Where(c => c.DedicatedMb >= 512 &&
                            !VramProcessPolicy.SystemFloorVramNames.Contains(c.ProcessName))
                .OrderByDescending(c => c.DedicatedMb)
                .FirstOrDefault();

            if (topUntrackedGame != null)
            {
                gameMb = Math.Clamp(topUntrackedGame.DedicatedMb, 0, totalUsedMb);
                availMb = Math.Clamp(freeMb + gameMb, Math.Max(gameMb, 1.0), totalCapMb);
            }
            else
            {
                gameMb = 0;
                availMb = freeMb;
            }
        }
        else
        {
            gameMb = totalUsedMb;
            availMb = totalCapMb;
        }

        double pct = availMb > 0.01 ? Math.Clamp(gameMb / availMb * 100.0, 0, 100) : 0;

        return new VramOsdMetrics(
            HasData: true,
            GameGb: gameMb / 1024.0,
            AvailableForGameGb: availMb / 1024.0,
            UsagePct: pct,
            FreeGb: freeMb / 1024.0,
            TotalUsedGb: totalUsedMb / 1024.0,
            TotalCapacityGb: totalCapMb / 1024.0);
    }

    internal static string BuildAida64Xml(TelemetrySnapshot snap, bool isPs5Active, int activeGamePid, int ramSpeedMhz)
    {
        var sb = new StringBuilder(1536);
        var inv = CultureInfo.InvariantCulture;

        void Append(string tag, string id, string label, string value)
        {
            sb.Append('<').Append(tag).Append('>')
              .Append("<id>").Append(id).Append("</id>")
              .Append("<label>").Append(label).Append("</label>")
              .Append("<value>").Append(value).Append("</value>")
              .Append("</").Append(tag).Append('>');
        }

        Append("sys", "FT_PS5_MODE_V", "PS5 Mode", isPs5Active ? "1" : "0");

        // 1. Live VRAM Ratio (game used / PS5-freed available pool)
        var vram = ComputeVramOsdMetrics(snap, isPs5Active, activeGamePid);
        if (vram.HasData)
        {
            Append("sys", "FT_VRAM_GAME_GB", "VRAM Game", vram.GameGb.ToString("F2", inv));
            Append("sys", "FT_VRAM_AVAIL_GB", "VRAM Avail", vram.AvailableForGameGb.ToString("F2", inv));
            Append("sys", "FT_VRAM_PCT_V", "VRAM Pct", vram.UsagePct.ToString("F1", inv));
            Append("sys", "FT_VRAM_FREE_GB", "VRAM Free", vram.FreeGb.ToString("F2", inv));
            Append("sys", "FT_VRAM_USED_GB", "VRAM Used", vram.TotalUsedGb.ToString("F2", inv));
        }

        // 2. Live GPU Telemetry (AMD ADL2 RDNA 4 Sensor 73 Board Power, Clocks, Temps, Volt, Fan)
        if (snap.IsAmdAdlActive)
        {
            if (snap.GpuEdgeTempC > 0)
                Append("temp", "FT_GPU_TEMP_C", "GPU Temp", snap.GpuEdgeTempC.ToString(inv));
            if (snap.GpuHotspotTempC > 0)
                Append("temp", "FT_GPU_HOT_C", "GPU Hotspot", snap.GpuHotspotTempC.ToString(inv));
            if (snap.GpuActivityPct is >= 0 and <= 100)
                Append("sys", "FT_GPU_USE_PCT", "GPU Usage", snap.GpuActivityPct.ToString(inv));
            if (snap.GpuClockMhz > 0)
                Append("sys", "FT_GPU_CLK_MHZ", "GPU Clock", snap.GpuClockMhz.ToString(inv));
            if (snap.GpuMemClockMhz > 0)
                Append("sys", "FT_VRAM_CLK_MHZ", "VRAM Clock", snap.GpuMemClockMhz.ToString(inv));
            if (snap.GpuPowerW >= 0)
                Append("pwr", "FT_GPU_PWR_W", "GPU Power", snap.GpuPowerW.ToString(inv));
            if (snap.GpuVoltageMv > 0)
                Append("volt", "FT_GPU_VOLT_V", "GPU Volt", (snap.GpuVoltageMv / 1000.0).ToString("F3", inv));
            if (snap.GpuFanRpm >= 0)
                Append("fan", "FT_GPU_FAN_RPM", "GPU Fan", snap.GpuFanRpm.ToString(inv));
        }

        // 3. CPU True P-Core Peak Clock & Usage
        double cpuMhz = snap.CpuPeakPCoreMhz > 0 ? snap.CpuPeakPCoreMhz : snap.CpuAvgClockMhz;
        if (cpuMhz > 0)
            Append("sys", "FT_CPU_CLK_MHZ", "CPU P-Core", Math.Round(cpuMhz).ToString("F0", inv));
        if (!double.IsNaN(snap.CpuTotalLoadPct) && snap.CpuTotalLoadPct >= 0)
            Append("sys", "FT_CPU_USE_PCT", "CPU Usage", snap.CpuTotalLoadPct.ToString("F1", inv));

        // 4. RAM Real SMBIOS Frequency & Usage
        if (ramSpeedMhz > 0)
            Append("sys", "FT_RAM_CLK_MHZ", "RAM Clock", ramSpeedMhz.ToString(inv));
        if (snap.RamTotalGb > 0)
        {
            Append("sys", "FT_RAM_USED_GB", "RAM Used", Math.Clamp(snap.RamUsedGb, 0, snap.RamTotalGb).ToString("F2", inv));
            Append("sys", "FT_RAM_TOT_GB", "RAM Total", snap.RamTotalGb.ToString("F1", inv));
        }

        return sb.ToString();
    }

    public void PublishTelemetry(TelemetrySnapshot snap, bool isPs5Active, int activeGamePid)
    {
        if (snap == null) return;

        lock (_sync)
        {
            if (_disposed || _externalAidaDetected) return;
            if (_pView == IntPtr.Zero)
            {
                TryInitializeSharedMemoryLocked();
                if (_pView == IntPtr.Zero || _externalAidaDetected) return;
            }

            try
            {
                string xml = BuildAida64Xml(snap, isPs5Active, activeGamePid, HardwareRamSpeedMhz);
                byte[] bytes = Encoding.ASCII.GetBytes(xml);
                int copyLen = Math.Min(bytes.Length, (int)SharedMemoryCapacityBytes - 1);
                Marshal.Copy(bytes, 0, _pView, copyLen);
                Marshal.WriteByte(_pView, copyLen, 0); // Strict NULL terminator for RTSS CString parser
            }
            catch { }
        }
    }

    public List<string> ActivateForPs5Mode(bool enabled, bool dryRun = false)
        => ActivateForGame(enabled, BoostMode.ExtremePs5, dryRun);

    public List<string> ActivateForGame(bool enabled, BoostMode mode, bool dryRun = false)
    {
        var logs = new List<string>();
        if (!enabled) return logs;
        string modeTag = mode == BoostMode.ExtremePs5 ? "PS5 极限" : "普通模式";
        if (dryRun)
        {
            logs.Add($"[RTSS 浮层] 试运行模式跳过自动拉起 RTSS 进程（{modeTag}）");
            return logs;
        }

        lock (_sync)
        {
            if (_disposed) return logs;

            string? rtssExe = FindRtssExecutablePath();
            if (string.IsNullOrWhiteSpace(rtssExe))
            {
                logs.Add("[RTSS 浮层] 未检测到 RivaTuner Statistics Server，跳过自动挂载");
                return logs;
            }

            EnsureDefaultOverlayTemplateInstalled(rtssExe);

            if (IsAnyProcessRunning("RTSS"))
            {
                logs.Add($"[RTSS 浮层] 检测到 RTSS 已在运行，已接入{modeTag}显存占比与硬件实时数据桥（按 F8 呼出/收回）");
                return logs;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = rtssExe,
                    WorkingDirectory = Path.GetDirectoryName(rtssExe) ?? string.Empty,
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    _rtssStartedByUs = true;
                    _rtssStartedPid = proc.Id;
                    _rtssStartedTicks = ReadProcessStartTicksSafe(proc);
                    SaveStateLocked();
                    logs.Add($"[RTSS 浮层] 已静默挂载左上角监控（{modeTag}，默认隐藏不打扰，按 F8 随时呼出/收回，PID {proc.Id}）");

                    string exeSnapshot = rtssExe;
                    int launchedPid = proc.Id;
                    _ = Task.Run(() => HideOsdAfterLaunchAsync(exeSnapshot, launchedPid));
                }
            }
            catch (Exception ex)
            {
                logs.Add($"[RTSS 浮层] 自动拉起 RTSS 失败：{ex.Message}");
            }
        }

        return logs;
    }

    private void HideOsdAfterLaunchAsync(string rtssExePath, int launchedPid)
    {
        try
        {
            // Wait up to 3.5s for RTSS main window & shared flags to initialize, then force OSD hidden (F8 to show)
            for (int i = 0; i < 35; i++)
            {
                lock (_sync)
                {
                    if (_disposed || !_rtssStartedByUs || _rtssStartedPid != launchedPid) return;
                }
                IntPtr hwnd = FindWindowW(null, "RTSS");
                if (hwnd == IntPtr.Zero) hwnd = FindWindowW(null, "RivaTunerStatisticsServer");
                if (hwnd != IntPtr.Zero)
                {
                    Thread.Sleep(250);
                    TrySetRtssOsdVisible(false, rtssExePath);
                    return;
                }
                Thread.Sleep(100);
            }
        }
        catch { }
    }

    internal static bool TrySetRtssOsdVisible(bool visible, string? rtssExePath = null)
    {
        try
        {
            string? exe = rtssExePath ?? FindRtssExecutablePath();
            string? dir = !string.IsNullOrWhiteSpace(exe) ? Path.GetDirectoryName(exe) : null;
            if (string.IsNullOrWhiteSpace(dir)) return false;

            string hooksDll = Path.Combine(dir, "RTSSHooks64.dll");
            if (!File.Exists(hooksDll)) return false;

            IntPtr hMod = LoadLibraryW(hooksDll);
            if (hMod == IntPtr.Zero) return false;
            try
            {
                IntPtr proc = GetProcAddress(hMod, "SetFlags");
                if (proc == IntPtr.Zero) return false;
                var setFlags = Marshal.GetDelegateForFunctionPointer<RtssSetFlagsDelegate>(proc);
                setFlags(~RtssHooksFlagOsdVisible, visible ? RtssHooksFlagOsdVisible : 0u);

                IntPtr hwnd = FindWindowW(null, "RTSS");
                if (hwnd == IntPtr.Zero) hwnd = FindWindowW(null, "RivaTunerStatisticsServer");
                if (hwnd != IntPtr.Zero)
                    PostMessageW(hwnd, WmRtssUpdateSettings, IntPtr.Zero, IntPtr.Zero);
                return true;
            }
            finally
            {
                FreeLibrary(hMod);
            }
        }
        catch
        {
            return false;
        }
    }

    public List<string> RestoreAfterPs5Mode()
    {
        var logs = new List<string>();
        lock (_sync)
        {
            if (!_rtssStartedByUs) return logs;

            int closed = CloseManagedRtssLocked();
            _rtssStartedByUs = false;
            _rtssStartedPid = 0;
            _rtssStartedTicks = 0;
            SaveStateLocked();

            if (closed > 0)
                logs.Add("[RTSS 浮层] 已自动关闭游戏期间挂载的 RTSS 监控浮层，保持日常桌面零后台占用");
        }
        return logs;
    }

    private static void EnsureDefaultOverlayTemplateInstalled(string rtssExePath)
    {
        try
        {
            string? rtssDir = Path.GetDirectoryName(rtssExePath);
            if (string.IsNullOrWhiteSpace(rtssDir)) return;
            string ovlDir = Path.Combine(rtssDir, "Plugins", "Client", "Overlays");
            if (!Directory.Exists(ovlDir)) return;
            string dst = Path.Combine(ovlDir, "game_minus.ovl");
            if (File.Exists(dst)) return;

            using var stream = typeof(RtssOverlayBridgeEngine).Assembly.GetManifestResourceStream("GameMinus.Assets.game_minus.ovl");
            if (stream == null) return;
            using var fs = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            stream.CopyTo(fs);
        }
        catch { }
    }

    internal static string? FindRtssExecutablePath()
    {
        string[] knownPaths =
        {
            @"C:\Program Files (x86)\RivaTuner Statistics Server\RTSS.exe",
            @"C:\Program Files\RivaTuner Statistics Server\RTSS.exe"
        };
        foreach (string p in knownPaths)
        {
            if (File.Exists(p)) return p;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Unwinder\RTSS")
                         ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Unwinder\RTSS");
            string? installPath = key?.GetValue("InstallPath") as string;
            if (!string.IsNullOrWhiteSpace(installPath) && File.Exists(installPath))
                return installPath;
        }
        catch { }

        return null;
    }

    private void TryInitializeSharedMemory()
    {
        lock (_sync)
        {
            TryInitializeSharedMemoryLocked();
        }
    }

    private void TryInitializeSharedMemoryLocked()
    {
        if (_pView != IntPtr.Zero || _disposed) return;

        // Avoid interfering if the user explicitly launched real AIDA64.
        if (_mappingName.Equals(DefaultSharedMemoryName, StringComparison.OrdinalIgnoreCase) &&
            IsAnyProcessRunning("aida64"))
        {
            _externalAidaDetected = true;
            return;
        }

        IntPtr pSd = IntPtr.Zero;
        try
        {
            // Grant Everyone (WD) and AppContainer (AC) full access so non-elevated RTSS.exe can open
            // the mapping created by elevated FullThrottleGameMode with FILE_MAP_ALL_ACCESS.
            bool hasSd = ConvertStringSecurityDescriptorToSecurityDescriptorW(
                "D:(A;;GA;;;WD)(A;;GA;;;AC)", SddlRevision1, out pSd, IntPtr.Zero);

            IntPtr hMap;
            if (hasSd && pSd != IntPtr.Zero)
            {
                var sa = new SECURITY_ATTRIBUTES
                {
                    nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                    lpSecurityDescriptor = pSd,
                    bInheritHandle = 0
                };
                hMap = CreateFileMappingW(
                    new IntPtr(-1),
                    ref sa,
                    PageReadWrite,
                    0,
                    SharedMemoryCapacityBytes,
                    _mappingName);
            }
            else
            {
                hMap = CreateFileMappingW(
                    new IntPtr(-1),
                    IntPtr.Zero,
                    PageReadWrite,
                    0,
                    SharedMemoryCapacityBytes,
                    _mappingName);
            }

            int lastErr = Marshal.GetLastWin32Error();
            if (hMap == IntPtr.Zero) return;

            if (lastErr == ErrorAlreadyExists &&
                _mappingName.Equals(DefaultSharedMemoryName, StringComparison.OrdinalIgnoreCase) &&
                IsAnyProcessRunning("aida64"))
            {
                CloseHandle(hMap);
                _externalAidaDetected = true;
                return;
            }

            IntPtr pView = MapViewOfFile(hMap, FileMapAllAccess, 0, 0, (UIntPtr)SharedMemoryCapacityBytes);
            if (pView == IntPtr.Zero)
            {
                CloseHandle(hMap);
                return;
            }

            _hMap = hMap;
            _pView = pView;
            Marshal.WriteByte(_pView, 0, 0);
        }
        catch { }
        finally
        {
            if (pSd != IntPtr.Zero) LocalFree(pSd);
        }
    }

    private void TryRecoverOrphanedRtssFromPreviousRun()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(_stateFilePath)) return;
                var rec = JsonSerializer.Deserialize<RtssPs5StateRecord>(File.ReadAllText(_stateFilePath));
                if (rec == null || !rec.StartedByUs) return;

                _rtssStartedByUs = true;
                _rtssStartedPid = rec.Pid;
                _rtssStartedTicks = rec.StartTimeTicks;

                int closed = CloseManagedRtssLocked();
                _rtssStartedByUs = false;
                _rtssStartedPid = 0;
                _rtssStartedTicks = 0;
                SaveStateLocked();

                if (closed > 0)
                    StartupRecoveryMessage = "[RTSS 浮层] 检测到上次 PS5 异常退出遗留的 RTSS 进程，已自动关闭清理";
            }
            catch { }
        }
    }

    private int CloseManagedRtssLocked()
    {
        int closedCount = 0;
        foreach (var proc in Process.GetProcessesByName("RTSS"))
        {
            try
            {
                bool matchesOurInstance = _rtssStartedPid <= 0 || proc.Id == _rtssStartedPid;
                if (!matchesOurInstance && _rtssStartedTicks > 0)
                {
                    long ticks = ReadProcessStartTicksSafe(proc);
                    // Only touch RTSS instances created at or after we launched RTSS
                    matchesOurInstance = ticks >= _rtssStartedTicks - TimeSpan.FromSeconds(5).Ticks;
                }

                if (!matchesOurInstance) continue;

                try { proc.CloseMainWindow(); } catch { }
                if (!proc.WaitForExit(1500))
                {
                    try { proc.Kill(); proc.WaitForExit(1500); } catch { }
                }
                closedCount++;
            }
            catch { }
            finally { proc.Dispose(); }
        }

        // Only clean up orphaned helper providers if zero RTSS instances remain alive.
        if (closedCount > 0 && !IsAnyProcessRunning("RTSS"))
        {
            Thread.Sleep(250);
            string[] helpers =
            {
                "PresentMonDataProvider",
                "PresentMon-2.3.1-x64-DLSS4",
                "PresentMon-2.3.1-x64",
                "LHMDataProvider"
            };
            foreach (string helperName in helpers)
            {
                foreach (var hp in Process.GetProcessesByName(helperName))
                {
                    try
                    {
                        if (!hp.HasExited)
                        {
                            hp.Kill();
                            hp.WaitForExit(1000);
                        }
                    }
                    catch { }
                    finally { hp.Dispose(); }
                }
            }
        }

        return closedCount;
    }

    private void SaveStateLocked()
    {
        if (!_persistState) return;
        try
        {
            string? dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var rec = new RtssPs5StateRecord
            {
                StartedByUs = _rtssStartedByUs,
                Pid = _rtssStartedPid,
                StartTimeTicks = _rtssStartedTicks
            };
            string json = JsonSerializer.Serialize(rec);
            string tmp = _stateFilePath + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, _stateFilePath, overwrite: true);
        }
        catch { }
    }

    private static bool IsAnyProcessRunning(string processName)
    {
        var procs = Process.GetProcessesByName(processName);
        bool any = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        return any;
    }

    private static long ReadProcessStartTicksSafe(Process proc)
    {
        try { return proc.StartTime.ToUniversalTime().Ticks; }
        catch { return DateTime.UtcNow.Ticks; }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            if (_rtssStartedByUs)
            {
                CloseManagedRtssLocked();
                _rtssStartedByUs = false;
                _rtssStartedPid = 0;
                _rtssStartedTicks = 0;
                SaveStateLocked();
            }

            if (_pView != IntPtr.Zero)
            {
                try { Marshal.WriteByte(_pView, 0, 0); } catch { }
                try { UnmapViewOfFile(_pView); } catch { }
                _pView = IntPtr.Zero;
            }
            if (_hMap != IntPtr.Zero)
            {
                try { CloseHandle(_hMap); } catch { }
                _hMap = IntPtr.Zero;
            }
        }
    }
}
