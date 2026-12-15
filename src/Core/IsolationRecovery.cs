using FullThrottleGameMode.Native;

namespace FullThrottleGameMode.Core;

internal static class IsolationRecovery
{
    internal static long CreationTime(IntPtr process) =>
        Win32Native.GetProcessTimes(process, out long creation, out _, out _, out _) ? creation : 0;

    // All callbacks operate on the same already-opened, identity-checked process handle.
    // A successful step is removed immediately, so retry never repeats completed changes.
    internal static bool Restore(SavedProcessState state, long actualCreation,
        Func<bool> priority, Func<bool> affinity, Func<bool> eco)
    {
        if (state.CreationFileTime <= 0 || actualCreation <= 0) return false;
        if (state.CreationFileTime != actualCreation) return true;
        if (state.PriorityChanged && Attempt(priority)) state.PriorityChanged = false;
        if (state.AffinityChanged && Attempt(affinity)) state.AffinityChanged = false;
        if (state.EcoQoSApplied && Attempt(eco)) state.EcoQoSApplied = false;
        return !state.PriorityChanged && !state.AffinityChanged && !state.EcoQoSApplied;
    }

    private static bool Attempt(Func<bool> operation)
    {
        try { return operation(); }
        catch { return false; }
    }
}
