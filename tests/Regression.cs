using FullThrottleGameMode.Core;

internal static class Regression
{
    private static void ExpectFailure(Action test)
    {
        try { test(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Invalid sample was incorrectly accepted.");
    }

    private static void Diagnostics()
    {
        var sample = new TelemetrySnapshot
        {
            CpuTotalLoadPct = 12, CpuLoadHistory = new[] { 15d, 12d }, RamTotalGb = 32, RamUsedGb = 16,
            LiveVramBreakdown = new VramUsageSnapshot
            {
                TotalAdapterMb = 8192, TotalDedicatedMb = 5000, SystemDwmDedicatedMb = 1000,
                GameDedicatedMb = 2000, ReclaimableBgDedicatedMb = 1500, OtherBgDedicatedMb = 500,
                EstimatedPs5AvailableMb = 5942, HasData = true, AdapterUsageMeasured = true
            }
        };
        DiagnosticChecks.VerifySnapshot(sample);
        sample.LiveVramBreakdown.SystemDwmDedicatedMb = 999;
        ExpectFailure(() => DiagnosticChecks.VerifySnapshot(sample));
        sample.LiveVramBreakdown.SystemDwmDedicatedMb = 1000;
        sample.LiveVramBreakdown.EstimatedPs5AvailableMb = 9999;
        ExpectFailure(() => DiagnosticChecks.VerifySnapshot(sample));
        sample.LiveVramBreakdown = null;
        sample.CpuTotalLoadPct = double.NaN;
        ExpectFailure(() => DiagnosticChecks.VerifySnapshot(sample));
        sample.CpuTotalLoadPct = 0;
        sample.RamUsedGb = 33;
        ExpectFailure(() => DiagnosticChecks.VerifySnapshot(sample));
        if (GameDetectorAndOrchestrator.DefaultGameMode("CYBERPUNK2077") != GameModeOverride.ExtremePs5 ||
            GameDetectorAndOrchestrator.DefaultGameMode("PBZ") != GameModeOverride.ExtremePs5 ||
            GameDetectorAndOrchestrator.DefaultGameMode("Client-Win64-Shipping") != GameModeOverride.FollowGlobal)
            throw new Exception("Factory game profile defaults changed.");
        Console.WriteLine("Diagnostics PASS (6 assertions)");
    }

    static int Main()
    {
        try
        {
            Diagnostics();
            LifecycleChecks.Run();
            IsolationChecks.Run();
            PowerChecks.Run();
            WindowChecks.Run();
            LedgerChecks.Run();
            MeterChecks.Run();
            WindowsVramChecks.Run();
            CrashSelfHealChecks.Run();
            RtssBridgeChecks.Run();
            SessionReportChecks.Run();
            Console.WriteLine("REGRESSION_OK");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
