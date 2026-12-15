using FullThrottleGameMode.Core;
internal static class PowerChecks
{
    public static void Run()
    {
        int count = 0;
        void Check(bool ok, string message) { if (!ok) throw new Exception(message); count++; }
        Guid original = Guid.NewGuid(), target = Guid.NewGuid(), active = original;
        var state = new PowerPlanRecovery();
        int calls = 0;
        uint Change(Guid value) { calls++; active = value; return 0; }
        Check(state.Activate(Guid.Empty, target, Change, () => active) != 0 && calls == 0 && !state.Pending,
            "Unknown original scheme must prevent switching.");
        Check(state.Activate(original, original, Change, () => active) == 0 && calls == 0 && !state.Pending,
            "Equal schemes must not create a restore obligation.");
        Check(state.Activate(original, target, Change, () => active) == 0 && state.Pending && state.Original == original,
            "Successful switch must remember its exact original.");
        Check(state.Activate(target, Guid.NewGuid(), Change, () => active) != 0 && calls == 1 && state.Original == original,
            "A pending obligation cannot be overwritten by another activation.");
        Check(!state.Restore(_ => 5, () => active) && state.Pending, "Native restore failure must retain state.");
        Check(!state.Restore(_ => 0, () => Guid.Empty) && state.Pending,
            "A successful setter without readback confirmation must remain pending.");
        Check(state.Restore(Change, () => active) && !state.Pending && state.Original == Guid.Empty,
            "Confirmed restore clears original and pending together.");
        int before = calls;
        Check(state.Restore(Change, () => active) && calls == before, "Repeated restoration must be idempotent.");
        Check(state.Activate(original, target, _ => 5, () => original) != 0 && !state.Pending,
            "Failed switch with confirmed original needs no restoration.");
        Check(state.Activate(original, target, _ => 5, () => Guid.Empty) != 0 && state.Pending,
            "Failed switch with unknown resulting state must remain recoverable.");
        Check(!state.Restore(_ => throw new Exception("injected"), () => target) && state.Pending,
            "Thrown restoration callback must retain the original obligation.");
        bool releaseFails = true;
        int acquires = 0, releases = 0;
        using var timer = new TimerAndMemoryEngine((desired, acquire) =>
        {
            if (acquire) { acquires++; return (0, desired); }
            releases++;
            return releaseFails ? (-1, desired) : (0, 10000u);
        }, () => (0, 156250u, 5000u, 10000u));
        Check(timer.LockHighPrecisionTimer().ok && timer.HasPendingRecovery && acquires == 1,
            "Timer acquisition creates exactly one release obligation.");
        Check(timer.LockHighPrecisionTimer().ok && acquires == 1, "Repeated acquisition cannot double-lock timer.");
        timer.ReleaseHighPrecisionTimer();
        Check(timer.HasPendingRecovery && releases == 1, "Failed cancellation must retain its request.");
        releaseFails = false;
        timer.ReleaseHighPrecisionTimer();
        Check(!timer.HasPendingRecovery && releases == 2, "Successful retry must release the retained request.");
        timer.ReleaseHighPrecisionTimer();
        Check(releases == 2, "Completed cancellation cannot decrement timer a second time.");

        // NTSTATUS 0xC0000245 (STATUS_TIMER_RESOLUTION_NOT_SET) means kernel already cleared the lock
        using var alreadyClearedTimer = new TimerAndMemoryEngine((desired, acquire) =>
            acquire ? (0, desired) : (unchecked((int)0xC0000245), 10000u),
            () => (0, 156250u, 5000u, 10000u));
        Check(alreadyClearedTimer.LockHighPrecisionTimer().ok && alreadyClearedTimer.HasPendingRecovery, "Timer lock armed");
        alreadyClearedTimer.ReleaseHighPrecisionTimer();
        Check(!alreadyClearedTimer.HasPendingRecovery, "STATUS_TIMER_RESOLUTION_NOT_SET (0xC0000245) must clear pending timer state");
        Console.WriteLine($"PowerChecks PASS ({count} assertions, simulated power and timer APIs)");
    }
}
