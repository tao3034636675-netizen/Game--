namespace FullThrottleGameMode.Core;

// Pure calculations shared by live telemetry and isolated regression checks.
internal static class VramMeasurementMath
{
    // Empirically calibrated on RX 9070 XT (16191 MB): PS5 Extreme Mode consistently frees ~85-95% of identified
    // reclaimable background VRAM (WallpaperEngine, StageDeck, AMD DVR/Panel, Spotify/Weixin, headless UWP, frozen GPU children).
    internal const double EmpiricalPs5ReclaimRatio = 0.85;

    internal static void Reconcile(VramUsageSnapshot snap, double game, double system, double dwm,
        double reclaimable, double other, bool extremeActive)
    {
        double used = Math.Clamp(snap.TotalDedicatedMb, 0, Math.Max(0, snap.TotalAdapterMb));
        double cleanGame = Math.Max(0, game);
        double cleanSys = Math.Max(0, system);
        double cleanDwm = Math.Clamp(dwm, 0, cleanSys > 0 ? cleanSys : Math.Max(0, dwm));
        double cleanReclaim = Math.Max(0, reclaimable);
        double cleanOther = Math.Max(0, other);

        snap.TotalDedicatedMb = used;

        // When a 3D game is active in DX12 Borderless Flip Model, dwm.exe maps shared handles to the game's 4K swapchain
        // frontbuffers, causing Windows GPU Process Memory to double-count those swapchain buffers in BOTH game and dwm.exe.
        // Keep the target game's allocation authoritative (clamped to adapter used) and constrain non-game buckets into the
        // remaining non-game adapter usage so "Free + Game" never artificially shrinks by ~1 GB as the game loads 4K textures!
        snap.GameDedicatedMb = Math.Min(cleanGame, used);
        double nonGameUsed = Math.Max(0, used - snap.GameDedicatedMb);
        double nonGameProcessSum = cleanSys + cleanReclaim + cleanOther;
        double nonGameFactor = nonGameProcessSum > nonGameUsed && nonGameProcessSum > 0
            ? nonGameUsed / nonGameProcessSum
            : 1.0;

        snap.SystemDwmDedicatedMb = Math.Max(0, cleanSys * nonGameFactor);
        snap.DwmOnlyDedicatedMb = Math.Clamp(cleanDwm * nonGameFactor, 0, snap.SystemDwmDedicatedMb);
        snap.ReclaimableBgDedicatedMb = Math.Max(0, cleanReclaim * nonGameFactor);
        snap.OtherBgDedicatedMb = Math.Max(0, nonGameUsed - snap.SystemDwmDedicatedMb - snap.ReclaimableBgDedicatedMb);

        // Only identified, eligible background allocations contribute to the PS5 estimate.
        // DWM and protected resident allocations stay 100% reserved with zero artificial minimum floor.
        snap.EstimatedPs5AvailableMb = snap.HasData
            ? Math.Clamp(snap.FreeDedicatedMb + snap.GameDedicatedMb +
                (extremeActive ? 0 : snap.ReclaimableBgDedicatedMb * EmpiricalPs5ReclaimRatio), 0, snap.TotalAdapterMb)
            : 0;
    }

    internal static bool TryMeasureReduction(VramUsageSnapshot before, VramUsageSnapshot after,
        bool excludeGame, out double reductionMb)
    {
        reductionMb = 0;
        if (!before.IsFresh() || !after.IsFresh() || before.GamePid != after.GamePid ||
            after.CapturedAtUtc <= before.CapturedAtUtc || before.TotalAdapterMb != after.TotalAdapterMb)
            return false;
        double first = before.TotalDedicatedMb - (excludeGame ? before.GameDedicatedMb : 0);
        double last = after.TotalDedicatedMb - (excludeGame ? after.GameDedicatedMb : 0);
        reductionMb = Math.Max(0, first - last);
        return true;
    }
}
