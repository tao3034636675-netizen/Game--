using System;
using System.Linq;
using FullThrottleGameMode.Core;

internal static class WindowChecks
{
    private sealed class Snapshot
    {
        internal string Id = "";
        internal int OriginalX;
    }

    public static void Run()
    {
        int checks = 0;
        void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
            checks++;
        }
        Check(WindowRecovery.MatchProcess(10, 100, 10, 100) == WindowRecoveryIdentity.Match,
            "Original StageDeck or window owner must remain eligible for restoration");
        Check(WindowRecovery.MatchProcess(10, 100, 10, 101) == WindowRecoveryIdentity.Gone,
            "A reused PID must no longer keep the former process pending");
        Check(WindowRecovery.MatchProcess(10, 100, 11, 100) == WindowRecoveryIdentity.Gone,
            "A replacement process must never receive the former process's notification");
        var closed = new Snapshot { Id = "closed", OriginalX = 17 };
        var replaced = new Snapshot { Id = "reused-hwnd-or-pid", OriginalX = 28 };
        var blocked = new Snapshot { Id = "access-denied", OriginalX = 39 };
        var failed = new Snapshot { Id = "placement-failed", OriginalX = 40 };
        var healthy = new Snapshot { Id = "healthy", OriginalX = 51 };
        int attempted = 0;
        var first = WindowRecovery.Restore(new[] { closed, replaced, blocked, failed, healthy }, x =>
            x == closed || x == replaced ? WindowRecoveryIdentity.Gone :
            x == blocked ? WindowRecoveryIdentity.Unavailable : WindowRecoveryIdentity.Match,
            x => { attempted++; return x == healthy; });
        Check(attempted == 2, "Closed, reused and unverifiable owners must never receive placement calls");
        Check(first.Restored == 1, "Only confirmed placement success counts as restored");
        Check(first.Pending.SequenceEqual(new[] { blocked, failed }), "Access and placement failures must remain pending");
        Check(ReferenceEquals(first.Pending[1], failed) && failed.OriginalX == 40, "Retry must retain the original snapshot object and coordinates");
        var second = WindowRecovery.Restore(first.Pending, _ => WindowRecoveryIdentity.Match, _ => true);
        Check(second.Restored == 2 && second.Pending.Count == 0, "A later successful retry must clear pending work");
        var throwing = WindowRecovery.Restore(new[] { blocked, failed }, x =>
        {
            if (x == blocked) throw new InvalidOperationException("simulated identity failure");
            return WindowRecoveryIdentity.Match;
        }, _ => throw new InvalidOperationException("simulated native failure"));
        Check(throwing.Pending.Count == 2 && throwing.Restored == 0, "Identity and native exceptions must retain pending work");
        Console.WriteLine($"WindowChecks PASS ({checks} assertions)");
    }
}
