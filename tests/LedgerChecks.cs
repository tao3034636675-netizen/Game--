using System.Text.Json;
using FullThrottleGameMode.Core;

internal static class LedgerChecks
{
    public static void Run()
    {
        int assertions = 0;
        void Check(bool ok, string description) { if (!ok) throw new Exception(description); assertions++; }
        void Throws(Action action, string description)
        {
            try { action(); } catch { assertions++; return; }
            throw new Exception(description);
        }
        RecoveryFrozenProcessRecord Record() => new() { Pid = 10001, ProcessName = "mock", StartTimeTicks = 638000000000000000 };
        int suspends = 0, resumes = 0;
        var first = Record();
        Throws(() => FreezeRecoveryWorkflow.Suspend(first, () => throw new IOException(),
            () => { suspends++; return true; }, () => { resumes++; return true; }), "write failure must propagate");
        Check(suspends == 0 && resumes == 0, "write failure must prevent suspend");

        var order = new List<string>();
        var second = Record();
        Check(FreezeRecoveryWorkflow.Suspend(second, () => order.Add(second.Phase),
            () => { order.Add("syscall"); return true; }, () => true), "freeze should succeed");
        Check(string.Join(",", order) == "Prepared,syscall,Suspended", "write-ahead ordering");
        Check(second.OwnedInMemory, "live owner tracked");
        int writes = 0;
        var rollback = Record();
        Throws(() => FreezeRecoveryWorkflow.Suspend(rollback, () => { if (++writes == 2) throw new IOException(); },
            () => true, () => { resumes++; return true; }), "commit failure must propagate");
        Check(rollback.Phase == "Completed" && !rollback.OwnedInMemory && resumes == 1, "failed commit compensates its own suspend once");

        var pending = Record(); pending.Phase = "Prepared";
        int calls = 0;
        Check(!FreezeRecoveryWorkflow.Resume(pending, () => { }, () => { calls++; return true; }) && calls == 0,
            "ambiguous prepared record must not resume");
        pending.Phase = "ResumePending";
        Check(!FreezeRecoveryWorkflow.Resume(pending, () => { }, () => { calls++; return true; }) && calls == 0,
            "ambiguous resume record must not resume twice");
        pending.Phase = "Legacy";
        Check(!FreezeRecoveryWorkflow.Resume(pending, () => { }, () => { calls++; return true; }) && calls == 0,
            "legacy record has no established suspension ownership");

        second.Phase = "Suspended";
        Check(!FreezeRecoveryWorkflow.Resume(second, () => { }, () => false) && second.Phase == "Suspended", "failed resume retains retry state");
        Check(FreezeRecoveryWorkflow.Resume(second, () => { }, () => { calls++; return true; }), "retry should complete");
        Check(FreezeRecoveryWorkflow.Resume(second, () => { }, () => { calls++; return true; }) && calls == 1, "completed record cannot resume twice");
        var resumeCommitFailure = Record(); resumeCommitFailure.Phase = "Suspended";
        writes = 0;
        Throws(() => FreezeRecoveryWorkflow.Resume(resumeCommitFailure, () => { if (++writes == 2) throw new IOException(); },
            () => { calls++; return true; }), "resume commit failure propagates");
        Check(FreezeRecoveryWorkflow.Resume(resumeCommitFailure, () => { }, () => { calls++; return true; }) && calls == 2,
            "in-memory completed state prevents double resume after disk failure");
        Check(FreezeRecoveryWorkflow.MatchesStartTime(100, 100) &&
            !FreezeRecoveryWorkflow.MatchesStartTime(0, 0) && !FreezeRecoveryWorkflow.MatchesStartTime(100, 101),
            "PID reuse and unknown creation times must be rejected");

        var priority = new SavedGpuVramProcessState {
            Pid = 7, StartTimeTicks = 100, GpuPriorityChanged = true, MemoryPriorityChanged = true,
            CpuPriorityChanged = true, OriginalMemoryPriority = 5, OriginalCpuPriority = 32
        };
        int gpuCalls = 0, memCalls = 0, cpuCalls = 0;
        Check(GpuPriorityRecoveryWorkflow.Restore(priority, 101, false,
            () => { gpuCalls++; return true; }, () => { memCalls++; return true; }, () => { cpuCalls++; return true; })
            == PriorityRecoveryResult.Retired && gpuCalls + memCalls + cpuCalls == 0, "reused PID cannot receive restored priorities");
        Check(GpuPriorityRecoveryWorkflow.Restore(priority, 0, false, () => true, () => true, () => true)
            == PriorityRecoveryResult.Retry && GpuPriorityRecoveryWorkflow.HasChanges(priority), "unreadable creation time preserves priority state");
        Check(GpuPriorityRecoveryWorkflow.Restore(priority, 100, false,
            () => { gpuCalls++; return true; }, () => { memCalls++; return false; }, () => { cpuCalls++; throw new IOException(); })
            == PriorityRecoveryResult.Retry, "partial priority failure stays pending");
        Check(!priority.GpuPriorityChanged && priority.MemoryPriorityChanged && priority.CpuPriorityChanged,
            "only successful dimensions clear their obligations");
        Check(GpuPriorityRecoveryWorkflow.Restore(priority, 100, false,
            () => { gpuCalls++; return true; }, () => { memCalls++; return true; }, () => { cpuCalls++; return true; })
            == PriorityRecoveryResult.Complete && gpuCalls == 1 && memCalls == 2 && cpuCalls == 2,
            "retry skips already-restored GPU and restores the remaining dimensions");
        priority.GpuPriorityChanged = true;
        Check(GpuPriorityRecoveryWorkflow.Restore(priority, 100, true, () => { throw new Exception(); }, () => true, () => true)
            == PriorityRecoveryResult.Retired, "exited process retires state without native callbacks");
        Check(first.Phase == "Completed", "failed initial disk write records that no suspension occurred");
        var retryDiskFailure = Record(); retryDiskFailure.Phase = "Suspended";
        Throws(() => FreezeRecoveryWorkflow.Resume(retryDiskFailure, () => throw new IOException(), () => { calls++; return true; }),
            "pre-resume disk failure propagates");
        Check(retryDiskFailure.Phase == "Suspended" && calls == 2, "failed pre-resume write remains retryable without executing resume");

        int readAttempts = 0, readDelayMs = 0;
        string recoveredRead = DurableRecoveryFile.ReadTextWithSharingRetry(() => {
            if (++readAttempts == 1) throw new IOException("simulated sharing conflict", unchecked((int)0x80070020));
            return "[]";
        }, ms => readDelayMs += ms);
        Check(recoveredRead == "[]" && readAttempts == 2 && readDelayMs == 120,
            "a transient sharing conflict retries once and returns the recovered file content");
        readAttempts = 0; readDelayMs = 0;
        Throws(() => DurableRecoveryFile.ReadTextWithSharingRetry(() => {
            readAttempts++;
            throw new IOException("simulated persistent lock conflict", unchecked((int)0x80070021));
        }, ms => readDelayMs += ms), "persistent lock conflict must remain a read failure");
        Check(readAttempts == 3 && readDelayMs == 240, "read retries have a strict two-retry, 240 ms delay limit");
        readAttempts = 0; readDelayMs = 0;
        Throws(() => DurableRecoveryFile.ReadTextWithSharingRetry(() => {
            readAttempts++;
            throw new UnauthorizedAccessException("simulated permission failure");
        }, ms => readDelayMs += ms), "permission failure must propagate immediately");
        Check(readAttempts == 1 && readDelayMs == 0, "permission failures never enter the sharing retry loop");
        readAttempts = 0;
        Throws(() => DurableRecoveryFile.ReadTextWithSharingRetry(() => {
            readAttempts++;
            throw new IOException("simulated other IO failure", unchecked((int)0x80070017));
        }, _ => { throw new Exception("unexpected delay"); }), "other IO errors must propagate immediately");
        Check(readAttempts == 1, "non-sharing IO failures are not retried");

        string directory = Path.Combine(AppContext.BaseDirectory, "ledger-fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string frozenPath = Path.Combine(directory, "frozen.json");
        DurableRecoveryFile.Write(frozenPath, new[] { second });
        Check(DurableRecoveryFile.ReadFrozen(frozenPath).Single().Phase == "Completed", "durable journal round trip");
        DurableRecoveryFile.Write(frozenPath, Array.Empty<RecoveryFrozenProcessRecord>());
        Check(File.Exists(frozenPath) && DurableRecoveryFile.ReadFrozen(frozenPath).Count == 0, "completed journal remains an empty file");
        string corruptPath = Path.Combine(directory, "corrupt.json");
        File.WriteAllText(corruptPath, "{broken");
        Throws(() => DurableRecoveryFile.ReadFrozen(corruptPath), "corrupt frozen journal rejected");
        Check(File.ReadAllText(corruptPath) == "{broken", "corrupt journal preserved unchanged");
        string extremePath = Path.Combine(directory, "extreme.json");
        var journal = new ExtremeRestoreJournal
        {
            ExplorerShellStopped = true,
            WindowsTransparencyDisabled = true,
            OrigWindowsTransparency = 1,
            TranslucentTbStopped = true,
            TranslucentTbLaunchTarget = "ttb.exe",
            ClosedApps = new() { new ClosedAppRecord { ProcessName = "mock", ExePath = "missing.exe" } }
        };
        DurableRecoveryFile.Write(extremePath, journal);
        var loadedExtreme = DurableRecoveryFile.ReadExtreme(extremePath);
        Check(loadedExtreme.ExplorerShellStopped && loadedExtreme.WindowsTransparencyDisabled &&
            loadedExtreme.OrigWindowsTransparency == 1 && loadedExtreme.TranslucentTbStopped &&
            loadedExtreme.TranslucentTbLaunchTarget == "ttb.exe" &&
            loadedExtreme.ClosedApps.Count == 1, "unresolved extreme obligations including Windows VRAM fields round trip");
        string v211ExtremePath = Path.Combine(directory, "extreme_v211.json");
        File.WriteAllText(v211ExtremePath, "{\"AmdDvrStopped\":false,\"ClosedApps\":[]}");
        var compatExtreme = DurableRecoveryFile.ReadExtreme(v211ExtremePath);
        Check(!compatExtreme.WindowsTransparencyDisabled && !compatExtreme.TranslucentTbStopped && !compatExtreme.HasAnyObligation,
            "v2.1.1 extreme recovery journal deserializes cleanly under v2.2 schema");
        File.WriteAllText(corruptPath, "{}");
        Throws(() => DurableRecoveryFile.ReadExtreme(corruptPath), "unknown extreme schema cannot overwrite recovery state");
        File.WriteAllText(corruptPath, "{\"AmdDvrStopped\":false,\"ClosedApps\":null}");
        Throws(() => DurableRecoveryFile.ReadExtreme(corruptPath), "null app journal rejected");
        string legacyPath = Path.Combine(directory, "legacy.json");
        File.WriteAllText(legacyPath, "[{\"Pid\":10001,\"ProcessName\":\"mock\",\"StartTimeTicks\":100}]");
        Check(DurableRecoveryFile.ReadFrozen(legacyPath).Single().Phase == "Legacy", "old records require explicit ownership handling");
        Directory.CreateDirectory(Path.Combine(directory, "occupied.json"));
        Throws(() => DurableRecoveryFile.Write(Path.Combine(directory, "occupied.json"), journal), "replacement failures propagate");
        // The full regression assembly also contains the engine. Exercise its real failed-relaunch path
        // using an uninitialized instance and a nonexistent executable, so no startup hooks or user journals run.
        var engineType = typeof(FreezeRecoveryWorkflow).Assembly.GetType("FullThrottleGameMode.Core.GpuVramPriorityEngine");
        if (engineType != null)
        {
            object engine = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(engineType);
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            engineType.GetField("_lock", flags)!.SetValue(engine, new object());
            engineType.GetField("_frozenProcesses", flags)!.SetValue(engine, new Dictionary<int, RecoveryFrozenProcessRecord>());
            engineType.GetField("_modifiedProcesses", flags)!.SetValue(engine, new Dictionary<int, SavedGpuVramProcessState>());
            var windowsField = engineType.GetField("_savedMinimizedWindows", flags)!;
            windowsField.SetValue(engine, Activator.CreateInstance(windowsField.FieldType));
            var apps = new List<ClosedAppRecord> {
                new() { ProcessName = "ft_missing_" + Guid.NewGuid().ToString("N"), ExePath = Path.Combine(directory, "does-not-exist.exe") }
            };
            engineType.GetField("_closedAppsToRestore", flags)!.SetValue(engine, apps);
            engineType.GetMethod("RestoreClosedAppsIfNeeded", flags)!.Invoke(engine, null);
            Check(apps.Count == 1 && (bool)engineType.GetProperty("HasPendingRecovery")!.GetValue(engine)!,
                "actual engine retains a failed app relaunch and reports pending restoration");
            engineType.GetField("<RecoveryWarning>k__BackingField", flags)!.SetValue(engine, "pending test warning");
            engineType.GetMethod("RefreshRecoveryWarning", flags)!.Invoke(engine, null);
            Check((string)engineType.GetProperty("RecoveryWarning")!.GetValue(engine)! == "pending test warning",
                "unresolved obligations retain their warning");
            apps.Clear();
            engineType.GetMethod("RefreshRecoveryWarning", flags)!.Invoke(engine, null);
            Check((string)engineType.GetProperty("RecoveryWarning")!.GetValue(engine)! == string.Empty,
                "warning disappears after all restoration obligations are resolved");
            engineType.GetField("_frozenRecoveryBlocked", flags)!.SetValue(engine, true);
            engineType.GetMethod("RefreshRecoveryWarning", flags)!.Invoke(engine, null);
            Check((bool)engineType.GetProperty("HasPendingRecovery")!.GetValue(engine)!,
                "temporary journal output failure blocks optimization until a durable retry succeeds");
        }
        Console.WriteLine($"LedgerChecks PASS ({assertions} assertions, isolated fixtures, no process operations)");
    }
}
