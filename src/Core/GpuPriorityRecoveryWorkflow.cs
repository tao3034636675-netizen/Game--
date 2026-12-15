namespace FullThrottleGameMode.Core;

internal enum PriorityRecoveryResult { Complete, Retry, Retired }

internal static class GpuPriorityRecoveryWorkflow
{
    internal static bool HasChanges(SavedGpuVramProcessState state) =>
        state.GpuPriorityChanged || state.MemoryPriorityChanged || state.CpuPriorityChanged;

    internal static PriorityRecoveryResult Restore(SavedGpuVramProcessState state, long actualStartTimeTicks,
        bool processExited, Func<bool> restoreGpu, Func<bool> restoreMemory, Func<bool> restoreCpu)
    {
        if (processExited) return PriorityRecoveryResult.Retired;
        if (state.StartTimeTicks <= 0 || actualStartTimeTicks <= 0) return PriorityRecoveryResult.Retry;
        if (state.StartTimeTicks != actualStartTimeTicks) return PriorityRecoveryResult.Retired;
        if (state.GpuPriorityChanged)
        {
            try { if (restoreGpu()) state.GpuPriorityChanged = false; } catch { }
        }
        if (state.MemoryPriorityChanged && state.OriginalMemoryPriority >= 1 && state.OriginalMemoryPriority <= 5)
        {
            try { if (restoreMemory()) state.MemoryPriorityChanged = false; } catch { }
        }
        if (state.CpuPriorityChanged && state.OriginalCpuPriority != 0)
        {
            try { if (restoreCpu()) state.CpuPriorityChanged = false; } catch { }
        }
        return HasChanges(state) ? PriorityRecoveryResult.Retry : PriorityRecoveryResult.Complete;
    }
}
