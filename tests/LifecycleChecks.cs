using FullThrottleGameMode.Core;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

internal static class LifecycleChecks
{
    public static void Run()
    {
        int passed = 0;
        void Check(bool condition, string reason)
        {
            if (!condition) throw new Exception(reason);
            passed++;
        }
        var gate = new EngineLifecycle();
        Check(gate.Run(() => { }), "Initial manual activation must be allowed");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var stopReady = new ManualResetEventSlim();
        var order = new List<string>();
        var working = Task.Run(() => gate.Run(() =>
        {
            order.Add("work-start");
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new Exception("test release timeout");
            order.Add("work-end");
        }));
        if (!entered.Wait(TimeSpan.FromSeconds(5))) throw new Exception("test worker timeout");
        var stopping = Task.Run(() =>
        {
            stopReady.Set();
            gate.Stop(() => order.Add("restore"));
        });
        if (!stopReady.Wait(TimeSpan.FromSeconds(5))) throw new Exception("test stop timeout");
        release.Set();
        Check(Task.WaitAll(new Task[] { working, stopping }, TimeSpan.FromSeconds(5)), "Concurrent stop must complete");
        Check(string.Join(",", order) == "work-start,work-end,restore", "Restoration must run after the in-flight engine step");
        bool lateWork = false;
        Check(!gate.Run(() => lateWork = true) && !lateWork, "Cancelled monitor must never mutate state after restore");
        gate.Restart(() => { });
        Check(gate.Run(() => { }), "Explicit restart must permit a new session");
        int cleanup = 0;
        gate.Dispose(() => { cleanup++; gate.Stop(() => cleanup++); });
        gate.Dispose(() => cleanup++);
        gate.Restart(() => cleanup++);
        Check(cleanup == 2, "Dispose must be idempotent and support reentrant Stop without a deadlock");
        Check(!gate.Run(() => cleanup++), "Disposed engines must never be used again");
        int restored = 0, failures = 0;
        LifecycleSafety.RunAll(new Action[]
        {
            () => throw new InvalidOperationException("simulated restore failure"),
            () => restored++,
            () => throw new InvalidOperationException("second failure"),
            () => restored++
        }, _ => { failures++; throw new Exception("simulated observer failure"); });
        Check(restored == 2 && failures == 2, "A failed engine or diagnostic observer must not block other restoration");
        Console.WriteLine($"LifecycleChecks PASS ({passed} assertions)");
    }
}
