using FullThrottleGameMode.Core;

internal static class IsolationChecks
{
    public static void Run()
    {
        int assertions = 0;
        void Check(bool value, string reason) { if (!value) throw new Exception(reason); assertions++; }
        SavedProcessState Fixture() => new()
        {
            Pid = 1234, CreationFileTime = 100, PriorityChanged = true, AffinityChanged = true, EcoQoSApplied = true
        };
        var state = Fixture();
        int priority = 0, affinity = 0, eco = 0;
        bool completed = IsolationRecovery.Restore(state, 100,
            () => { priority++; return true; }, () => { affinity++; return false; }, () => { eco++; return true; });
        Check(!completed, "Partial setter failure must remain pending.");
        Check(!state.PriorityChanged && state.AffinityChanged && !state.EcoQoSApplied,
            "Only confirmed successful steps are removed.");
        completed = IsolationRecovery.Restore(state, 100,
            () => { priority++; return true; }, () => { affinity++; return true; }, () => { eco++; return true; });
        Check(completed, "A later retry must complete the remaining step.");
        Check(priority == 1 && affinity == 2 && eco == 1, "Retry must not repeat completed setters.");
        IsolationRecovery.Restore(state, 100, () => throw new Exception(), () => throw new Exception(), () => throw new Exception());
        Check(!state.PriorityChanged && !state.AffinityChanged && !state.EcoQoSApplied, "Repeated restoration is idempotent.");
        state = Fixture();
        int calls = 0;
        bool Setter() { calls++; return true; }
        Check(IsolationRecovery.Restore(state, 101, Setter, Setter, Setter) && calls == 0,
            "Reused PID must be discarded without touching the new process.");
        Check(!IsolationRecovery.Restore(state, 0, Setter, Setter, Setter) && calls == 0,
            "Unqueryable creation time must retain its record without changing the process.");
        state.CreationFileTime = 0;
        Check(!IsolationRecovery.Restore(state, 100, Setter, Setter, Setter) && calls == 0,
            "Missing original identity must retain its record without native operations.");
        state = Fixture();
        Check(!IsolationRecovery.Restore(state, 100, () => throw new Exception("injected"), Setter, Setter),
            "Thrown setter must leave its step pending.");
        Check(state.PriorityChanged && !state.AffinityChanged && !state.EcoQoSApplied && calls == 2,
            "Thrown first step must not prevent the remaining settings from restoring.");
        Console.WriteLine($"IsolationChecks PASS ({assertions} assertions, simulated handles and setters)");
    }
}
