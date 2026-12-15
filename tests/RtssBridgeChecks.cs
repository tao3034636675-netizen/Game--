using System.Runtime.InteropServices;
using System.Text;
using FullThrottleGameMode.Core;

internal static class RtssBridgeChecks
{
    private const uint FileMapAllAccess = 0x000F001F;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMappingW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint high, uint low, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static int _assertions;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"RtssBridgeCheck FAILED: {message}");
        _assertions++;
    }

    public static void Run()
    {
        _assertions = 0;

        // 1. Sensor ID uniqueness & strict non-substring guarantee (OverlayDataProviderAIDA::UpdateSource uses FindSubstring)
        var ids = RtssOverlayBridgeEngine.AllSensorIds;
        Require(ids.Length >= 18, "Expected at least 18 RTSS sensor IDs.");
        for (int i = 0; i < ids.Length; i++)
        {
            Require(!string.IsNullOrWhiteSpace(ids[i]), $"Sensor ID at index {i} is empty.");
            for (int j = 0; j < ids.Length; j++)
            {
                if (i == j) continue;
                Require(!ids[i].Contains(ids[j], StringComparison.OrdinalIgnoreCase),
                    $"Sensor ID '{ids[i]}' contains '{ids[j]}' as a substring, which breaks RTSS AIDA64 provider matching!");
            }
        }

        // 2. SMBIOS Type 17 RAM speed parsing (synthetic + real host check)
        byte[] syntheticSmbios = new byte[8 + 0x24 + 2];
        syntheticSmbios[8] = 17;      // Type 17 Memory Device
        syntheticSmbios[9] = 0x24;    // Length >= 0x22
        BitConverter.GetBytes((ushort)16384).CopyTo(syntheticSmbios, 8 + 0x0C); // 16 GB DIMM
        BitConverter.GetBytes((ushort)3200).CopyTo(syntheticSmbios, 8 + 0x15);  // Rated 3200
        BitConverter.GetBytes((ushort)3800).CopyTo(syntheticSmbios, 8 + 0x20);  // Configured XMP 3800
        Require(RtssOverlayBridgeEngine.ParseSmbiosType17MaxRamSpeed(syntheticSmbios) == 3800,
            "Synthetic SMBIOS Type 17 should prefer ConfiguredMemorySpeed (3800).");

        // Empty slot (size=0) must be ignored
        BitConverter.GetBytes((ushort)0).CopyTo(syntheticSmbios, 8 + 0x0C);
        Require(RtssOverlayBridgeEngine.ParseSmbiosType17MaxRamSpeed(syntheticSmbios) == 0,
            "Empty SMBIOS DIMM slot (size=0) must be ignored.");

        int hostRamMhz = RtssOverlayBridgeEngine.ReadHardwareRamSpeedMhz();
        Require(hostRamMhz >= 1600, $"Expected real host SMBIOS RAM frequency >= 1600 MHz, got {hostRamMhz}.");

        // 3. PS5 VRAM Ratio Math (14.0G game / 15.0G freed pool = 93.3%)
        var ps5Snap = new TelemetrySnapshot
        {
            IsAmdAdlActive = true,
            GpuEdgeTempC = 62,
            GpuHotspotTempC = 78,
            GpuActivityPct = 98,
            GpuClockMhz = 3120,
            GpuMemClockMhz = 2652,
            GpuPowerW = 358,
            GpuVoltageMv = 965,
            GpuFanRpm = 1540,
            CpuPeakPCoreMhz = 5800,
            CpuTotalLoadPct = 42.5,
            RamUsedGb = 18.4,
            RamTotalGb = 32.0,
            LiveVramBreakdown = new VramUsageSnapshot
            {
                HasData = true,
                TotalAdapterMb = 16191,
                TotalDedicatedMb = 15167,   // 14336 game + 831 non-game
                GameDedicatedMb = 14336,    // 14.00 GB game
                SystemDwmDedicatedMb = 831  // 0.81 GB system/DWM -> Free = 1024 MB -> Free + Game = 15360 MB = 15.00 GB!
            }
        };
        var mPs5 = RtssOverlayBridgeEngine.ComputeVramOsdMetrics(ps5Snap, isPs5Active: true, activeGamePid: 4242);
        Require(mPs5.HasData, "PS5 VRAM metrics should report HasData.");
        Require(Math.Abs(mPs5.GameGb - 14.0) < 0.02, $"Expected GameGb=14.0, got {mPs5.GameGb:F2}");
        Require(Math.Abs(mPs5.AvailableForGameGb - 15.0) < 0.02, $"Expected AvailableForGameGb=15.0, got {mPs5.AvailableForGameGb:F2}");
        Require(Math.Abs(mPs5.UsagePct - 93.33) < 0.2, $"Expected UsagePct~93.3, got {mPs5.UsagePct:F2}");
        Require(Math.Abs(mPs5.FreeGb - 1.0) < 0.02, $"Expected FreeGb=1.0, got {mPs5.FreeGb:F2}");

        // 4. Manual PS5 mode with untracked 3D game (>=512 MB consumer)
        var manualPs5Snap = new TelemetrySnapshot
        {
            LiveVramBreakdown = new VramUsageSnapshot
            {
                HasData = true,
                TotalAdapterMb = 16384,
                TotalDedicatedMb = 12288, // 11264 game + 1024 bg; free = 4096 -> avail = 15360 (15.0G)
                GameDedicatedMb = 0,
                TopConsumers = new List<VramConsumerInfo>
                {
                    new() { Pid = 100, ProcessName = "dwm", DedicatedMb = 600 },
                    new() { Pid = 200, ProcessName = "UntrackedAAA", DedicatedMb = 11264 }
                }
            }
        };
        var mManual = RtssOverlayBridgeEngine.ComputeVramOsdMetrics(manualPs5Snap, isPs5Active: true, activeGamePid: 0);
        Require(Math.Abs(mManual.GameGb - 11.0) < 0.02, $"Expected untracked game=11.0G, got {mManual.GameGb:F2}");
        Require(Math.Abs(mManual.AvailableForGameGb - 15.0) < 0.02, $"Expected manual PS5 avail=15.0G, got {mManual.AvailableForGameGb:F2}");

        // 5. Idle desktop outside PS5 mode falls back to TotalUsed / TotalAdapter
        var desktopSnap = new TelemetrySnapshot
        {
            LiveVramBreakdown = new VramUsageSnapshot
            {
                HasData = true,
                TotalAdapterMb = 16384,
                TotalDedicatedMb = 2048,
                GameDedicatedMb = 0
            }
        };
        var mDesk = RtssOverlayBridgeEngine.ComputeVramOsdMetrics(desktopSnap, isPs5Active: false, activeGamePid: 0);
        Require(Math.Abs(mDesk.GameGb - 2.0) < 0.02 && Math.Abs(mDesk.AvailableForGameGb - 16.0) < 0.02,
            $"Expected desktop 2.0/16.0G, got {mDesk.GameGb:F2}/{mDesk.AvailableForGameGb:F2}");

        // 6. XML serialization format check
        string xml = RtssOverlayBridgeEngine.BuildAida64Xml(ps5Snap, isPs5Active: true, activeGamePid: 4242, ramSpeedMhz: 3800);
        Require(xml.Contains("<id>FT_VRAM_GAME_GB</id><label>VRAM Game</label><value>14.00</value>"), "XML missing FT_VRAM_GAME_GB");
        Require(xml.Contains("<id>FT_VRAM_AVAIL_GB</id><label>VRAM Avail</label><value>15.00</value>"), "XML missing FT_VRAM_AVAIL_GB");
        Require(xml.Contains("<id>FT_VRAM_PCT_V</id><label>VRAM Pct</label><value>93.3</value>"), "XML missing FT_VRAM_PCT_V");
        Require(xml.Contains("<id>FT_GPU_PWR_W</id><label>GPU Power</label><value>358</value>"), "XML missing FT_GPU_PWR_W");
        Require(xml.Contains("<id>FT_RAM_CLK_MHZ</id><label>RAM Clock</label><value>3800</value>"), "XML missing FT_RAM_CLK_MHZ");
        Require(xml.Contains("<id>FT_CPU_CLK_MHZ</id><label>CPU P-Core</label><value>5800</value>"), "XML missing FT_CPU_CLK_MHZ");

        // When ADL is inactive, GPU ADL sensors must be omitted so RTSS does not flash 0 values
        var noAdlSnap = new TelemetrySnapshot { IsAmdAdlActive = false, GpuPowerW = 0, GpuEdgeTempC = 0 };
        string xmlNoAdl = RtssOverlayBridgeEngine.BuildAida64Xml(noAdlSnap, isPs5Active: false, activeGamePid: 0, ramSpeedMhz: 3800);
        Require(!xmlNoAdl.Contains("FT_GPU_PWR_W") && !xmlNoAdl.Contains("FT_GPU_TEMP_C"),
            "Inactive ADL snapshot must omit GPU ADL sensor tags.");

        // 7. Win32 Shared Memory end-to-end publish + read-back verification (isolated test mapping name)
        string testMapName = $"FullThrottle_Test_AIDA_{Environment.ProcessId}";
        string tempState = Path.Combine(Path.GetTempPath(), $"ft_rtss_test_{Environment.ProcessId}.json");
        using (var bridge = new RtssOverlayBridgeEngine(runStartupRecovery: false, mappingName: testMapName, customStateFilePath: tempState))
        {
            Require(bridge.IsSharedMemoryActive, "Test RTSS bridge shared memory should be active.");
            bridge.PublishTelemetry(ps5Snap, isPs5Active: true, activeGamePid: 4242);

            IntPtr hRead = OpenFileMappingW(FileMapAllAccess, false, testMapName);
            Require(hRead != IntPtr.Zero, "OpenFileMappingW should open published test mapping.");
            try
            {
                IntPtr pRead = MapViewOfFile(hRead, FileMapAllAccess, 0, 0, UIntPtr.Zero);
                Require(pRead != IntPtr.Zero, "MapViewOfFile should succeed.");
                try
                {
                    string readBack = Marshal.PtrToStringAnsi(pRead) ?? string.Empty;
                    Require(readBack.Contains("<id>FT_VRAM_GAME_GB</id>") && readBack.Contains("<value>14.00</value>"),
                        "Shared memory read-back missing FT_VRAM_GAME_GB=14.00.");
                    Require(readBack.Contains("<id>FT_RAM_CLK_MHZ</id>") && readBack.Contains($"<value>{hostRamMhz}</value>"),
                        $"Shared memory read-back missing host RAM speed {hostRamMhz}.");
                }
                finally { UnmapViewOfFile(pRead); }
            }
            finally { CloseHandle(hRead); }

            // Dry-run activation must support both Normal & ExtremePs5 modes without launching live RTSS
            var dryPs5Logs = bridge.ActivateForGame(enabled: true, BoostMode.ExtremePs5, dryRun: true);
            var dryNormLogs = bridge.ActivateForGame(enabled: true, BoostMode.Normal, dryRun: true);
            Require(dryPs5Logs.Count > 0 && dryNormLogs.Count > 0 && !bridge.IsRtssManagedByUs,
                "Dry-run must support both Normal and ExtremePs5 modes without managing live RTSS.");
        }

        // 8. Process safety policy: RTSS & PresentMon & LHMDataProvider must never be frozen or reclaimed
        Require(VramProcessPolicy.VramNeverTouchNames.Contains("rtss"), "rtss must be in VramNeverTouchNames");
        Require(VramProcessPolicy.VramNeverTouchNames.Contains("presentmondataprovider"), "presentmondataprovider must be in VramNeverTouchNames");
        Require(VramProcessPolicy.VramNeverTouchNames.Contains("presentmon-2.3.1-x64-dlss4"), "presentmon-2.3.1-x64-dlss4 must be in VramNeverTouchNames");
        Require(VramProcessPolicy.VramNeverTouchNames.Contains("lhmdataprovider"), "lhmdataprovider must be in VramNeverTouchNames");
        Require(ProcessIsolationAndServiceEngine.IsNeverTouch("rtss") && ProcessIsolationAndServiceEngine.IsNeverTouch("presentmondataprovider"),
            "RTSS & PresentMonDataProvider must be in CPU isolation NeverTouchNames.");

        Console.WriteLine($"RtssBridgeChecks PASS ({_assertions} assertions, HostRAM={hostRamMhz}MHz)");
    }
}
