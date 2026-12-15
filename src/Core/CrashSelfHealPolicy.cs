using System.Runtime.InteropServices;
using System.Text.Json;

namespace FullThrottleGameMode.Core;

public sealed class SelfHealState
{
    public List<DateTime> RecentRestartsUtc { get; set; } = new();
}

/// <summary>
/// Pure policy helper for detecting recoverable GPU-reset / WPF render-thread failures
/// (e.g. UCEERR_RENDERTHREADFAILURE 0x88980406 after AMD TDR or display mode switch)
/// and enforcing a rolling restart budget to prevent infinite restart loops.
/// </summary>
public static class CrashSelfHealPolicy
{
    public const string SelfHealRestartArg = "--self-heal-restart";
    public const int DefaultMaxAttempts = 3;
    public static readonly TimeSpan DefaultRollingWindow = TimeSpan.FromMinutes(5);

    private static readonly HashSet<int> RecoverableRenderHResults = new()
    {
        unchecked((int)0x88980406), // UCEERR_RENDERTHREADFAILURE
        unchecked((int)0x88980403), // UCEERR_RENDERTHREADNOTIFYFAILURE
        unchecked((int)0x88760868), // D3DERR_DEVICELOST
        unchecked((int)0x8876086C), // D3DERR_DEVICENOTRESET
        unchecked((int)0x887A0005), // DXGI_ERROR_DEVICE_REMOVED
        unchecked((int)0x887A0006), // DXGI_ERROR_DEVICE_HUNG
        unchecked((int)0x887A0007), // DXGI_ERROR_DEVICE_RESET
    };

    public static string DefaultStateFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FullThrottleGameMode",
        "self_heal_state.json");

    public static bool IsRecoverableRenderException(Exception? ex)
    {
        if (ex == null) return false;

        var queue = new Queue<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        queue.Enqueue(ex);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visited.Add(cur)) continue;

            if (cur is COMException comEx && RecoverableRenderHResults.Contains(comEx.HResult))
                return true;

            if (RecoverableRenderHResults.Contains(cur.HResult))
                return true;

            string msg = cur.Message ?? string.Empty;
            if (msg.Contains("UCEERR_RENDERTHREADFAILURE", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("0x88980406", StringComparison.OrdinalIgnoreCase))
                return true;

            if (cur is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    if (inner != null) queue.Enqueue(inner);
                }
            }
            else if (cur.InnerException != null)
            {
                queue.Enqueue(cur.InnerException);
            }
        }

        return false;
    }

    public static (bool allowed, int attemptNumber, int maxAttempts) TryConsumeRestartBudget(
        string stateFilePath,
        DateTime utcNow,
        int maxAttempts = DefaultMaxAttempts,
        TimeSpan? rollingWindow = null)
    {
        int cap = Math.Max(1, maxAttempts);
        TimeSpan window = rollingWindow ?? DefaultRollingWindow;
        if (window <= TimeSpan.Zero) window = DefaultRollingWindow;

        var recent = new List<DateTime>();
        try
        {
            if (File.Exists(stateFilePath))
            {
                string json = File.ReadAllText(stateFilePath);
                var parsed = JsonSerializer.Deserialize<SelfHealState>(json);
                if (parsed?.RecentRestartsUtc != null)
                {
                    DateTime cutoff = utcNow - window;
                    foreach (var ts in parsed.RecentRestartsUtc)
                    {
                        DateTime norm = ts.Kind == DateTimeKind.Utc ? ts : ts.ToUniversalTime();
                        if (norm >= cutoff && norm <= utcNow.AddMinutes(1))
                            recent.Add(norm);
                    }
                }
            }
        }
        catch
        {
            recent.Clear();
        }

        if (recent.Count >= cap)
            return (false, recent.Count, cap);

        recent.Add(utcNow);
        try
        {
            string? dir = Path.GetDirectoryName(stateFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string serialized = JsonSerializer.Serialize(new SelfHealState { RecentRestartsUtc = recent });
            string tmp = stateFilePath + ".tmp";
            File.WriteAllText(tmp, serialized, System.Text.Encoding.UTF8);
            File.Move(tmp, stateFilePath, overwrite: true);
        }
        catch
        {
            // Even if disk write fails, do not block a single recovery attempt.
        }

        return (true, recent.Count, cap);
    }

    public static string BuildSelfHealRestartArguments() => $"--minimized {SelfHealRestartArg}";

    public static string FormatExceptionCode(Exception? ex)
    {
        if (ex == null) return "0x00000000";
        Exception cur = ex;
        while (cur.InnerException != null && !RecoverableRenderHResults.Contains(cur.HResult))
            cur = cur.InnerException;
        return $"0x{cur.HResult:X8}";
    }
}
