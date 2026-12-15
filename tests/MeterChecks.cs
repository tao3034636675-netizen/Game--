using FullThrottleGameMode.Core;

public static class MeterChecks
{
    public static void Run()
    {
        int passed = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Meter check failed: " + message);
            passed++;
        }
        static VramUsageSnapshot Sample(double capacity, double used) => new()
        {
            HasData = true, AdapterUsageMeasured = true, TotalAdapterMb = capacity,
            TotalDedicatedMb = used, GamePid = 42, CapturedAtUtc = DateTime.UtcNow.AddSeconds(-2)
        };
        var full = Sample(16384, 16384);
        VramMeasurementMath.Reconcile(full, 0, 8000, 4000, 0, 8384, false);
        Check(full.EstimatedPs5AvailableMb == 0 && full.FreeDedicatedMb == 0,
            "A full adapter with no reclaimable background has zero availability, including no 1 GB floor");

        var normal = Sample(16000, 12000);
        VramMeasurementMath.Reconcile(normal, 4000, 2000, 1800, 4000, 2000, false);
        Check(Math.Abs(normal.EstimatedPs5AvailableMb - 11400) < 0.001,
            "Estimate counts free memory, existing game allocation and 85% empirical reclaim ratio of identified background memory");
        Check(normal.SystemDwmDedicatedMb == 2000 && normal.OtherBgDedicatedMb == 2000,
            "DWM and unidentified memory remain fully reserved");
        VramMeasurementMath.Reconcile(normal, 4000, 2000, 1800, 4000, 2000, true);
        Check(normal.EstimatedPs5AvailableMb == 8000, "Already-active mode has no second predicted saving");

        // Cross-process DXGI swapchain sharing between open 4K apps and dwm.exe (after pre-clamping DVR mirror)
        var dvrMirror = Sample(16191, 5990);
        VramMeasurementMath.Reconcile(dvrMirror, 0, 1518, 1392, 4980, 230, false);
        Check(dvrMirror.SystemDwmDedicatedMb < 1400 && dvrMirror.DwmOnlyDedicatedMb <= dvrMirror.SystemDwmDedicatedMb,
            "Cross-process swapchain frontbuffer overlap between apps and DWM is proportionally reconciled");
        Check(Math.Abs(dvrMirror.GameDedicatedMb + dvrMirror.SystemDwmDedicatedMb +
            dvrMirror.ReclaimableBgDedicatedMb + dvrMirror.OtherBgDedicatedMb - 5990) < 0.001,
            "Reconciliation preserves exact adapter total across all buckets");

        // DX12 Flip-Model swapchain frontbuffer sharing during gameplay: as game grows from 3 GB to 13.8 GB and DWM
        // maps 600-900 MB of shared flip-chain handles, game-available VRAM (Free + Game) must stay invariant!
        var flipEarly = Sample(16191, 3500);
        VramMeasurementMath.Reconcile(flipEarly, 3000, 1100, 1080, 0, 0, true);
        var flipLate = Sample(16191, 14300);
        VramMeasurementMath.Reconcile(flipLate, 13800, 1400, 1380, 0, 0, true);
        Check(Math.Abs(flipEarly.EstimatedPs5AvailableMb - 15691) < 0.001 &&
              Math.Abs(flipLate.EstimatedPs5AvailableMb - 15691) < 0.001 &&
              Math.Abs(flipLate.SystemDwmDedicatedMb - 500) < 0.001,
            "DX12 flip swapchain handle sharing in DWM must never shrink Free + Game availability mid-game");

        var overlap = Sample(1000, 800);
        VramMeasurementMath.Reconcile(overlap, 600, 600, 300, 300, 100, false);
        Check(Math.Abs(overlap.GameDedicatedMb + overlap.SystemDwmDedicatedMb +
            overlap.ReclaimableBgDedicatedMb + overlap.OtherBgDedicatedMb - 800) < 0.001,
            "Process overlap cannot inflate the adapter total or displayed buckets");
        Check(overlap.FreeDedicatedMb == 200 && overlap.EstimatedPs5AvailableMb <= 1000,
            "Availability stays inside real capacity");
        var partial = Sample(1000, 800);
        VramMeasurementMath.Reconcile(partial, 100, 100, 80, 100, 0, false);
        Check(partial.OtherBgDedicatedMb == 500, "Unattributed adapter usage remains reserved");
        var unknown = new VramUsageSnapshot { TotalAdapterMb = 16000 };
        VramMeasurementMath.Reconcile(unknown, 0, 0, 0, 0, 0, false);
        Check(!unknown.IsFresh() && unknown.FreeDedicatedMb == 0 && unknown.EstimatedPs5AvailableMb == 0,
            "Counter failure cannot become an empty 16 GB adapter");
        var before = Sample(16000, 12000);
        before.GameDedicatedMb = 4000;
        var after = Sample(16000, 10000);
        after.GameDedicatedMb = 5000;
        after.CapturedAtUtc = before.CapturedAtUtc.AddSeconds(1);
        Check(VramMeasurementMath.TryMeasureReduction(before, after, true, out double reduction) && reduction == 3000,
            "Background comparison accounts for changing game allocation");
        after.IsCached = true;
        Check(!VramMeasurementMath.TryMeasureReduction(before, after, true, out reduction) && reduction == 0,
            "Cached results cannot report savings");
        after.IsCached = false;
        after.GamePid = 43;
        Check(!VramMeasurementMath.TryMeasureReduction(before, after, true, out _),
            "Samples for different games cannot be compared");
        after.GamePid = before.GamePid;
        after.CapturedAtUtc = before.CapturedAtUtc;
        Check(!VramMeasurementMath.TryMeasureReduction(before, after, true, out _),
            "The same measurement cannot count as a fresh after sample");
        after.CapturedAtUtc = DateTime.UtcNow.AddSeconds(-30);
        Check(!VramMeasurementMath.TryMeasureReduction(before, after, true, out _),
            "Expired data cannot report savings");
        before.CapturedAtUtc = DateTime.UtcNow.AddMinutes(1);
        Check(!before.IsFresh(), "Clock rollback cannot make future data fresh");
        Console.WriteLine($"MeterChecks PASS ({passed} assertions)");
    }
}
