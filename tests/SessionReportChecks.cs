using FullThrottleGameMode.Core;

internal static class SessionReportChecks
{
    private static int _assertions;

    private static void Require(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException($"SessionReportCheck FAILED: {msg}");
        _assertions++;
    }

    public static void Run()
    {
        _assertions = 0;

        // 1. FrametimeHistogram math (harmonic AVG + exact P99 1% Low + outlier/Alt-Tab filtering)
        var hist = new FrametimeHistogram();
        for (int i = 0; i < 988; i++) hist.AddFrame(8.0);  // 125 FPS
        for (int i = 0; i < 12; i++) hist.AddFrame(16.0);  // 62.5 FPS (slowest 1.2%)
        // Must ignore invalid / Alt-Tab stall / dropped frames
        hist.AddFrame(0.0);
        hist.AddFrame(0.3);
        hist.AddFrame(3500.0);
        hist.AddFrame(double.NaN);

        Require(hist.Count == 1000, $"Expected 1000 valid frames, got {hist.Count}");
        double expectedAvg = 1000.0 * 1000.0 / (988 * 8.0 + 12 * 16.0);
        Require(Math.Abs(hist.ComputeAvgFps() - expectedAvg) < 0.05,
            $"Expected AVG={expectedAvg:F2}, got {hist.ComputeAvgFps():F2}");
        Require(Math.Abs(hist.ComputePercentileLowFps(99.0) - 62.5) < 0.2,
            $"Expected 1% Low=62.5, got {hist.ComputePercentileLowFps(99.0):F2}");

        // 2. LHMDPSharedMemory XML parser (real 14700KF layout)
        string sampleLhmXml =
            "<sensor><id>/lpc/nct6798d/0/voltage/0</id><name>Vcore</name><type>Voltage</type><value>1.240</value></sensor>" +
            "<sensor><id>/intelcpu/0/temperature/0</id><name>Core Max</name><type>Temperature</type><value>71.0</value></sensor>" +
            "<sensor><id>/intelcpu/0/temperature/22</id><name>CPU Package</name><type>Temperature</type><value>68.5</value></sensor>" +
            "<sensor><id>/intelcpu/0/temperature/24</id><name>CPU Core #2 Distance to TjMax</name><type>Temperature</type><value>32.0</value></sensor>" +
            "<sensor><id>/intelcpu/0/power/0</id><name>CPU Package</name><type>Power</type><value>126.4</value></sensor>";

        var parsed = SessionReportEngine.ParseLhmCpuPackageXml(sampleLhmXml);
        Require(parsed.tempC.HasValue && Math.Abs(parsed.tempC.Value - 68.5) < 0.01,
            $"Expected CPU Package temp=68.5, got {parsed.tempC}");
        Require(parsed.powerW.HasValue && Math.Abs(parsed.powerW.Value - 126.4) < 0.01,
            $"Expected CPU Package power=126.4, got {parsed.powerW}");

        // Fallback to Core Max when CPU Package missing
        string fallbackXml = "<sensor><id>/intelcpu/0/temperature/0</id><name>Core Max</name><type>Temperature</type><value>63.0</value></sensor>";
        var parsedFb = SessionReportEngine.ParseLhmCpuPackageXml(fallbackXml);
        Require(parsedFb.tempC.HasValue && Math.Abs(parsedFb.tempC.Value - 63.0) < 0.01,
            "Should fall back to Core Max when CPU Package temp is absent.");

        // 3. Full session recording with warmup separation + disk persistence + export + delete
        string tmpDir = Path.Combine(Path.GetTempPath(), $"ft_session_test_{Environment.ProcessId}_{Guid.NewGuid():N}");
        string tmpStore = Path.Combine(tmpDir, "session_reports.json");
        try
        {
            var eng = new SessionReportEngine(persistState: true, customStoragePath: tmpStore);
            eng.StartSession("赛博朋克 2077", 4242, @"D:\Games\Cyberpunk2077.exe", BoostMode.ExtremePs5, dryRun: false);

            // Warmup desktop-launch idle tick (should NOT pollute steady Min Power / Min Temp!)
            eng.RecordSyntheticSample(
                new TelemetrySnapshot { IsAmdAdlActive = true, GpuPowerW = 48, GpuEdgeTempC = 45, GpuHotspotTempC = 49, CpuPeakPCoreMhz = 5200, CpuTotalLoadPct = 15 },
                cpuTempC: 44.0, cpuPowerW: 32.0, presentMonFrametimesMs: null, isSteady: false);

            // 4 steady gameplay ticks + 200 frames
            double[] steadyGpuW = { 310, 355, 290, 345 };
            double[] steadyCpuT = { 64.0, 76.0, 68.0, 72.0 };
            double[] steadyCpuW = { 110.0, 148.0, 120.0, 134.0 };
            double[] frameBatch = Enumerable.Repeat(7.0, 49).Concat(new[] { 12.5 }).ToArray(); // 50 frames/tick

            for (int i = 0; i < 4; i++)
            {
                var snap = new TelemetrySnapshot
                {
                    IsAmdAdlActive = true,
                    GpuPowerW = (int)steadyGpuW[i],
                    GpuEdgeTempC = 60 + i,
                    GpuHotspotTempC = 76 + i,
                    CpuPeakPCoreMhz = 5800,
                    CpuTotalLoadPct = 45,
                    LiveVramBreakdown = new VramUsageSnapshot
                    {
                        HasData = true,
                        TotalAdapterMb = 16191,
                        TotalDedicatedMb = 15167,
                        GameDedicatedMb = 14336
                    }
                };
                eng.RecordSyntheticSample(snap, steadyCpuT[i], steadyCpuW[i], frameBatch, isSteady: true);
            }

            var livePreview = eng.GetLiveSessionPreview();
            Require(livePreview != null && livePreview.HasFpsData && livePreview.ValidFrameCount == 200,
                "Live session preview should reflect 200 recorded frames.");

            var saved = eng.CompleteSession();
            Require(saved != null, "CompleteSession should save valid session report.");
            Require(saved!.HasFpsData && saved.ValidFrameCount == 200, "Saved report should have 200 frames.");
            Require(saved.AvgFps > 130 && saved.OnePercentLowFps > 75 && saved.OnePercentLowFps < 85,
                $"Unexpected FPS metrics: AVG={saved.AvgFps}, 1%Low={saved.OnePercentLowFps}");

            // Warmup 48W / 44C / 32W must be excluded from steady Min!
            Require(Math.Abs(saved.GpuPowerMinW - 290.0) < 0.1, $"Expected GpuPowerMinW=290, got {saved.GpuPowerMinW}");
            Require(Math.Abs(saved.GpuPowerMaxW - 355.0) < 0.1, $"Expected GpuPowerMaxW=355, got {saved.GpuPowerMaxW}");
            Require(Math.Abs(saved.GpuPowerAvgW - 325.0) < 0.1, $"Expected GpuPowerAvgW=325, got {saved.GpuPowerAvgW}");

            Require(Math.Abs(saved.CpuPowerAvgW - 128.0) < 0.1, $"Expected CpuPowerAvgW=128, got {saved.CpuPowerAvgW}");
            Require(Math.Abs(saved.CpuPowerMaxW - 148.0) < 0.1, $"Expected CpuPowerMaxW=148, got {saved.CpuPowerMaxW}");
            Require(Math.Abs(saved.CpuPowerMinW - 110.0) < 0.1, $"Expected CpuPowerMinW=110, got {saved.CpuPowerMinW}");

            Require(Math.Abs(saved.CpuTempMaxC - 76.0) < 0.1, $"Expected CpuTempMaxC=76, got {saved.CpuTempMaxC}");
            Require(Math.Abs(saved.CpuTempMinC - 64.0) < 0.1, $"Expected CpuTempMinC=64, got {saved.CpuTempMinC}");
            Require(Math.Abs(saved.CpuTempAvgC - 70.0) < 0.1, $"Expected CpuTempAvgC=70, got {saved.CpuTempAvgC}");
            Require(Math.Abs(saved.PeakVramGameGb - 14.0) < 0.05 && Math.Abs(saved.PeakVramAvailGb - 15.0) < 0.05,
                $"Expected PeakVRAM 14.0/15.0G, got {saved.PeakVramGameGb}/{saved.PeakVramAvailGb}");

            // Reload from disk in fresh engine instance
            var engReloaded = new SessionReportEngine(persistState: true, customStoragePath: tmpStore);
            var list = engReloaded.GetReportsSnapshot();
            Require(list.Count == 1 && list[0].GameName == "赛博朋克 2077" && list[0].GpuPowerMaxW == 355.0,
                "Reloaded session reports did not match persisted JSON.");

            // Plain text format + file export
            string txt = list[0].FormatPlainTextReport();
            Require(txt.Contains("平均帧") && txt.Contains("1% Low") && txt.Contains("最高功耗") && txt.Contains("最低功耗") && txt.Contains("CPU 温度"),
                "Formatted text report missing required sections.");
            string exportedPath = engReloaded.ExportReportToTextFile(list[0]);
            Require(File.Exists(exportedPath) && File.ReadAllText(exportedPath).Contains("355 W"),
                "Exported text file should exist with GPU peak wattage.");

            // Dry-run session must NOT be saved
            engReloaded.StartSession("DryRunGame", 1, "", BoostMode.Normal, dryRun: true);
            engReloaded.RecordSyntheticSample(new TelemetrySnapshot { IsAmdAdlActive = true, GpuPowerW = 200 }, 60, 80, frameBatch, true);
            Require(engReloaded.CompleteSession() == null && engReloaded.GetReportsSnapshot().Count == 1,
                "Dry-run session must never persist to history.");

            // Delete report works cleanly
            Require(engReloaded.DeleteReport(saved.Id) && engReloaded.GetReportsSnapshot().Count == 0,
                "DeleteReport should remove entry and persist.");
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
        }

        Console.WriteLine($"SessionReportChecks PASS ({_assertions} assertions)");
    }
}
