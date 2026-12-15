using System.Text.Json;
using System.Text.Json.Serialization;

namespace FullThrottleGameMode.Core;

internal sealed class RecoveryFrozenProcessRecord : FrozenProcessRecord
{
    // Missing phases identify old journals. Their suspend ownership cannot be established safely.
    public string Phase { get; set; } = "Legacy";
    [JsonIgnore] public bool OwnedInMemory { get; set; }
}

internal static class FreezeRecoveryWorkflow
{
    internal static bool Suspend(RecoveryFrozenProcessRecord record, Action persist, Func<bool> suspend, Func<bool> resume)
    {
        record.Phase = "Prepared";
        try { persist(); } // Fail closed before the first process operation.
        catch { record.Phase = "Completed"; throw; }
        if (!suspend())
        {
            record.Phase = "Completed";
            persist();
            return false;
        }
        record.OwnedInMemory = true;
        record.Phase = "Suspended";
        try { persist(); return true; }
        catch
        {
            // A live owner can undo exactly its own successful suspend even when disk is unavailable.
            if (resume()) { record.OwnedInMemory = false; record.Phase = "Completed"; }
            try { persist(); } catch { }
            throw;
        }
    }

    internal static bool Resume(RecoveryFrozenProcessRecord record, Action persist, Func<bool> resume)
    {
        if (record.Phase == "Completed") return true;
        if (record.Phase != "Suspended" && !record.OwnedInMemory) return false;
        string previousPhase = record.Phase;
        record.Phase = "ResumePending";
        try { persist(); } // Do not repeat a possibly completed resume after an application crash.
        catch { record.Phase = previousPhase; throw; }
        if (!resume())
        {
            record.Phase = "Suspended";
            persist();
            return false;
        }
        record.OwnedInMemory = false;
        record.Phase = "Completed";
        persist();
        return true;
    }

    internal static bool MatchesStartTime(long expectedTicks, long actualTicks) =>
        expectedTicks > 0 && actualTicks > 0 && expectedTicks == actualTicks;
}

internal static class DurableRecoveryFile
{
    internal static string ReadTextWithSharingRetry(Func<string> read, Action<int>? delay = null)
    {
        delay ??= Thread.Sleep;
        for (int attempt = 0; ; attempt++)
        {
            try { return read(); }
            catch (IOException error) when (attempt < 2 &&
                (error.HResult == unchecked((int)0x80070020) || error.HResult == unchecked((int)0x80070021)))
            {
                delay(120);
            }
        }
    }

    internal static List<RecoveryFrozenProcessRecord> ReadFrozen(string path)
    {
        var records = JsonSerializer.Deserialize<List<RecoveryFrozenProcessRecord>>(ReadTextWithSharingRetry(() => File.ReadAllText(path)));
        if (records == null || records.Any(r => r == null || r.Pid <= 4 || string.IsNullOrWhiteSpace(r.ProcessName)) ||
            records.Select(r => r.Pid).Distinct().Count() != records.Count)
            throw new InvalidDataException("Invalid frozen recovery journal");
        return records;
    }

    internal static ExtremeRestoreJournal ReadExtreme(string path)
    {
        string content = ReadTextWithSharingRetry(() => File.ReadAllText(path));
        using var document = JsonDocument.Parse(content);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("AmdDvrStopped", out _))
            throw new InvalidDataException("Unrecognized extreme recovery journal");
        var journal = JsonSerializer.Deserialize<ExtremeRestoreJournal>(content);
        if (journal == null || journal.ClosedApps == null || journal.ClosedApps.Any(a => a == null))
            throw new InvalidDataException("Invalid extreme recovery journal");
        return journal;
    }

    internal static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { WriteIndented = true });
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}
