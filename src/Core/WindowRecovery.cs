namespace FullThrottleGameMode.Core;

internal enum WindowRecoveryIdentity { Match, Gone, Unavailable }

internal static class WindowRecovery
{
    internal static WindowRecoveryIdentity MatchProcess(int savedPid, long savedStartTicks,
        int currentPid, long currentStartTicks) => savedPid > 0 && savedStartTicks > 0 &&
        savedPid == currentPid && savedStartTicks == currentStartTicks
            ? WindowRecoveryIdentity.Match : WindowRecoveryIdentity.Gone;

    internal static (List<T> Pending, int Restored) Restore<T>(IEnumerable<T> snapshots,
        Func<T, WindowRecoveryIdentity> identify, Func<T, bool> restore)
    {
        var pending = new List<T>();
        int restored = 0;
        foreach (var snapshot in snapshots)
        {
            try
            {
                var identity = identify(snapshot);
                if (identity == WindowRecoveryIdentity.Gone) continue;
                if (identity == WindowRecoveryIdentity.Match && restore(snapshot))
                {
                    restored++;
                    continue;
                }
            }
            catch { }
            // Retain the original snapshot on access failures or failed restoration.
            pending.Add(snapshot);
        }
        return (pending, restored);
    }
}
