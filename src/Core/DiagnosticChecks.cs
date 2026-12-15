namespace FullThrottleGameMode.Core;

// Both diagnostic entry points exercise the same invariants. The active user's
// game overrides are valid preferences, so exercise defaults on a fresh object.
internal static class DiagnosticChecks
{
    public static void VerifyModes(GameDetectorAndOrchestrator engine)
    {
        var defaults = new AppConfig();
        if (engine.Config.ConfigSchemaVersion < 12 ||
            defaults.AutoGpuOverclockOnGameStart || defaults.UseCustomDesktopGpuProfile ||
            defaults.GpuOcProfile == null || defaults.GpuDesktopProfile == null ||
            defaults.AutoDetectUnknownFullscreenGames || !defaults.FreezeBackgroundAppsOnGameStart ||
            !defaults.BoostGameGpuVramPriority || !defaults.UnloadWallpaperForVram || !defaults.ResetBloatedSteamWebHelperGpu ||
            !defaults.ExtremePurgeWindowsVram ||
            !defaults.ExtremeDisableAmdDvr || !defaults.ExtremeCloseRadeonPanel || !defaults.ExtremeCloseWeixin ||
            !defaults.ExtremeSuspendExplorerShell || !defaults.ExtremeSuspendStageDeck ||
            !defaults.ExtremeCloseEntertainmentVramApps || !defaults.ExtremeResetAllGpuChildProcesses)
            throw new InvalidOperationException("配置版本或出厂策略检查失败。");

        var fixture = new GameEntry { ProcessName = "Cyberpunk2077" };
        fixture.ModeOverride = GameDetectorAndOrchestrator.DefaultGameMode(fixture.ProcessName);
        if (engine.ResolveEffectiveMode(fixture) != BoostMode.ExtremePs5)
            throw new InvalidOperationException("游戏的极限档位未生效。");
        var gtaFixture = new GameEntry { ProcessName = "GTA5_Enhanced" };
        gtaFixture.ModeOverride = GameDetectorAndOrchestrator.DefaultGameMode(gtaFixture.ProcessName);
        if (engine.ResolveEffectiveMode(gtaFixture) != BoostMode.ExtremePs5)
            throw new InvalidOperationException("GTA5 增强版的极限档位未生效。");
        fixture.ModeOverride = GameModeOverride.Normal;
        if (engine.ResolveEffectiveMode(fixture) != BoostMode.Normal)
            throw new InvalidOperationException("游戏的普通档位未生效。");
        fixture.ModeOverride = GameModeOverride.FollowGlobal;
        if (!Enum.IsDefined(typeof(BoostMode), engine.Config.DefaultBoostMode) ||
            engine.ResolveEffectiveMode(fixture) != engine.Config.DefaultBoostMode ||
            engine.ResolveEffectiveMode(null) != engine.Config.DefaultBoostMode)
            throw new InvalidOperationException("全局档位检查失败。");
    }

    public static void VerifySnapshot(TelemetrySnapshot snapshot)
    {
        if (!double.IsFinite(snapshot.CpuTotalLoadPct) || snapshot.CpuTotalLoadPct is < 0 or > 100 ||
            snapshot.CpuLoadHistory.Length < 2 || !double.IsFinite(snapshot.RamTotalGb) || snapshot.RamTotalGb <= 0 ||
            !double.IsFinite(snapshot.RamUsedGb) || snapshot.RamUsedGb < 0 || snapshot.RamUsedGb > snapshot.RamTotalGb)
            throw new InvalidOperationException("CPU 或内存读数超出有效范围。");
        var vb = snapshot.LiveVramBreakdown;
        if (vb == null || !vb.IsFresh()) return;
        double[] values = { vb.TotalAdapterMb, vb.TotalDedicatedMb, vb.GameDedicatedMb, vb.FreeDedicatedMb,
            vb.SystemDwmDedicatedMb, vb.OtherBgDedicatedMb, vb.ReclaimableBgDedicatedMb, vb.EstimatedPs5AvailableMb };
        if (!vb.AdapterUsageMeasured || vb.TotalAdapterMb <= 0 ||
            values.Any(value => !double.IsFinite(value) || value < 0 || value > vb.TotalAdapterMb + 0.1) ||
            Math.Abs(vb.TotalDedicatedMb + vb.FreeDedicatedMb - vb.TotalAdapterMb) > 0.5 ||
            Math.Abs(vb.GameDedicatedMb + vb.SystemDwmDedicatedMb + vb.OtherBgDedicatedMb +
                vb.ReclaimableBgDedicatedMb - vb.TotalDedicatedMb) > 0.5)
            throw new InvalidOperationException("显存分项与总量不一致。");
    }
}
