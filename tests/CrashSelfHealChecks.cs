using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FullThrottleGameMode.Core;

internal static class CrashSelfHealChecks
{
    public static void Run()
    {
        int passed = 0;
        void Check(bool condition, string reason)
        {
            if (!condition) throw new Exception(reason);
            passed++;
        }

        // 1. Recoverable GPU / WPF render-thread exceptions must be detected accurately
        var renderEx = new COMException("UCEERR_RENDERTHREADFAILURE (0x88980406)", unchecked((int)0x88980406));
        var dxgiHung = new COMException("DXGI_ERROR_DEVICE_HUNG", unchecked((int)0x887A0006));
        var d3dLost = new COMException("D3DERR_DEVICELOST", unchecked((int)0x88760868));
        var wrappedRender = new InvalidOperationException("wrapper", renderEx);
        var aggRender = new AggregateException("agg", new ArgumentException("nope"), dxgiHung);
        var msgFallback = new Exception("Failure: UCEERR_RENDERTHREADFAILURE while flushing");

        Check(CrashSelfHealPolicy.IsRecoverableRenderException(renderEx), "Direct UCEERR_RENDERTHREADFAILURE must match");
        Check(CrashSelfHealPolicy.IsRecoverableRenderException(dxgiHung), "DXGI_ERROR_DEVICE_HUNG must match");
        Check(CrashSelfHealPolicy.IsRecoverableRenderException(d3dLost), "D3DERR_DEVICELOST must match");
        Check(CrashSelfHealPolicy.IsRecoverableRenderException(wrappedRender), "Wrapped inner render exception must match");
        Check(CrashSelfHealPolicy.IsRecoverableRenderException(aggRender), "AggregateException containing render error must match");
        Check(CrashSelfHealPolicy.IsRecoverableRenderException(msgFallback), "Message-based UCEERR_RENDERTHREADFAILURE must match");
        Check(CrashSelfHealPolicy.FormatExceptionCode(wrappedRender) == "0x88980406", "FormatExceptionCode must surface inner render HResult");

        // 2. Non-render exceptions must NEVER trigger self-heal restart
        Check(!CrashSelfHealPolicy.IsRecoverableRenderException(null), "Null exception must not match");
        Check(!CrashSelfHealPolicy.IsRecoverableRenderException(new NullReferenceException("boom")), "NullReferenceException must not match");
        Check(!CrashSelfHealPolicy.IsRecoverableRenderException(new COMException("E_FAIL", unchecked((int)0x80004005))), "Generic E_FAIL COMException must not match");
        Check(CrashSelfHealPolicy.BuildSelfHealRestartArguments().Contains("--minimized") &&
              CrashSelfHealPolicy.BuildSelfHealRestartArguments().Contains(CrashSelfHealPolicy.SelfHealRestartArg),
              "Self-heal args must include --minimized and --self-heal-restart");

        // 3. Rolling restart budget enforcement (3 attempts / 5 min window, then block, then reset after window)
        string tmpDir = Path.Combine(Path.GetTempPath(), "ftgm_selfheal_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string statePath = Path.Combine(tmpDir, "self_heal_state.json");
        try
        {
            var t0 = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
            var r1 = CrashSelfHealPolicy.TryConsumeRestartBudget(statePath, t0, maxAttempts: 3);
            var r2 = CrashSelfHealPolicy.TryConsumeRestartBudget(statePath, t0.AddSeconds(30), maxAttempts: 3);
            var r3 = CrashSelfHealPolicy.TryConsumeRestartBudget(statePath, t0.AddSeconds(90), maxAttempts: 3);
            var r4 = CrashSelfHealPolicy.TryConsumeRestartBudget(statePath, t0.AddSeconds(120), maxAttempts: 3);
            Check(r1.allowed && r1.attemptNumber == 1, "Attempt 1 must be allowed");
            Check(r2.allowed && r2.attemptNumber == 2, "Attempt 2 must be allowed");
            Check(r3.allowed && r3.attemptNumber == 3, "Attempt 3 must be allowed");
            Check(!r4.allowed && r4.attemptNumber == 3, "Attempt 4 inside 5-minute window must be blocked");

            // Partial rolling-window slide: t0+6min drops t0 and t0+30s, keeps t0+90s -> allowed as attempt 2
            var r5 = CrashSelfHealPolicy.TryConsumeRestartBudget(statePath, t0.AddMinutes(6), maxAttempts: 3);
            Check(r5.allowed && r5.attemptNumber == 2, "Rolling window must expire older entries while retaining recent ones");

            // Full window expiry: t0+12min drops all prior entries -> resets to attempt 1
            var r5b = CrashSelfHealPolicy.TryConsumeRestartBudget(statePath, t0.AddMinutes(12), maxAttempts: 3);
            Check(r5b.allowed && r5b.attemptNumber == 1, "Budget must fully reset after rolling window expires");

            // Corrupted state JSON must degrade safely instead of crashing
            File.WriteAllText(statePath, "{corrupt json!!!");
            var r6 = CrashSelfHealPolicy.TryConsumeRestartBudget(statePath, t0.AddMinutes(13), maxAttempts: 3);
            Check(r6.allowed && r6.attemptNumber == 1, "Corrupted state file must recover safely");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        // 4. TelemetryAndHealthEngine concurrent Capture + Dispose safety (guards against atiadlxx.dll UAF race)
        var power = new CpuTopologyAndPowerEngine(new AppConfig());
        using var timer = new TimerAndMemoryEngine();
        var telemetry = new TelemetryAndHealthEngine(power.Topology);
        Exception? raceError = null;
        var pollTask = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 6; i++)
                {
                    telemetry.Capture(timer, power);
                    Thread.Sleep(5);
                }
            }
            catch (Exception ex) { raceError = ex; }
        });
        Thread.Sleep(10);
        telemetry.Dispose();
        telemetry.Dispose(); // idempotent double-dispose must never throw
        Check(pollTask.Wait(TimeSpan.FromSeconds(5)), "Concurrent Capture+Dispose must not deadlock");
        Check(raceError == null, $"Concurrent Capture+Dispose must not throw: {raceError}");

        Console.WriteLine($"CrashSelfHealChecks PASS ({passed} assertions)");
    }
}
